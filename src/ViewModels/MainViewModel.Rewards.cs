using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

namespace PmnMinerApp.ViewModels;

public sealed partial class MainViewModel
{
    private readonly RewardService _rewardService = new(cachePath: Path.Combine(SettingsService.Folder, "rewards.sqlite"));
    private RewardSession? _rewardSession;
    private RewardSnapshot? _rewardSnapshot;
    private int _rewardPages;

    public string RewardsCredited => FormatKrx(_rewardSnapshot?.Credited);
    public string RewardsPaid => FormatKrx(_rewardSnapshot?.Paid);
    public string RewardsScope => T(_rewardSession?.Source switch
    {
        RewardSource.Solo => "RewardsSoloScope",
        RewardSource.Suprnova => "RewardsPoolScope",
        RewardSource.Unavailable => "RewardsUnsupported",
        _ => "RewardsNoSession"
    });

    public string RewardsStatus
    {
        get
        {
            if (_rewardSession is not { Source: RewardSource.Solo or RewardSource.Suprnova } session) return "";
            if (_rewardSnapshot is { SyncState: RewardSyncState.Partial }) return T("RewardsPartial");
            if (_rewardSnapshot is { SyncState: RewardSyncState.Stale })
                return T(_rewardSnapshot.CheckedAt.HasValue ? "RewardsCached" : "RewardsUnavailable");
            if (_rewardSnapshot is null || _rewardSnapshot.SyncState == RewardSyncState.Syncing)
                return _rewardPages > 0 ? string.Format(RewardsCulture, T("RewardsSyncPages"), _rewardPages) : T("RewardsReading");
            if (_rewardSnapshot.SyncState == RewardSyncState.Reconciling) return T("RewardsReconciling");
            if (session.Ended is null && session.Source == RewardSource.Solo && session.AcceptedBlocks is > 0
                && _rewardSnapshot.Credited == 0) return T("RewardsAwaitingChain");
            return session.Ended is not null ? T("RewardsFinished") : T("RewardsLive");
        }
    }

    public string RewardsCheckedAt => _rewardSnapshot?.CheckedAt is DateTimeOffset checkedAt
        ? string.Format(RewardsCulture, T("RewardsCheckedAt"), checkedAt.ToLocalTime().ToString("G", RewardsCulture)) : "";

    public string RewardsCoverage => _rewardSnapshot?.CoveredThrough is DateTimeOffset coverage
        ? string.Format(RewardsCulture, T("RewardsCoveredThrough"), coverage.ToLocalTime().ToString("G", RewardsCulture)) : "";
    public string RewardsTimingText => _rewardSnapshot is { CheckedAt: DateTimeOffset verified, CoveredThrough: DateTimeOffset covered }
        ? string.Format(RewardsCulture, T("RewardsTimingShort"), verified.ToLocalTime().ToString("t", RewardsCulture),
            covered.ToLocalTime().ToString("t", RewardsCulture))
        : RewardsCheckedAt;
    public string RewardsTimingDetails => string.Join(Environment.NewLine,
        new[] { RewardsCheckedAt, RewardsCoverage }.Where(value => value.Length > 0));

    public string RewardsEscrow
    {
        get
        {
            if (_rewardSession is { Source: RewardSource.Suprnova })
            {
                var credits = _rewardSnapshot?.Credited is not null ? RewardEntries.Where(entry => entry.Kind == RewardKind.PoolCredit) : null;
                return string.Format(RewardsCulture, T("RewardsPoolBreakdown"),
                    FormatKrx(credits?.Where(entry => entry.Pending).Sum(entry => entry.Krx)),
                    FormatKrx(credits?.Where(entry => !entry.Pending).Sum(entry => entry.Krx)),
                    FormatKrx(_rewardSnapshot?.Paid));
            }
            if (_rewardSession is not { Source: RewardSource.Solo } session) return "";
            decimal? confirmed = _rewardSnapshot?.Paid is not null
                ? RewardEntries.Where(entry => entry.Kind == RewardKind.Escrow).Sum(entry => entry.Krx) : null;
            return string.Format(RewardsCulture, T("RewardsSoloBreakdown"), session.AcceptedBlocks?.ToString(RewardsCulture) ?? "—",
                FormatKrx(session.PendingEscrowSompi is long pending ? RewardService.InKrx(pending) : null),
                FormatKrx(confirmed));
        }
    }

    public bool CanShowRewardDetails => _rewardSnapshot?.Entries.Count > 0;
    internal IReadOnlyList<RewardEntry> RewardEntries => _rewardSnapshot?.Entries ?? [];

    internal string RewardDescription(RewardEntry entry) => T(entry.Kind switch
    {
        RewardKind.Block => "RewardBlock",
        RewardKind.Escrow => "RewardEscrow",
        RewardKind.PoolCredit => entry.Pending ? "RewardPoolPending" : "RewardPoolCredit",
        RewardKind.PoolPayout => "RewardPoolPayment",
        _ => throw new ArgumentOutOfRangeException(nameof(entry))
    });

    internal CultureInfo RewardsCulture => CultureInfo.GetCultureInfo(Language == "en" ? "en-US" : "fr-FR");
    internal string FormatKrx(decimal? amount) => amount is decimal value ? $"{value.ToString("0.########", RewardsCulture)} KRX" : "—";

