namespace PmnMinerApp.Models;

internal enum InferenceStanding { NotRegistered, Serving, Struck, Suspended }

internal sealed record InferenceTotals(long Answered, long Paid);
internal sealed record InferenceServiceStanding(InferenceStanding State, long ConsecutiveMisses, long LifetimeStrikes);

internal sealed record InferenceWalletSnapshot(InferenceTotals? Totals = null, InferenceServiceStanding? Standing = null)
{
    internal bool Complete => Totals is not null && Standing is not null;
    internal bool HasData => Totals is not null || Standing is not null;

    internal InferenceWalletSnapshot Update(InferenceWalletSnapshot latest) =>
        new(latest.Totals ?? Totals, latest.Standing ?? Standing);
}
