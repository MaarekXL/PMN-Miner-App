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
    internal static string HistoryText(string key) => T(key);

    private async Task LoadHistoryAsync()
    {
        try
        {
            foreach (var session in await _historyStore.LoadAsync(HistoryWarning)) _history[session.Id] = session;
            _deletedWalletActivity.AddRange(await _historyStore.LoadDeletedWalletActivityAsync(HistoryWarning));
            DefaultValuationRates = await _historyStore.LoadValuationRatesAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            HistoryWarning(ex.Message);
        }
        HistoryChanged?.Invoke();
    }

    private void StartHistorySession(RewardSession session)
    {
        var gpus = Gpus.Where(gpu => _minerGpuIndexMap.ContainsValue(gpu.Index))
            .Select(gpu => new SessionGpu(gpu.Index, gpu.DisplayName)).ToArray();
        _sessionMeasurement = new(gpus);
        _nextHistorySave = session.Started.AddSeconds(20);
        UpdateHistory(new(session.Id, session.Source, session.Address, session.Started, session.Started, null, false,
            null, DefaultValuationRates.Electricity, null, null, gpus, [], [], DefaultValuationRates.KrxPrice), save: true);
    }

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

    private MiningSession CaptureHistory(MiningSession session, RewardSession rewards, DateTimeOffset at) => session with
    {
        Updated = at,
        Ended = rewards.Ended,
        AverageHashrateMh = _sessionMeasurement?.AverageHashrateMh,
        EscrowClaims = rewards.EscrowClaims.ToArray(),
        Gpus = session.Gpus.Select(gpu =>
        {
            var current = Gpus.FirstOrDefault(device => device.Index == gpu.Index);
            return gpu with
            {
                Kwh = _sessionMeasurement?.Kwh(gpu.Index),
                Accepted = current?.AcceptedCount ?? gpu.Accepted,
                Rejected = current?.RejectedCount ?? gpu.Rejected
            };
        }).ToArray()
    };

    private void FinishHistorySession(RewardSession rewards, DateTimeOffset ended, bool interrupted)
    {
        if (!_history.TryGetValue(rewards.Id, out var session)) return;
        UpdateHistory(CaptureHistory(session, rewards, ended) with { Interrupted = interrupted }, save: true);
        _sessionMeasurement = null;
    }

    private void SaveHistoryClaim(RewardSession rewards)
    {
        if (_history.TryGetValue(rewards.Id, out var session))
            UpdateHistory(session with { EscrowClaims = rewards.EscrowClaims.ToArray() }, save: true);
    }

    private void SaveHistoryRewards(RewardSession rewards, RewardSnapshot snapshot)
    {
        if (_history.TryGetValue(rewards.Id, out var session)) UpdateHistory(session.WithRewards(snapshot), save: true);
    }

    internal async Task<bool> RefreshHistoryPayoutsAsync(MiningSession record)
    {
        if (!_history.ContainsKey(record.Id)) return false;
        var walletActivity = WalletHistory(record).ToArray();
        var start = walletActivity.Min(activity => activity.Started);
        var claims = walletActivity.SelectMany(activity => activity.EscrowClaims).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var payouts = await _rewardService.ReadWalletPayoutsAsync(record.Source, record.Address, start,
            DateTimeOffset.UtcNow, claims, _lifetime.Token);
        if (payouts is null || !_history.TryGetValue(record.Id, out var latest)) return false;
        UpdateHistory(latest with { Payouts = latest.MergePayouts(payouts) }, save: true);
        return true;
    }

    internal IEnumerable<WalletActivity> WalletHistory(MiningSession record) =>
        _history.Values.Select(session => session.WalletActivity).Concat(_deletedWalletActivity).Where(activity =>
            activity.Source == record.Source && string.Equals(activity.Address, record.Address, StringComparison.OrdinalIgnoreCase));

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
        }
        return true;
    }

    private void UpdateHistory(MiningSession session, bool save)
    {
        _history[session.Id] = session;
        if (save && _deletingSessionId != session.Id)
        {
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
                try { await _historyStore.SaveAsync(session); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { HistoryWarning(ex.Message); }
            }
        }
    }

    private void HistoryWarning(string message) => AddApplicationLog($"{T("SessionHistory")}: {message}", LogSeverity.Warning);
}
