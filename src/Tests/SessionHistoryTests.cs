using System.Text.Json;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

internal static class SessionHistoryTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        check(SessionHistoryStore.TryParseRate(" 0,2001 ", out var commaRate) && commaRate == 0.2001m
            && SessionHistoryStore.TryParseRate("0.2001", out var pointRate) && pointRate == commaRate,
            "both decimal separators preserve the electricity rate");
        check(SessionHistoryStore.TryParseRate(" ", out var blankRate) && blankRate is null
            && SessionHistoryStore.TryParseRate("0", out var zeroRate) && zeroRate == 0
            && !SessionHistoryStore.TryParseRate("1,000.20", out _)
            && !SessionHistoryStore.TryParseRate("-0,2001", out _)
            && !SessionHistoryStore.TryParseRate("1000,01", out _),
            "blank and zero rates are valid, while ambiguous or out-of-range input is rejected");

        check(SessionHistoryStore.TryParseKrxPrice("0,1234567", out var krxPrice) && krxPrice == 0.1234567m
            && SessionHistoryStore.TryParseKrxPrice("0.0000001", out var smallPrice) && smallPrice == 0.0000001m
            && SessionHistoryStore.TryParseKrxPrice("", out var blankPrice) && blankPrice is null
            && !SessionHistoryStore.TryParseKrxPrice("0,00000001", out _)
            && !SessionHistoryStore.TryParseKrxPrice("-0.1234567", out _)
            && !SessionHistoryStore.TryParseKrxPrice("1,234.567", out _),
            "KRX prices accept either separator, preserve seven decimals, and reject invalid precision");

        var start = DateTimeOffset.Parse("2026-09-02T08:00:00Z");
        SessionGpu[] gpus = [new(0, "GPU 0", 3, 1), new(3, "GPU 3")];
        var measurements = new SessionMeasurement(gpus);
        Dictionary<int, GpuMetrics> Power(double first, double second) =>
            new() { [0] = new(0, 0, first, 0, 0, 0, 0), [3] = new(3, 0, second, 0, 0, 0, 0) };

        measurements.Observe(start, Power(100, 200), 2);
        check(measurements.Kwh(0) is null && measurements.AverageHashrateMh is null, "one sample represents no duration");
        measurements.Observe(start.AddSeconds(2), Power(200, 200), 4);
        measurements.Observe(start.AddSeconds(5), Power(100, 0), 8);
        measurements.Observe(start.AddSeconds(25), Power(250, double.NaN), null);
        measurements.Observe(start.AddSeconds(27), Power(250, 300), 0);
        measurements.Observe(start.AddSeconds(26), Power(300, 300), 3);
        check(Math.Abs(measurements.Kwh(0)!.Value - 1250d / 3_600_000) < 1e-12, "energy integrates valid irregular samples and skips long gaps");
        check(Math.Abs(measurements.Kwh(3)!.Value - 400d / 3_600_000) < 1e-12, "per-GPU missing readings do not bridge intervals");
        check(Math.Abs(measurements.AverageHashrateMh!.Value - 4.8) < 1e-12, "average hashrate is weighted by measured time");

        var paidAt = start.AddHours(18);
        var payout = new RewardEntry("first", RewardKind.PoolPayout, paidAt, 2.3m, new string('a', 64));
        var active = new MiningSession(Guid.NewGuid(), RewardSource.Suprnova, "keryx:wallet", start, start.AddMinutes(1), null, false,
            measurements.AverageHashrateMh, 0.25m, null, null, gpus.Select(gpu => gpu with { Kwh = measurements.Kwh(gpu.Index) }).ToArray(),
            [], [], KrxPrice: 0.0000001m);
        var closed = active with { Id = Guid.NewGuid(), Ended = active.Updated, KrxPrice = 0.1234567m };
        closed = closed with { Credited = 0.7m, Paid = 0m, Payouts = [payout] };
        check(closed.Cost == (decimal)closed.Kwh!.Value * 0.25m, "cost uses the session's saved tariff");

        var valued = closed with { Credited = 3m, Paid = 9m, Rate = 0.2001m, Gpus = [gpus[0] with { Kwh = 1d }] };
        check(valued.EstimatedNet() == 0.1702701m
            && (valued with { KrxPrice = 0.0000001m }).EstimatedNet() == -0.2000997m
            && (valued with { KrxPrice = null }).EstimatedNet() is null
            && (valued with { Credited = null }).EstimatedNet() is null
            && (valued with { Rate = null }).EstimatedNet() is null
            && (valued with { Credited = 0m, KrxPrice = 0 }).EstimatedNet() == -0.2001m,
            "net estimates use credited rewards and recorded electricity costs, with unknown inputs kept blank");

        check(valued.KrxPerKwh == 3m && (valued with { Started = valued.Ended!.Value.AddHours(-1) }).KrxPerHour == 3m
            && (valued with { Gpus = [] }).KrxPerKwh is null && (valued with { Started = valued.Ended!.Value }).KrxPerHour is null
            && (valued with { Credited = null }).KrxPerHour is null, "comparison ratios use credited rewards and leave missing denominators blank");

        var directory = Path.Combine(Path.GetTempPath(), $"pmn-history-{Guid.NewGuid():N}");
        try
        {
            var store = new SessionHistoryStore(directory);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "electricity-rate.json"), "0.2001");
            check(await store.LoadValuationRatesAsync() == new SessionValuationRates(0.2001m, null),
                "existing electricity settings migrate without requiring a KRX price");
            await Task.WhenAll(store.SaveAsync(active), store.SaveAsync(closed),
                store.SaveValuationRatesAsync(new(commaRate, krxPrice)));
            check(await store.LoadValuationRatesAsync() == new SessionValuationRates(0.2001m, 0.1234567m),
                "default rates retain their precision after reload");
            var legacy = valued with { Id = Guid.NewGuid(), KrxPrice = null };
            var legacyPath = Path.Combine(directory, $"{legacy.Id:N}.session.json");
            var legacyJson = JsonSerializer.SerializeToNode(legacy, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
            legacyJson.Remove("krxPrice");
            await File.WriteAllTextAsync(legacyPath, legacyJson.ToJsonString());

            await store.SaveValuationRatesAsync(new(0.30m, 0.7654321m));
            var warnings = new List<string>();
            var loaded = await store.LoadAsync(warnings.Add);
            var older = loaded.Single(session => session.Id == legacy.Id);
            check(older.Rate == legacy.Rate && older.KrxPrice is null && older.EstimatedNet() is null,
                "older records retain their electricity rates and leave the unknown KRX price empty");
            File.Delete(legacyPath);
            var recovered = loaded.Single(session => session.Id == active.Id);
            var completed = loaded.Single(session => session.Id == closed.Id);
            check(warnings.Count == 0 && loaded.Length == 3, "independent records reload from disk");
            check(recovered.Interrupted && recovered.Ended == active.Updated, "an abandoned session ends at its last saved checkpoint");
            check(completed.Gpus[0].Accepted == 3 && completed.Gpus[1].Accepted is null && completed.Payouts.Single().At == paidAt,
                "known and missing per-GPU counters and the actual payout timestamp survive reload");
            check(await store.LoadValuationRatesAsync() == new SessionValuationRates(0.30m, 0.7654321m)
                && completed.Rate == 0.25m && completed.KrxPrice == 0.1234567m
                && recovered.Rate == active.Rate && recovered.KrxPrice == 0.0000001m,
                "changing defaults preserves both saved rates for ended and interrupted sessions");
            var csv = Path.Combine(directory, "export.csv");
            await SessionHistoryStore.ExportCsvAsync(csv, [valued, recovered with { Payouts = [payout] }], []);
            var lines = await File.ReadAllLinesAsync(csv);
            check(lines.Length == 7 && lines.Count(line => line.StartsWith("\"payout\"")) == 1 && lines[^1].Contains(paidAt.ToString("O")),
                "CSV exports each duplicate wallet payout once with its on-chain timestamp");
            check(lines[1].Contains("\"0.1234567\",\"0.1702701\",") && lines[3].Contains("\"0.0000001\",\"\","),
                "CSV exports the reference price and estimated result and leaves an unknown result empty");
            var runOne = new MiningRun(start, start.AddHours(1), []);
            var runTwo = new MiningRun(start.AddHours(18), start.AddHours(19), []);
            var receipt = payout with { At = start.AddHours(18).AddMinutes(1) };
            var pausedReceipt = payout with { At = start.AddHours(3), TransactionId = new string('b', 64) };
            var resumed = (valued with { Runs = [runOne, runTwo], Ended = runTwo.Ended, Updated = runTwo.Ended!.Value,
                Payouts = [pausedReceipt] }).WithVerifiedRewards(new(3m, receipt.Krx, [receipt],
                    CheckedAt: runTwo.Ended, CoveredThrough: runTwo.Ended));
            check(resumed.Duration == TimeSpan.FromHours(2) && resumed.Rate == valued.Rate && resumed.KrxPrice == valued.KrxPrice
                && resumed.SessionEntries.SequenceEqual([receipt]) && resumed.ArchivedWalletPayouts!.SequenceEqual([pausedReceipt]),
                "resuming excludes idle time, retains rates and keeps off-session receipts out of the verified projection");
            await SessionHistoryStore.ExportCsvAsync(csv, [resumed], []);
            var projected = (await File.ReadAllLinesAsync(csv)).Where(row => row.StartsWith("\"payout\"", StringComparison.Ordinal)).ToArray();
            check(projected.Length == 2 && projected.Any(row => row.Contains(resumed.Id.ToString()) && row.Contains(receipt.TransactionId!))
                && projected.Any(row => !row.Contains(resumed.Id.ToString()) && row.Contains(pausedReceipt.TransactionId!)),
                "CSV links the same verified payout to the session and preserves unmatched wallet receipts separately");
            check((valued with { Gpus = [gpus[0] with { Kwh = 1d }, gpus[1]] }).KrxPerKwh is null,
                "incomplete GPU energy cannot inflate the comparison ratio");

            var savedPath = Path.Combine(directory, $"{completed.Id:N}.session.json");
            var original = await File.ReadAllTextAsync(savedPath);
            await store.DeleteAsync(completed.WalletActivity, warnings.Add);
            await store.SaveAsync(completed);
            check(!File.Exists(savedPath), "deleted session data is removed and a stale save cannot recreate it");

            // Simulate a writer crossing the delete on another app instance.
            await File.WriteAllTextAsync(savedPath, original);
            var remaining = await store.LoadAsync(warnings.Add);
            var retained = await store.LoadDeletedWalletActivityAsync(warnings.Add);
            check(remaining.Length == 1 && remaining[0].Id == recovered.Id && retained.Single().Payouts.Single().At == paidAt,
                "a deleted session stays hidden after reload while its wallet payment is retained");

            await SessionHistoryStore.ExportCsvAsync(csv, remaining, retained);
            lines = await File.ReadAllLinesAsync(csv);
            check(lines.Length == 5 && lines.All(line => !line.Contains(completed.Id.ToString()))
                && lines[^1].StartsWith("\"payout\"") && lines[^1].Contains(paidAt.ToString("O")),
                "the CSV omits deleted session statistics and still includes recorded wallet payments");
            await File.WriteAllTextAsync(Path.Combine(directory, "damaged.session.json"), "{");
            await File.WriteAllTextAsync(Path.Combine(directory, $"{Guid.NewGuid():N}.session.json"), "null");
            var invalid = recovered with { Id = Guid.NewGuid(), Runs = [null!] };
            await store.SaveAsync(invalid);
            check((await store.LoadAsync(warnings.Add)).Length == 1 && warnings.Count == 3,
                "invalid JSON, a null record, and a malformed run each leave intact sessions readable");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