    private void StartRewardSession(MinerConnection connection, string address, MiningSession? resume, string connectionKey)
    {
        _rewardSession = new(RewardService.SelectSource(connection), address, new DateTimeOffset(_minerStartedAtUtc), resume?.Id);
        StartHistorySession(_rewardSession, resume, connectionKey);
        _rewardSnapshot = resume is null ? null : resume.Rewards is { } previous
            ? previous with { SyncState = RewardSyncState.Syncing }
            : new(resume.Credited, resume.Paid, resume.SessionEntries, SyncState: RewardSyncState.Syncing);
        _rewardPages = 0;
        NotifyRewards();
        QueueRewardRefresh();
    }

    private void FinishRewardSession(bool interrupted = false)
    {
        if (_rewardSession is not { Ended: null } session) return;
        session.Ended = DateTimeOffset.UtcNow;
        FinishHistorySession(session, session.Ended.Value, interrupted);
        if (_rewardSnapshot is { } snapshot) _rewardSnapshot = snapshot with { SyncState = RewardSyncState.Reconciling };
        NotifyRewards();
        QueueReconciliation();
    }

    private void ObserveRewardStats(MinerApiStats? api)
    {
        if (_rewardSession is not { Source: RewardSource.Solo, Ended: null } session || api is null
            || api.MiningAddress is not null && !string.Equals(api.MiningAddress, session.Address, StringComparison.OrdinalIgnoreCase)
            || api.StartedEpochSeconds is long started && started < session.Started.ToUnixTimeSeconds() - 1)
            return;

        if (session.AcceptedBlocks == api.AcceptedBlocks && session.PendingEscrowSompi == api.EscrowPendingSompi) return;
        session.AcceptedBlocks = api.AcceptedBlocks;
        session.PendingEscrowSompi = api.EscrowPendingSompi;
        Raise(nameof(RewardsEscrow));
        Raise(nameof(RewardsStatus));
    }

    private void ObserveEscrowClaim(string line)
    {
        if (_rewardSession is not { Source: RewardSource.Solo } session
            || !line.Contains("EscrowWatcher: claim accepted", StringComparison.OrdinalIgnoreCase))
            return;

        var match = EscrowClaim().Match(line);
        if (!match.Success || !session.EscrowClaims.Add(match.Groups["tx"].Value)) return;
        SaveHistoryClaim(session);
        session.NextRefresh = DateTimeOffset.MinValue;
        if (session.Ended.HasValue) QueueReconciliation();
        else QueueRewardRefresh();
    }

    [GeneratedRegex(@"\btxid=(?<tx>[a-fA-F0-9]{64})\b")]
    private static partial Regex EscrowClaim();

    private Task? _rewardRefreshTask;

    private void QueueRewardRefresh()
    {
        if (_shutdownStarted || _rewardRefreshTask is { IsCompleted: false } || _rewardSession is not { Source: RewardSource.Solo or RewardSource.Suprnova, Refreshing: false, Ended: null } session)
            return;
        var now = DateTimeOffset.UtcNow;
        if (now < session.NextRefresh) return;

        session.Refreshing = true;
        session.NextRefresh = now.AddSeconds(session.Source == RewardSource.Suprnova ? 60 : 35);
        _rewardRefreshTask = RefreshRewardsAsync(session, now, session.EscrowClaims.ToArray(), _lifetime.Token);
    }

    private async Task RefreshRewardsAsync(RewardSession session, DateTimeOffset end, string[] claims, CancellationToken ct)
    {
        try
        {
            var progress = new Progress<RewardSyncProgress>(update =>
            {
                if (_shutdownStarted || !ReferenceEquals(_rewardSession, session) || !session.Refreshing) return;
                _rewardPages = update.Pages;
                if (_rewardSnapshot is null && update.Cached?.CheckedAt is not null)
                    _rewardSnapshot = update.Cached with { SyncState = RewardSyncState.Syncing };
                else if (update.Pages > 0 && _rewardSnapshot?.SyncState == RewardSyncState.Stale)
                    _rewardSnapshot = _rewardSnapshot with { SyncState = RewardSyncState.Syncing };
                NotifyRewards();
            });
            var snapshot = await _rewardService.ReadAsync(session.Source, session.Address, session.Started, end, claims, ct,
                session.Ended.HasValue ? null : progress);
            if (_shutdownStarted) return;
            if (snapshot.SyncState == RewardSyncState.Syncing && session.Ended is null)
                session.NextRefresh = DateTimeOffset.UtcNow.AddSeconds(3);
            if (!_history.TryGetValue(session.Id, out var record)) return;
            var run = record.MiningRuns.FirstOrDefault(part => part.Started == session.Started);
            if (run is not null && run.Ended is null && ReferenceEquals(_rewardSession, session))
                ApplyRunRewards(record, run, snapshot);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { if (!_shutdownStarted) AddApplicationLog(ex.Message, LogSeverity.Warning); }
        finally
        {
            session.Refreshing = false;
            if (ReferenceEquals(_rewardSession, session) && !_shutdownStarted) NotifyRewards();
        }
    }

    private void NotifyRewards()
    {
        Raise(nameof(RewardsCredited));
        Raise(nameof(RewardsPaid));
        Raise(nameof(RewardsScope));
        Raise(nameof(RewardsStatus));
        Raise(nameof(RewardsCheckedAt));
        Raise(nameof(RewardsCoverage));
        Raise(nameof(RewardsTimingText));
        Raise(nameof(RewardsTimingDetails));
        Raise(nameof(RewardsEscrow));
        Raise(nameof(CanShowRewardDetails));
    }
}
