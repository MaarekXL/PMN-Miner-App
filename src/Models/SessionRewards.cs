namespace PmnMinerApp.Models;

internal enum RewardSource { Solo, Suprnova, Unavailable }
internal enum RewardKind { Block, Escrow, PoolCredit, PoolPayout }

internal sealed record RewardEntry(string Id, RewardKind Kind, DateTimeOffset At, decimal Krx, string? TransactionId = null, bool Pending = false);

internal enum RewardSyncState { Ready, Syncing, Stale, Reconciling }
internal sealed record RewardSnapshot(decimal? Credited, decimal? Paid, IReadOnlyList<RewardEntry> Entries,
    DateTimeOffset? CheckedAt = null, RewardSyncState SyncState = RewardSyncState.Ready, int Pages = 0, DateTimeOffset? CoveredThrough = null);
internal sealed record RewardWindow(Guid SessionId, RewardSource Source, string Address, DateTimeOffset Start, DateTimeOffset End);
internal sealed record RewardSyncProgress(int Pages, RewardSnapshot? Cached = null);

internal sealed class RewardSession(RewardSource source, string address, DateTimeOffset started, Guid? id = null)
{
    internal Guid Id { get; } = id ?? Guid.NewGuid();
    internal RewardSource Source { get; } = source;
    internal string Address { get; } = address;
    internal DateTimeOffset Started { get; } = started;
    internal DateTimeOffset? Ended { get; set; }
    internal DateTimeOffset NextRefresh { get; set; }
    internal bool Refreshing { get; set; }
    internal HashSet<string> EscrowClaims { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal long? PendingEscrowSompi { get; set; }
    internal long? ClaimedEscrowSompi { get; set; }
    internal long? AcceptedBlocks { get; set; }
}
