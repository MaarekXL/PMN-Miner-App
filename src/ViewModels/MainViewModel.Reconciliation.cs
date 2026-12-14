using PmnMinerApp.Models;

namespace PmnMinerApp.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly TimeSpan[] RecheckDelays =
        [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(15), TimeSpan.FromHours(2), TimeSpan.FromHours(12)];
    private readonly Dictionary<(Guid, DateTimeOffset), RewardSnapshot> _runRewards = [];
    private readonly HashSet<(Guid, DateTimeOffset)> _reconcilingRuns = [];
    private readonly Dictionary<Guid, DateTimeOffset> _reconciliationDeadlines = [];
    private DateTimeOffset? _nextReconciliation;
    private Task? _reconciliationTask;
    private Task<bool>? _manualReconciliationTask;

    private async Task LoadStoredRewardsAsync()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var legacy in History.Where(session => session.Runs is null && session.Ended >= now - RecheckDelays[^1]
            && session.Source != RewardSource.Unavailable))
        {
            _history[legacy.Id] = legacy with
            {
                Runs = [new(legacy.Started, legacy.Ended, legacy.EscrowClaims, now)]
            };
        }

        var windows = History.SelectMany(session => session.MiningRuns.Select(run =>
            new RewardWindow(session.Id, session.Source, session.Address, run.Started, run.Ended ?? session.Updated))).ToArray();
        foreach (var (key, snapshot) in await _rewardService.ReadStoredAsync(windows, _lifetime.Token))
            _runRewards[key] = snapshot;
        foreach (var record in History)
        {
            if (ProjectRewards(record) is { } projection) _history[record.Id] = record.WithVerifiedRewards(projection);
            ScheduleReconciliation(record);
        }
    }

    private RewardSnapshot? ProjectRewards(MiningSession session)
    {
        var runs = session.MiningRuns;
        var snapshots = runs.Select(run => _runRewards.GetValueOrDefault((session.Id, run.Started))).ToArray();
        if (snapshots.Any(snapshot => snapshot?.CheckedAt is null)) return null;

        var entries = snapshots.OfType<RewardSnapshot>().SelectMany(snapshot => snapshot.Entries)
            .DistinctBy(entry => (entry.Kind, entry.Id.ToLowerInvariant())).OrderByDescending(entry => entry.At).ToArray();
        var last = snapshots[^1]!;
        var creditKnown = snapshots.All(snapshot => snapshot?.Credited is not null);
        var paidKnown = snapshots.All(snapshot => snapshot?.Paid is not null);
        decimal? credit = creditKnown ? entries.Where(entry => entry.Kind == RewardKind.Block
            || entry.Kind == RewardKind.PoolCredit && !entry.Pending).Sum(entry => entry.Krx) : null;
        decimal? paid = paidKnown ? entries.Where(entry => entry.TransactionId is not null).Sum(entry => entry.Krx) : null;

        var state = snapshots.Any(snapshot => snapshot?.SyncState == RewardSyncState.Partial) ? RewardSyncState.Partial
            : snapshots.Any(snapshot => snapshot?.SyncState == RewardSyncState.Stale) ? RewardSyncState.Stale
            : runs.Any(run => run.RecheckAt.HasValue) ? RewardSyncState.Reconciling : last.SyncState;
        var missingCoverage = runs.Select((run, index) => (run, index))
            .FirstOrDefault(pair => pair.run.Ended is DateTimeOffset end
                && !(snapshots[pair.index]?.CoveredThrough >= end.AddMilliseconds(-1)));
        return new(credit, paid, entries, last.CheckedAt, state, last.Pages,
            missingCoverage.run is null ? last.CoveredThrough : snapshots[missingCoverage.index]?.CoveredThrough);
    }

    private void ApplyRunRewards(MiningSession session, MiningRun run, RewardSnapshot snapshot)
    {
        var key = (session.Id, run.Started);
        if (snapshot.CheckedAt.HasValue)
            _runRewards[key] = snapshot;
        else if (_runRewards.TryGetValue(key, out var previous))
            _runRewards[key] = previous with { SyncState = snapshot.SyncState, Pages = snapshot.Pages };

        if (ProjectRewards(session) is { } projection)
            session = session.WithVerifiedRewards(projection);
        else if (session.Rewards is { } previousProjection)
            session = session with { Rewards = previousProjection with
                { SyncState = snapshot.SyncState == RewardSyncState.Stale ? RewardSyncState.Stale : RewardSyncState.Reconciling } };
        UpdateHistory(session, save: true);
        if (_rewardSession?.Id != session.Id) return;
        _rewardSnapshot = session.Rewards ?? new(session.Credited, session.Paid, session.SessionEntries,
            SyncState: snapshot.SyncState == RewardSyncState.Ready ? RewardSyncState.Reconciling : snapshot.SyncState,
            Pages: snapshot.Pages);
        _rewardPages = _rewardSnapshot.Pages;
        NotifyRewards();
    }

    private void ScheduleReconciliation(MiningSession session)
    {
        var due = session.Source == RewardSource.Unavailable ? null
            : session.MiningRuns.Where(run => run.Ended.HasValue).Select(run => run.RecheckAt).Min();
        if (due is { } at)
        {
            if (_reconciliationDeadlines.TryGetValue(session.Id, out var previous) && previous == at) return;
            _reconciliationDeadlines[session.Id] = at;
            _nextReconciliation = null;
        }
        else if (_reconciliationDeadlines.Remove(session.Id)) _nextReconciliation = null;
    }

    private void QueueReconciliation()
    {
        if (_shutdownStarted || _reconciliationTask is { IsCompleted: false }) return;
        var now = DateTimeOffset.UtcNow;
        _nextReconciliation ??= _reconciliationDeadlines.Values.DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        if (now < _nextReconciliation) return;

        var pending = _reconciliationDeadlines.Where(item => item.Value <= now)
            .Select(item => _history[item.Key])
            .SelectMany(session => session.MiningRuns.Select(run => (session, run)))
            .Where(item => item.run.Ended.HasValue && item.run.RecheckAt <= now
                && !_reconcilingRuns.Contains((item.session.Id, item.run.Started)))
            .OrderBy(item => item.run.RecheckAt).FirstOrDefault();
        if (pending.session is not null)
            _reconciliationTask = ReconcileRunAsync(pending.session, pending.run, manual: false, _lifetime.Token);
    }

    private async Task<bool> ReconcileRunAsync(MiningSession session, MiningRun run, bool manual, CancellationToken ct)
    {
        if (_shutdownStarted || run.Ended is not DateTimeOffset ended || session.Source == RewardSource.Unavailable) return false;
        var key = (session.Id, run.Started);
        if (!_reconcilingRuns.Add(key)) return false;
        try
        {
            var full = manual || ended + RecheckDelays[^1] <= DateTimeOffset.UtcNow;
            var snapshot = await _rewardService.ReadAsync(session.Source, session.Address, run.Started, ended,
                run.EscrowClaims, ct, BoundedReconciliationProgress.Instance, reconcile: true, fullReconcile: full);
            if (_shutdownStarted || !_history.TryGetValue(session.Id, out var latest) || _deletingSessionId == session.Id)
                return false;

            var ready = snapshot.SyncState == RewardSyncState.Ready;
            var now = DateTimeOffset.UtcNow;
            DateTimeOffset? next = ready
                ? RecheckDelays.Select(delay => ended + delay).Where(at => at > now).Select(at => (DateTimeOffset?)at).FirstOrDefault()
                : now.AddSeconds(snapshot.SyncState == RewardSyncState.Syncing ? 3 : 120);
            if (ready && !full && next is null) next = now;
            var runs = latest.MiningRuns.Select(part => part.Started == run.Started ? part with { RecheckAt = next } : part).ToArray();
            ApplyRunRewards(latest with { Runs = runs }, run, snapshot);
            return ready;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        finally { _reconcilingRuns.Remove(key); }
    }

    private sealed class BoundedReconciliationProgress : IProgress<RewardSyncProgress>
    {
        internal static readonly BoundedReconciliationProgress Instance = new();
        public void Report(RewardSyncProgress value) { }
    }
}
