using PmnMinerApp.Models;
using PmnMinerApp.Services;

namespace PmnMinerApp.ViewModels;

internal sealed class HistoryPresentation(MainViewModel model)
{
    internal sealed record SessionRow(Guid Id, string When, string Description);

    internal static string Source(RewardSource source) =>
        source switch { RewardSource.Solo => "Solo", RewardSource.Suprnova => "Suprnova", _ => T("HistoryOtherPool") };

    internal string When(DateTimeOffset at) => at.ToLocalTime().ToString("g", model.RewardsCulture);

    internal SessionRow[] Rows(MiningSession[] history) => history.Select(session => new SessionRow(session.Id,
        When(session.Started), $"{Source(session.Source)}  ·  {Status(session)}")).ToArray();

    internal object GetDetail(MiningSession session, string? payoutStatus, Func<string, object?> resource)
    {
        var payouts = session.SessionEntries;
        payoutStatus ??= session.Rewards?.SyncState switch
        {
            RewardSyncState.Stale => T("RewardsCached"),
            RewardSyncState.Partial => T("RewardsPartial"),
            RewardSyncState.Reconciling => T("RewardsReconciling"),
            RewardSyncState.Syncing => T("RewardsReading"),
            null when payouts.Length > 0 => T("HistoryLegacyRewards"),
            _ => null
        };
        var net = session.EstimatedNet();
        return new
        {
            Heading = $"{Source(session.Source)}  ·  {When(session.Started)}",
            Wallet = session.Address,
            Duration = $"{(long)session.Duration.TotalHours:00}:{session.Duration.Minutes:00}:{session.Duration.Seconds:00}",
            Hashrate = session.AverageHashrateMh is double mh ? $"{mh.ToString("0.00", model.RewardsCulture)} MH/s" : "—",
            Energy = model.FormatEnergy(session.Kwh),
            Cost = model.FormatCost(session.Cost),
            EstimatedNet = model.FormatSessionNet(net),
            NetBrush = resource(net switch { > 0 => "Cyan", < 0 => "RedText", _ => "Ink" }),
            Tariff = session.Rate is decimal rate ? $"{rate.ToString(model.RewardsCulture)} €/kWh" : "—",
            ReferencePrice = session.KrxPrice?.ToString("0.0000000", model.RewardsCulture) ?? "—",
            Credited = model.FormatKrx(session.Credited),
            Paid = model.FormatKrx(session.Paid),
            GpuHeading = T(session.Source == RewardSource.Solo ? "HistoryGpuBlocks" : "HistoryGpuShares"),
            Gpus = session.Gpus.Select(gpu => new
            {
                gpu.Name,
                Counters = $"{gpu.Accepted?.ToString(model.RewardsCulture) ?? "—"} / {gpu.Rejected?.ToString(model.RewardsCulture) ?? "—"}",
                Energy = model.FormatEnergy(gpu.Kwh)
            }).ToArray(),
            PayoutStatus = payoutStatus ?? (payouts.Length == 0 ? T("HistoryNoPayouts") : ""),
            Payouts = payouts.Select(payout =>
            {
                var transaction = RewardService.TransactionLink(payout.TransactionId);
                return new
                {
                    When = $"{When(payout.At)} · {model.RewardDescription(payout)}",
                    Amount = model.FormatKrx(payout.Krx),
                    Transaction = transaction,
                    CanOpenTransaction = transaction is not null
                };
            }).ToArray()
        };
    }

    internal (Guid? SessionId, string Electricity, string KrxPrice, string Scope) ValuationFields()
    {
        var active = model.ActiveHistorySession;
        var rates = active is null ? model.DefaultValuationRates : new(active.Rate, active.KrxPrice);
        return (active?.Id, rates.Electricity?.ToString(model.RewardsCulture) ?? "",
            rates.KrxPrice?.ToString("0.0000000", model.RewardsCulture) ?? "",
            T(active is null ? "HistoryNextSessionRates" : "HistoryActiveSessionRates"));
    }

    internal static string? ValidateRates(string rateText, string priceText, out SessionValuationRates rates)
    {
        rates = new(null, null);
        if (!SessionHistoryStore.TryParseRate(rateText, out var rate)) return "HistoryInvalidRate";
        if (!SessionHistoryStore.TryParseKrxPrice(priceText, out var price)) return "HistoryInvalidKrxPrice";
        rates = new(rate, price);
        return null;
    }

    private static string T(string key) => MainViewModel.HistoryText(key);
    private static string Status(MiningSession session) =>
        T(session.Interrupted ? "HistoryInterrupted" : session.Ended is null ? "HistoryRunning" : "HistoryEnded");
}
