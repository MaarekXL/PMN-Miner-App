using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

internal static class RewardsTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        const string address = "keryx:example-address";
        var start = DateTimeOffset.UtcNow.AddMinutes(-60);
        var end = start.AddMinutes(45);
        var confirmed = start.AddMinutes(15);
        var before = start.AddMinutes(-1);
        var after = end.AddSeconds(1);
        var coinbase = new string('a', 64);
        var escrow = new string('b', 64);
        var transfer = new string('c', 64);
        var late = new string('d', 64);
        var block = new string('e', 64);
        var paid = new string('f', 64);

        var rows = new[]
        {
            Row(coinbase, true), Row(coinbase, true), Row(transfer, false), Row(late, true)
        };
        var fixture = new FixtureHandler(uri =>
        {
            var path = uri.AbsolutePath;
            if (path.StartsWith("/api/v1/addresses/", StringComparison.Ordinal))
                return new { transactions = rows };
            if (path == $"/api/v1/blocks/{block}")
                return new { timestamp_ms = confirmed.ToUnixTimeMilliseconds() };
            if (path == $"/api/v1/transactions/{coinbase}")
                return Transaction(confirmed, true, true, 200_000_000, 25);
            if (path == $"/api/v1/transactions/{escrow}")
                return Transaction(confirmed, true, false, 40_000_000);
            if (path == $"/api/v1/transactions/{late}")
                return Transaction(after, true, true, 3_000_000_000);
            if (path == $"/api/v1/transactions/{paid}")
                return Transaction(confirmed, true, false, 910_000_000);
            if (path.EndsWith("/payments", StringComparison.Ordinal) && uri.Query.Contains("type=Credit", StringComparison.Ordinal))
                return new[] { Payment(1, "Credit", confirmed, 4.25m, "pending"), Payment(1, "Credit", confirmed, 4.25m, "pending"),
                    Payment(2, "Credit", before, 9m, "confirmed"), Payment(3, "Credit", confirmed, 40m, "reverted") };
            if (path.EndsWith("/payments", StringComparison.Ordinal) && uri.Query.Contains("type=Debit", StringComparison.Ordinal))
                return new[] { Payment(4, "Debit", before, 9.40m, "paid", paid), Payment(5, "Debit", confirmed, 1m, "pending") };
            throw new InvalidOperationException($"Unexpected request: {uri}");
        });
        using var rewards = new RewardService(fixture);

        check(RewardService.SelectSource(MinerConnection.Solo("127.0.0.1", 22110)) == RewardSource.Solo, "solo reward source");
        check(RewardService.SelectSource(MinerConnection.Pool("stratum+ssl://krx.suprnova.cc:4405")) == RewardSource.Suprnova, "Suprnova reward source");
        check(RewardService.SelectSource(MinerConnection.Pool("stratum+tcp://krx.suprnova.cc.example:4404")) == RewardSource.Unavailable, "unrelated pools do not disclose the payout address");
        var solo = await rewards.ReadAsync(RewardSource.Solo, address, start, end, [escrow, escrow], CancellationToken.None);
        check(solo.Credited == 2.00000025m && solo.Paid == 2.40000025m && solo.Entries.Count == 2,
            "solo sums wallet outputs once, excludes unrelated transfers and post-session rewards, includes escrow payouts only under Paid");

        var pool = await rewards.ReadAsync(RewardSource.Suprnova, address, start, end, [], CancellationToken.None);
        check(pool.Credited == 0m && pool.Paid == 9.10m && pool.Entries.Count == 2 && pool.Entries.Any(entry => entry.Pending),
            "Suprnova keeps pending round credits separate from confirmed totals and verifies net on-chain payouts");
        check(RewardService.TransactionLink(paid)?.AbsoluteUri.EndsWith(paid, StringComparison.Ordinal) == true
            && RewardService.TransactionLink("../bogus") is null, "transaction links require a valid ID");

        using var healthy = new RewardService(new FixtureHandler(uri => uri.Host == "krx.suprnova.cc"
            ? Array.Empty<object>() : new { transactions = Array.Empty<object>() }));
        var empty = await healthy.ReadAsync(RewardSource.Suprnova, address, start, end, [], CancellationToken.None);
        check(empty.Credited == 0 && empty.Paid == 0, "observed empty ledger returns zero");
        using var failed = new RewardService(new FixtureHandler(_ => throw new HttpRequestException("Temporary outage")));
        var unavailable = await failed.ReadAsync(RewardSource.Suprnova, address, start, end, [], CancellationToken.None);
        check(unavailable.Credited is null && unavailable.Paid is null, "source errors are not displayed as zero");

        using var inference = new RewardService(new FixtureHandler(uri =>
        {
            check(uri.Host == "keryx-labs.com" && uri.AbsolutePath.StartsWith("/api/v1/addresses/keryx%3Aexample-address/", StringComparison.OrdinalIgnoreCase),
                "inference queries use the configured public address");
            return uri.AbsolutePath.EndsWith("/inferences-served", StringComparison.Ordinal)
                ? new { answered = 73, served = 2 }
                : (object)new { is_miner = true, consecutive_misses = 0, lifetime_strikes = 3, suspended_until_daa_score = (long?)null };
        }));
        var serving = await inference.ReadInferenceWalletAsync(address, CancellationToken.None);
        check(serving.Complete && serving.Totals == new InferenceTotals(73, 2)
            && serving.Standing == new InferenceServiceStanding(InferenceStanding.Serving, 0, 3),
            "answers, paid counts and historical strikes are distinct");

        using var suspended = new RewardService(new FixtureHandler(uri =>
        {
            if (uri.AbsolutePath.EndsWith("/inferences-served", StringComparison.Ordinal))
                throw new HttpRequestException("Temporary explorer outage");
            return new { is_miner = true, consecutive_misses = 0, lifetime_strikes = 4, suspended_until_daa_score = 123456L };
        }));
        var partial = await suspended.ReadInferenceWalletAsync(address, CancellationToken.None);
        check(!partial.Complete && partial.Totals is null && partial.Standing?.State == InferenceStanding.Suspended
            && serving.Update(partial).Totals == serving.Totals, "a partial response preserves last known counts and suspension takes precedence");

        using var struck = new RewardService(new FixtureHandler(uri =>
            uri.AbsolutePath.EndsWith("/inferences-served", StringComparison.Ordinal)
                ? new { served = 5 }
                : (object)new { is_miner = true, consecutive_misses = 1, lifetime_strikes = 2 }));
        var legacy = await struck.ReadInferenceWalletAsync(address, CancellationToken.None);
        check(legacy.Totals == new InferenceTotals(5, 5) && legacy.Standing?.State == InferenceStanding.Struck,
            "legacy answered data falls back to served and an active miss displays struck");

        using var malformed = new RewardService(new FixtureHandler(uri =>
            uri.AbsolutePath.EndsWith("/inferences-served", StringComparison.Ordinal)
                ? new { answered = 8 }
                : (object)new { is_miner = true, consecutive_misses = 0 }));
        var missing = await malformed.ReadInferenceWalletAsync(address, CancellationToken.None);
        check(!missing.HasData, "missing response fields stay unavailable");

        await CheckPersistentSoloScanAsync(check);
        await CheckPersistentPoolRewardsAsync(check);
        await CheckPartialPoolPayoutsAsync(check);
        CheckLookupRetention(check);
        await CheckClosedRunReconciliationAsync(check);

        object Row(string id, bool isCoinbase) => new { tx_id = id, block_hash = block, is_coinbase = isCoinbase, is_spend = false };
        object Transaction(DateTimeOffset at, bool accepted, bool isCoinbase, params long[] amounts) => new
        {
            is_accepted = accepted, is_coinbase = isCoinbase, block = new { timestamp_ms = at.ToUnixTimeMilliseconds() },
            outputs = amounts.Select(amount => new { address, amount_sompi = amount })
                .Append(new { address = "keryx:unrelated", amount_sompi = 9_000_000_000L })
        };
        object Payment(int id, string type, DateTimeOffset created, decimal amount, string status, string? tx = null) =>
            new { id, type, created, amount = amount.ToString(System.Globalization.CultureInfo.InvariantCulture), status, transactionConfirmationData = tx };
    }

    private static async Task CheckPersistentSoloScanAsync(Action<bool, string> check)
    {
        const string address = "keryx:cached-test";
        const int initialRows = 1080;
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var end = start.AddMinutes(initialRows + 1);
        var rowCount = initialRows;
        var details = 0;
        var addressReads = new List<long?>();
        var isOffline = false;
        string Id(int index) => index.ToString("x64");
        long At(int index) => start.AddMinutes(index).ToUnixTimeMilliseconds();

        object Response(Uri uri)
        {
            if (isOffline) throw new HttpRequestException("Temporary outage");
            if (uri.AbsolutePath.Contains("/addresses/", StringComparison.Ordinal))
            {
                const string cursorKey = "before_daa=";
                var cursor = uri.Query.Split('&').FirstOrDefault(part => part.StartsWith(cursorKey, StringComparison.Ordinal));
                var before = cursor is null ? (long?)null : long.Parse(cursor[cursorKey.Length..]);
                addressReads.Add(before);
                var rows = Enumerable.Range(1, rowCount).Reverse().Where(index => before is null || index < before).Take(50)
                    .Select(index => new { tx_id = Id(index), block_hash = Id(index), daa_score = index, is_coinbase = true, is_spend = false })
                    .ToArray();
                return new { transactions = rows };
            }
            var index = Convert.ToInt32(uri.Segments[^1][^8..], 16);
            if (uri.AbsolutePath.Contains("/blocks/", StringComparison.Ordinal)) return new { timestamp_ms = At(index) };
            Interlocked.Increment(ref details);
            return new
            {
                is_accepted = true, is_coinbase = true,
                block = new { timestamp_ms = At(index) },
                outputs = new[] { new { address, amount_sompi = 100_000_000L } }
            };
        }

        var path = Path.Combine(Path.GetTempPath(), $"pmn-reward-cache-{Guid.NewGuid():N}");
        var database = Path.Combine(path, "rewards.sqlite");
        var progress = new ScanProgress();
        try
        {
            using (var first = new RewardService(new FixtureHandler(Response), database))
            {
                var chunk = await first.ReadAsync(RewardSource.Solo, address, start, end, [], CancellationToken.None, progress);
                check(chunk.SyncState == RewardSyncState.Syncing && chunk.Pages == 4 && chunk.Credited is null,
                    "an unfinished backfill reports progress and does not display a partial total");
            }

            addressReads.Clear();
            using var resumed = new RewardService(new FixtureHandler(Response), database);
            RewardSnapshot result;
            do
            {
                result = await resumed.ReadAsync(RewardSource.Solo, address, start, end, [], CancellationToken.None, progress);
            } while (result.SyncState == RewardSyncState.Syncing && result.Pages <= 24);

            check(addressReads.FirstOrDefault().HasValue && result.SyncState == RewardSyncState.Ready
                && result.Credited == initialRows && result.Paid == initialRows && result.Entries.Count == initialRows,
                "a fresh app instance resumes the SQLite cursor and credits more than 1000 transactions exactly once");

            rowCount = initialRows + 2;
            var oldDetails = details;
            addressReads.Clear();
            var incremental = await resumed.ReadAsync(RewardSource.Solo, address, start, end.AddMinutes(2), [], CancellationToken.None, progress);
            check(incremental.Credited == rowCount && incremental.Paid == rowCount && addressReads.Count == 1
                && details - oldDetails <= 2 && incremental.CheckedAt.HasValue,
                "incremental refresh reuses existing explorer confirmations and only looks up new transactions");

            isOffline = true;
            using var offline = new RewardService(new FixtureHandler(Response), database);
            var cached = await offline.ReadAsync(RewardSource.Solo, address, start, end.AddMinutes(3), [], CancellationToken.None, progress);
            check(cached.SyncState == RewardSyncState.Stale && cached.Credited == rowCount && cached.Paid == rowCount
                && cached.CheckedAt?.ToUnixTimeMilliseconds() == incremental.CheckedAt?.ToUnixTimeMilliseconds() && cached.Entries.Count == rowCount,
                "a failed refresh across restart preserves the last verified totals and timestamp");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    private static async Task CheckPersistentPoolRewardsAsync(Action<bool, string> check)
    {
        const string address = "keryx:pool-cache";
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var paidAt = start.AddMinutes(15);
        var end = start.AddHours(1);
        var payoutId = new string('a', 64);
        var creditStatus = "pending";
        var txReads = 0;
        var unavailable = false;
        object Response(Uri uri)
        {
            if (unavailable) throw new HttpRequestException("Temporary outage");
            if (uri.Query.Contains("type=Credit", StringComparison.Ordinal))
                return new[] { new { id = 1, type = "Credit", created = paidAt, amount = 5m, status = creditStatus } };
            if (uri.Query.Contains("type=Debit", StringComparison.Ordinal))
                return new[] { new { id = 2, type = "Debit", created = paidAt.AddDays(-8), amount = 4m,
                    status = "paid", transactionConfirmationData = payoutId } };
            Interlocked.Increment(ref txReads);
            return new
            {
                is_accepted = true, is_coinbase = false,
                block = new { timestamp_ms = paidAt.ToUnixTimeMilliseconds() },
                outputs = new[] { new { address, amount_sompi = 400_000_000L } }
            };
        }

        var path = Path.Combine(Path.GetTempPath(), $"pmn-pool-cache-{Guid.NewGuid():N}");
        try
        {
            using var service = new RewardService(new FixtureHandler(Response), Path.Combine(path, "rewards.sqlite"));
            var first = await service.ReadAsync(RewardSource.Suprnova, address, start, end, [], CancellationToken.None);
            creditStatus = "confirmed";
            var updated = await service.ReadAsync(RewardSource.Suprnova, address, start, end.AddMinutes(1), [], CancellationToken.None);
            check(first.Credited == 0m && first.Entries.Any(entry => entry.Pending) && updated.Entries.All(entry => !entry.Pending)
                && updated.Credited == 5m && updated.Paid == 4m && txReads == 1,
                "pool confirmation replaces a pending credit and a much earlier debit still matches its verified payout");
            unavailable = true;
            var cached = await service.ReadAsync(RewardSource.Suprnova, address, start, end.AddMinutes(2), [], CancellationToken.None);
            check(cached.SyncState == RewardSyncState.Stale && cached.Credited == 5m && cached.Paid == 4m,
                "an unavailable pool preserves the last verified credit and payout");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    private static async Task CheckPartialPoolPayoutsAsync(Action<bool, string> check)
    {
        const string address = "keryx:partial-payout-test";
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var end = start.AddHours(1);
        var recent = new string('b', 64);
        var old = new string('a', 64);
        var obsoleteLookups = 0;
        var validLookups = 0;
        var omitObsoleteDebit = false;
        object Response(Uri uri)
        {
            if (uri.Query.Contains("type=Credit", StringComparison.Ordinal)) return Array.Empty<object>();
            if (uri.Query.Contains("type=Debit", StringComparison.Ordinal))
            {
                object Row(int id, string hash, DateTimeOffset at) => new
                    { id, type = "Debit", created = at, amount = 4m, status = "paid", transactionConfirmationData = hash };
                var valid = Row(2, recent, start.AddMinutes(5));
                return omitObsoleteDebit ? new[] { valid } : new[] { Row(1, old, start.AddDays(-90)), valid };
            }
            if (uri.AbsolutePath.EndsWith(old, StringComparison.Ordinal))
            {
                obsoleteLookups++;
                throw new HttpRequestException("No longer indexed", null, HttpStatusCode.NotFound);
            }
            validLookups++;
            return new
            {
                is_accepted = true, is_coinbase = false,
                block = new { timestamp_ms = start.AddMinutes(15).ToUnixTimeMilliseconds() },
                outputs = new[] { new { address, amount_sompi = 400_000_000L } }
            };
        }

        var path = Path.Combine(Path.GetTempPath(), $"pmn-partial-pool-{Guid.NewGuid():N}");
        var database = Path.Combine(path, "rewards.sqlite");
        var window = new RewardWindow(Guid.NewGuid(), RewardSource.Suprnova, address, start, end);
        try
        {
            using (var original = new RewardService(new FixtureHandler(Response), database))
            {
                var partial = await original.ReadAsync(window.Source, address, start, end, [], CancellationToken.None);
                check(partial.SyncState == RewardSyncState.Partial && partial.Paid == 4m && partial.CoveredThrough is null
                    && partial.Entries.Single().TransactionId == recent && validLookups == 1 && obsoleteLookups == 1,
                    "an obsolete 404 cannot block known Suprnova payments or declare the scan complete");
            }
            using var reopened = new RewardService(new FixtureHandler(Response), database);
            var stored = await reopened.ReadStoredAsync([window], CancellationToken.None);
            check(stored[(window.SessionId, start)] is { SyncState: RewardSyncState.Partial, Paid: 4m },
                "partial status and confirmed payments survive a database reopen");
            var second = await reopened.ReadAsync(window.Source, address, start, end, [], CancellationToken.None);
            check(second.SyncState == RewardSyncState.Partial && obsoleteLookups == 1 && validLookups == 1,
                "an unresolved transaction backs off across refreshes and valid confirmations are reused");
            omitObsoleteDebit = true;
            var recovered = await reopened.ReadAsync(window.Source, address, start, end, [], CancellationToken.None);
            check(recovered.SyncState == RewardSyncState.Ready && recovered.Paid == 4m && recovered.CoveredThrough >= end.AddMilliseconds(-1),
                "clearing the outstanding source result completes the coverage without changing verified amounts");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    private static void CheckLookupRetention(Action<bool, string> check)
    {
        using var cache = new RewardCache(null);
        var now = DateTimeOffset.UtcNow;
        var storedReward = new RewardEntry("old", RewardKind.PoolPayout, now.AddDays(-5), 4m, new string('a', 64));
        cache.Save("session:paid", new(now, now, [storedReward]));
        var scan = new SoloRewardScan(now.AddDays(-5), now, 10, 4);
        cache.Checkpoint("solo:credit", scan, [storedReward]);

        cache.SavePayout("old", storedReward, now.AddDays(-4));
        cache.SavePayout("mid", storedReward, now.AddDays(-2));
        cache.SavePayout("latest", storedReward, now);
        cache.DeferPayout("expired", now.AddMinutes(-1));
        cache.DeferPayout("waiting", now.AddMinutes(1));
        cache.TrimLookupCaches(now, verificationLimit: 2);
        check(cache.ReadPayout("old", now) is null && cache.ReadPayout("mid", now) == storedReward
            && cache.ReadPayout("latest", now) == storedReward && cache.IsPayoutDeferred("waiting", now),
            "lookup retention keeps the newest confirmations and valid retry deadlines");
        check(cache.Read("session:paid")?.Entries.Single() == storedReward && cache.ReadScan("solo:credit")?.Pages == 4,
            "lookup retention preserves authoritative reward rows and in-progress scan checkpoints");
        check(cache.Complete("solo:credit", scan, null).Entries.Single() == storedReward,
            "the entries staged before cache retirement still complete the scan");
    }

    private static async Task CheckClosedRunReconciliationAsync(Action<bool, string> check)
    {
        const string address = "keryx:late-coinbase";
        var start = DateTimeOffset.UtcNow.AddMinutes(-60);
        var end = start.AddMinutes(50);
        var at = start.AddMinutes(1);
        var tx = new string('a', 64);
        var block = new string('b', 64);
        var indexed = false;
        object Response(Uri uri)
        {
            if (uri.AbsolutePath.Contains("/addresses/", StringComparison.Ordinal))
                return new { transactions = indexed ? new[] { new { tx_id = tx, block_hash = block, daa_score = 10, is_coinbase = true, is_spend = false } } : [] };
            if (uri.AbsolutePath.Contains("/blocks/", StringComparison.Ordinal))
                return new { timestamp_ms = at.ToUnixTimeMilliseconds() };
            return new
            {
                is_accepted = true, is_coinbase = true, block = new { timestamp_ms = at.ToUnixTimeMilliseconds() },
                outputs = new[] { new { address, amount_sompi = 31_000_001L } }
            };
        }

        var path = Path.Combine(Path.GetTempPath(), $"pmn-late-reward-{Guid.NewGuid():N}");
        var database = Path.Combine(path, "rewards.sqlite");
        var window = new RewardWindow(Guid.NewGuid(), RewardSource.Solo, address, start, end);
        try
        {
            using (var closing = new RewardService(new FixtureHandler(Response), database))
            {
                var closed = await closing.ReadAsync(window.Source, address, start, end, [], CancellationToken.None);
                check(closed.Credited == 0 && closed.Paid == 0, "an empty closing scan records an observed zero");
            }
            indexed = true;
            using var reopened = new RewardService(new FixtureHandler(Response), database);
            var revised = await reopened.ReadAsync(window.Source, address, start, end, [], CancellationToken.None,
                reconcile: true, fullReconcile: true);
            var stored = await reopened.ReadStoredAsync([window], CancellationToken.None);
            var persisted = stored[(window.SessionId, window.Start)];
            check(revised.Credited == 0.31000001m && revised.Paid == 0.31000001m
                && persisted.Entries.SequenceEqual(revised.Entries) && persisted.Credited == revised.Credited,
                "a closed session with existing coverage can reconcile a late-indexed coinbase after restart");
            check(persisted.CoveredThrough >= end.AddMilliseconds(-1) && persisted.SyncState == RewardSyncState.Ready,
                "the database restores the coverage boundary for the exported session");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    private sealed class ScanProgress : IProgress<RewardSyncProgress>
    {
        public void Report(RewardSyncProgress value) { }
    }

    private sealed class FixtureHandler(Func<Uri, object> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(response(request.RequestUri!)), Encoding.UTF8, "application/json")
            });
    }
}
