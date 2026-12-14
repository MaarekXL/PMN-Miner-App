using System.IO;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

namespace PmnMinerApp.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SessionHistoryStore _historyStore = new(Path.Combine(SettingsService.Folder, "sessions"));
    private readonly Dictionary<Guid, MiningSession> _history = [];
    private readonly HashSet<Guid> _unsavedHistory = [];
    private readonly List<WalletActivity> _deletedWalletActivity = [];
    private Guid? _deletingSessionId;
    private Task _historyWrite = Task.CompletedTask;
    private SessionMeasurement? _sessionMeasurement;
    private MiningSession? _resumeBaseline;
    private readonly Dictionary<Guid, IOException> _historyFailures = [];
    private DateTimeOffset _nextHistorySave;

    internal event Action? HistoryChanged;
    internal MiningSession[] History => _history.Values.OrderByDescending(session => session.Started).ToArray();
    internal bool CanExportHistory => _history.Count > 0 || _deletedWalletActivity.Any(activity => activity.Payouts.Length > 0);
    internal SessionValuationRates DefaultValuationRates { get; private set; } = new(null, null);
    internal MiningSession? ActiveHistorySession =>
        _rewardSession is { Ended: null } rewards && _history.TryGetValue(rewards.Id, out var session)
            && session.Ended is null ? session : null;

    public string SessionEnergyText
    {
        get
        {
            if (_rewardSession is not { } rewardSession || !_history.TryGetValue(rewardSession.Id, out var session)
                || session.Kwh is not double kwh) return "";
            return $"{FormatEnergy(kwh)}{(session.Cost is decimal cost ? $"  ·  {FormatCost(cost)}" : "")}";
        }
    }

    internal string FormatEnergy(double? kwh) => kwh is double value ? $"{value.ToString("0.000", RewardsCulture)} kWh" : "—";
    internal string FormatCost(decimal? cost) => cost is decimal value ? $"{value.ToString("0.00", RewardsCulture)} €" : "—";
    internal string FormatSessionNet(decimal? net) =>
        net is decimal amount ? $"{amount.ToString("+0.00#####;−0.00#####;0.00", RewardsCulture)} €" : "—";

    internal static string HistoryText(string key) => T(key);

    private async Task LoadHistoryAsync()
    {
        try
        {
            foreach (var session in await _historyStore.LoadAsync(HistoryWarning)) _history[session.Id] = session;
            _deletedWalletActivity.AddRange(await _historyStore.LoadDeletedWalletActivityAsync(HistoryWarning));
            DefaultValuationRates = await _historyStore.LoadValuationRatesAsync();
            await LoadStoredRewardsAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            HistoryWarning(ex.Message);
        }
        HistoryChanged?.Invoke();
    }

    private void StartHistorySession(RewardSession session, MiningSession? resume, string connectionKey)
    {
        var gpus = Gpus.Where(gpu => _minerGpuIndexMap.ContainsValue(gpu.Index))
            .Select(gpu => new SessionGpu(gpu.Index, gpu.DisplayName)).ToArray();
        _sessionMeasurement = new(gpus);
        _resumeBaseline = resume;
        _nextHistorySave = session.Started.AddSeconds(20);
        var run = new MiningRun(session.Started, null, []);
        var current = resume is null
            ? new MiningSession(session.Id, session.Source, session.Address, session.Started, session.Started, null, false,
                null, DefaultValuationRates.Electricity, null, null, gpus, [], [], DefaultValuationRates.KrxPrice,
                Runs: [run], ConnectionKey: connectionKey)
            : resume with { Updated = session.Started, Ended = null, Interrupted = false, ConnectionKey = connectionKey,
                Runs = [.. resume.MiningRuns.Select(part => part.Ended.HasValue && !_runRewards.ContainsKey((resume.Id, part.Started))
                    ? part with { RecheckAt = session.Started } : part), run] };
        UpdateHistory(current, save: true);
    }

    private MiningSession? LatestCompatibleSession(RewardSource source, string address, string connectionKey, GpuDeviceViewModel[] gpus) =>
        _history.Values.Where(session => session.Ended.HasValue && _deletingSessionId != session.Id && session.Source == source
                && address.Equals(session.Address, StringComparison.OrdinalIgnoreCase)
                && (session.ConnectionKey is null ? source != RewardSource.Unavailable : session.ConnectionKey == connectionKey)
                && session.Gpus.Length == gpus.Length
                && gpus.All(gpu => session.Gpus.Any(saved => saved.Index == gpu.Index && saved.Name == gpu.DisplayName)))
            .OrderByDescending(session => session.Ended).FirstOrDefault();

    private void ObserveHistorySample(DateTimeOffset at, IReadOnlyDictionary<int, GpuMetrics>? metrics, double? hashMh)
    {
        if (!_miner.IsRunning || _rewardSession is not { Ended: null } rewardSession
            || !_history.TryGetValue(rewardSession.Id, out var session) || at < session.Started || at <= session.Updated)
            return;

        _sessionMeasurement?.Observe(at, metrics, hashMh);
        var checkpoint = at >= _nextHistorySave;
        if (checkpoint) _nextHistorySave = at.AddSeconds(20);
        UpdateHistory(CaptureHistory(session, rewardSession, at), save: checkpoint);
    }

    private MiningSession CaptureHistory(MiningSession session, RewardSession rewards, DateTimeOffset at)
    {
        var priorSeconds = _resumeBaseline?.HashrateSeconds ?? (_resumeBaseline?.AverageHashrateMh is not null
            ? _resumeBaseline.Duration.TotalSeconds : 0);
        var newSeconds = _sessionMeasurement?.HashrateSeconds ?? 0;
        var hashSeconds = priorSeconds + newSeconds;
        var runs = session.MiningRuns;
        var run = runs[^1] with { Ended = rewards.Ended, EscrowClaims = rewards.EscrowClaims.ToArray(),
            RecheckAt = rewards.Ended ?? runs[^1].RecheckAt };
        return session with
        {
            Updated = at,
            Ended = rewards.Ended,
            Runs = [.. runs[..^1], run],
            AverageHashrateMh = hashSeconds > 0
                ? ((priorSeconds * (_resumeBaseline?.AverageHashrateMh ?? 0)) +
                    (newSeconds * (_sessionMeasurement?.AverageHashrateMh ?? 0))) / hashSeconds : null,
            HashrateSeconds = hashSeconds,
            EscrowClaims = runs.Take(runs.Length - 1).SelectMany(part => part.EscrowClaims).Concat(run.EscrowClaims)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            EnergyIncomplete = (_resumeBaseline is not null && !_resumeBaseline.HasCompleteGpuEnergy)
                || session.Gpus.Any(gpu => _sessionMeasurement?.Kwh(gpu.Index) is null),
            Gpus = session.Gpus.Select(gpu =>
            {
                var old = _resumeBaseline?.Gpus.FirstOrDefault(device => device.Index == gpu.Index);
                var current = Gpus.FirstOrDefault(device => device.Index == gpu.Index);
                double? energy = _sessionMeasurement?.Kwh(gpu.Index);
                return gpu with
                {
                    Kwh = energy is null ? old?.Kwh : energy + (old?.Kwh ?? 0),
                    Accepted = SumCounters(old?.Accepted, current?.AcceptedCount),
                    Rejected = SumCounters(old?.Rejected, current?.RejectedCount)
                };
            }).ToArray()
        };
    }

    private static long? SumCounters(long? prior, long? current) => current is null ? prior : prior.GetValueOrDefault() + current;

    private void FinishHistorySession(RewardSession rewards, DateTimeOffset ended, bool interrupted)
    {
        if (!_history.TryGetValue(rewards.Id, out var session)) return;
        UpdateHistory(CaptureHistory(session, rewards, ended) with { Interrupted = interrupted }, save: true);
        _sessionMeasurement = null;
        _resumeBaseline = null;
    }

    private void SaveHistoryClaim(RewardSession rewards)
    {
        if (!_history.TryGetValue(rewards.Id, out var session)) return;
        var runs = session.MiningRuns;
        var claims = rewards.EscrowClaims.ToArray();
        var run = runs[^1] with { EscrowClaims = claims, RecheckAt = rewards.Ended ?? runs[^1].RecheckAt };
        UpdateHistory(session with
        {
            Runs = [.. runs[..^1], run],
            EscrowClaims = session.EscrowClaims.Concat(claims).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        }, save: true);
    }

    internal Task<bool> RefreshHistoryPayoutsAsync(MiningSession record)
    {
        if (_shutdownStarted || _manualReconciliationTask is { IsCompleted: false }) return Task.FromResult(false);
        return _manualReconciliationTask = RefreshHistoryPayoutsCoreAsync(record);
    }

    private async Task<bool> RefreshHistoryPayoutsCoreAsync(MiningSession record)
    {
        if (!_history.TryGetValue(record.Id, out var latest)) return false;
        var ready = true;
        foreach (var run in latest.MiningRuns)
        {
            if (run.Ended is { })
                ready &= await ReconcileRunAsync(latest, run, manual: true, _lifetime.Token);
            else if (_rewardSession?.Id == latest.Id)
            {
                _rewardSession.NextRefresh = DateTimeOffset.MinValue;
                QueueRewardRefresh();
                ready = false;
            }
        }
        return ready;
    }

    internal Task ExportHistoryAsync(string path) => SessionHistoryStore.ExportCsvAsync(path, History, _deletedWalletActivity.ToArray());

    internal async Task<bool> DeleteHistorySessionAsync(Guid id)
    {
        if (_deletingSessionId.HasValue || !_history.TryGetValue(id, out var session) || session.Ended is null) return false;

        _deletingSessionId = id;
        try
        {
            await _historyWrite;
            var activity = _history[id].WalletActivity;
            await _historyStore.DeleteAsync(activity, HistoryWarning);
            _history.Remove(id);
            if (_reconciliationDeadlines.Remove(id)) _nextReconciliation = null;
            foreach (var run in session.MiningRuns) _runRewards.Remove((id, run.Started));
            _historyFailures.Remove(id);
            _deletedWalletActivity.Add(activity);
            Raise(nameof(SessionEnergyText));
            HistoryChanged?.Invoke();
            return true;
        }
        finally
        {
            _deletingSessionId = null;
            if (_history.TryGetValue(id, out var remaining)) UpdateHistory(remaining, save: true);
        }
    }

    internal async Task<bool> SaveValuationRatesAsync(Guid? activeSessionId, SessionValuationRates rates)
    {
        var active = ActiveHistorySession;
        if (active?.Id != activeSessionId) return false;

        if (active is null)
        {
            await _historyStore.SaveValuationRatesAsync(rates);
            DefaultValuationRates = rates;
        }
        else
        {
            UpdateHistory(active with { Rate = rates.Electricity, KrxPrice = rates.KrxPrice }, save: true);
            await _historyWrite;
            if (_historyFailures.TryGetValue(active.Id, out var error)) throw error;
        }
        return true;
    }

    private void UpdateHistory(MiningSession session, bool save)
    {
        _history[session.Id] = session;
        if (save && _deletingSessionId != session.Id)
        {
            ScheduleReconciliation(session);
            _unsavedHistory.Add(session.Id);
            if (_historyWrite.IsCompleted) _historyWrite = PersistHistoryAsync();
        }
        Raise(nameof(SessionEnergyText));
        if (save) HistoryChanged?.Invoke();
    }

    private async Task PersistHistoryAsync()
    {
        while (_unsavedHistory.Count > 0)
        {
            var ids = _unsavedHistory.ToArray();
            _unsavedHistory.Clear();
            foreach (var id in ids)
            {
                if (_deletingSessionId == id || !_history.TryGetValue(id, out var session)) continue;
                try
                {
                    await _historyStore.SaveAsync(session);
                    _historyFailures.Remove(id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _historyFailures[id] = new IOException(ex.Message, ex);
                    HistoryWarning(ex.Message);
                }
            }
        }
    }

    private void HistoryWarning(string message) => AddApplicationLog($"{T("SessionHistory")}: {message}", LogSeverity.Warning);
}
