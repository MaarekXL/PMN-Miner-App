using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

internal sealed class RewardService : IDisposable
{
    private const string Explorer = "https://keryx-labs.com/api/v1/";
    private const string Pool = "https://krx.suprnova.cc/api/pools/krx/";
    private const int ExplorerPageSize = 50;
    private const int PoolLedgerLimit = 2000;
    private static readonly TimeSpan SoloOverlap = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PoolOverlap = TimeSpan.FromHours(24);
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _rewardSync = new(1, 1);
    private readonly string? _cachePath;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    internal RewardService(HttpMessageHandler? handler = null, string? cachePath = null)
    {
        _cachePath = cachePath;
        _http = handler is null ? new() : new(handler);
        _http.Timeout = TimeSpan.FromSeconds(8);
    }

    internal static RewardSource SelectSource(MinerConnection connection)
    {
        if (!connection.IsPool) return RewardSource.Solo;
        if (!Uri.TryCreate(connection.Address, UriKind.Absolute, out var pool)) return RewardSource.Unavailable;
        return pool.Host.Equals("krx.suprnova.cc", StringComparison.OrdinalIgnoreCase)
            || pool.Host.EndsWith(".krx.suprnova.cc", StringComparison.OrdinalIgnoreCase)
            ? RewardSource.Suprnova : RewardSource.Unavailable;
    }

    internal static decimal InKrx(long sompi) => sompi / 100_000_000m;

    internal static Uri? TransactionLink(string? id) =>
        IsTransactionId(id) ? new Uri($"https://keryx-labs.com/tx/{id}") : null;

    internal async Task<InferenceWalletSnapshot> ReadInferenceWalletAsync(string address, CancellationToken ct)
    {
        var addressUrl = $"{Explorer}addresses/{Uri.EscapeDataString(address)}";
        var totals = ReadOrUnavailableAsync(() => GetAsync<ExplorerInferenceTotals>($"{addressUrl}/inferences-served", ct), ct);
        var standing = ReadOrUnavailableAsync(() => GetAsync<ExplorerServiceStrikes>($"{addressUrl}/service-strikes", ct), ct);
        await Task.WhenAll(totals, standing).ConfigureAwait(false);

        InferenceTotals? counts = null;
        if (totals.Result is { Served: >= 0 and long paid } response && (response.Answered ?? paid) is >= 0 and long answered)
            counts = new(answered, paid);

        InferenceServiceStanding? status = null;
        if (standing.Result is { IsMiner: bool isMiner, ConsecutiveMisses: >= 0 and long misses, LifetimeStrikes: >= 0 and long strikes } strikesResponse
            && strikesResponse.SuspendedUntil is null or >= 0)
        {
            var state = strikesResponse.SuspendedUntil.HasValue ? InferenceStanding.Suspended
                : misses > 0 ? InferenceStanding.Struck
                : isMiner ? InferenceStanding.Serving : InferenceStanding.NotRegistered;
            status = new(state, misses, strikes);
        }
        return new(counts, status);
    }

    internal Task<RewardSnapshot> ReadAsync(RewardSource source, string address,
        DateTimeOffset start, DateTimeOffset end, IReadOnlyCollection<string> claims, CancellationToken ct,
        IProgress<RewardSyncProgress>? progress = null, bool reconcile = false, bool fullReconcile = false) =>
        Task.Run(() => ReadCachedAsync(source, address, start, end, claims, ct, progress, reconcile, fullReconcile), ct);

    internal Task<Dictionary<(Guid, DateTimeOffset), RewardSnapshot>> ReadStoredAsync(
        RewardWindow[] windows, CancellationToken ct) => Task.Run(() =>
    {
        var result = new Dictionary<(Guid, DateTimeOffset), RewardSnapshot>();
        try
        {
            using var cache = new RewardCache(_cachePath);
            foreach (var window in windows)
            {
                ct.ThrowIfCancellationRequested();
                var scope = StreamScope(window.Source, window.Address, window.Start);
                var credits = cache.Read(scope + ":credit");
                var paid = cache.Read(scope + ":paid");
                if (credits is not null || paid is not null)
                {
                    var cutoff = window.End.AddMilliseconds(-1);
                    var state = paid?.IsPartial == true ? RewardSyncState.Partial
                        : credits?.Through >= cutoff && paid?.Through >= cutoff ? RewardSyncState.Ready : RewardSyncState.Stale;
                    result[(window.SessionId, window.Start)] = Snapshot(window.Source, credits, paid, window.Start, window.End, state);
                }
            }
            cache.TrimLookupCaches(DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException) { }
        return result;
    }, ct);

    private async Task<RewardSnapshot> ReadCachedAsync(RewardSource source, string address, DateTimeOffset start,
        DateTimeOffset end, IReadOnlyCollection<string> claims, CancellationToken ct, IProgress<RewardSyncProgress>? progress, bool reconcile, bool fullReconcile)
    {
        if (source == RewardSource.Unavailable) return new(null, null, [], SyncState: RewardSyncState.Stale);
        await _rewardSync.WaitAsync(ct).ConfigureAwait(false);
        RewardSnapshot? cached = null;
        try
        {
            using var cache = new RewardCache(_cachePath);
            try
            {
                return await RefreshAsync(cache).ConfigureAwait(false);
            }
            finally
            {
                cache.TrimLookupCaches(DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            return cached ?? new(null, null, [], SyncState: RewardSyncState.Stale);
        }
        finally { _rewardSync.Release(); }

        async Task<RewardSnapshot> RefreshAsync(RewardCache cache)
        {
            var scope = StreamScope(source, address, start);
            var creditKey = scope + ":credit";
            var paidKey = scope + ":paid";
            var credits = cache.Read(creditKey);
            var paid = cache.Read(paidKey);
            cached = Snapshot(source, credits, paid, start, end, RewardSyncState.Stale);
            progress?.Report(new(0, cached));

            if (source == RewardSource.Solo)
            {
                var chunk = await ReadOrUnavailableAsync(
                    () => SyncSoloAsync(cache, creditKey, credits, address, start, end, progress, ct, reconcile, fullReconcile), ct).ConfigureAwait(false);
                if (chunk is null) return cached;
                if (chunk.Result is null) return cached with { SyncState = RewardSyncState.Syncing, Pages = chunk.Pages };

                credits = chunk.Result;
                var escrow = await ReadOrUnavailableAsync(
                    () => ReadEscrowPayoutsAsync(claims, address, start, end, ct, cache), ct).ConfigureAwait(false);
                if (escrow is not null)
                {
                    paid = new(end, DateTimeOffset.UtcNow, escrow.ToArray());
                    cache.Save(paidKey, paid);
                }
                var state = escrow is null ? RewardSyncState.Stale : credits.Through < end.AddMilliseconds(-1)
                    ? RewardSyncState.Syncing : RewardSyncState.Ready;
                return Snapshot(source, credits, paid, start, end, state);
            }

            var creditFrom = fullReconcile ? start : PoolFrom(credits, start, end);
            var newCredits = await ReadOrUnavailableAsync(
                () => ReadPoolCreditsAsync(address, creditFrom, end, ct), ct).ConfigureAwait(false);
            if (newCredits is not null) credits = SavePool(cache, creditKey, credits, newCredits, creditFrom, end);

            var paidFrom = fullReconcile ? start : PoolFrom(paid, start, end);
            var newPayouts = await ReadOrUnavailableAsync(
                () => ReadPoolPayoutsAsync(address, paidFrom, end, ct, cache), ct).ConfigureAwait(false);
            if (newPayouts is not null)
                paid = SavePool(cache, paidKey, paid, newPayouts.Entries, paidFrom, end, newPayouts.Unresolved);

            var status = newPayouts?.Unresolved.Count > 0 ? RewardSyncState.Partial
                : newCredits is null || newPayouts is null ? RewardSyncState.Stale : RewardSyncState.Ready;
            return Snapshot(source, credits, paid, start, end, status);
        }
    }

    private async Task<SoloSyncResult> SyncSoloAsync(RewardCache cache, string key, CachedRewards? previous,
        string address, DateTimeOffset start, DateTimeOffset end, IProgress<RewardSyncProgress>? progress, CancellationToken ct, bool reconcile, bool fullReconcile)
    {
        if (!reconcile && previous is not null && previous.Through >= end.AddMilliseconds(-1)) return new(previous, 0);
        var frontier = previous is null || previous.Through > end ? end : previous.Through;
        var scanFrom = previous is null || fullReconcile ? start : Max(start, frontier - SoloOverlap);
        var checkpoint = cache.ReadScan(key);
        if (fullReconcile && checkpoint is { } current && current.From > start)
        {
            cache.ResetScan(key);
            checkpoint = null;
        }
        var scan = checkpoint ?? new(scanFrom, end, null, 0);
        progress?.Report(new(scan.Pages));
        var oldestNeeded = scan.From.AddMinutes(-5);
        var encoded = Uri.EscapeDataString(address);
        var blockTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var pageBudget = progress is null ? int.MaxValue : 4;

        for (var batch = 0; batch < pageBudget; batch++)
        {
            var url = $"{Explorer}addresses/{encoded}?limit={ExplorerPageSize}";
            if (scan.BeforeDaa is long cursor) url += $"&before_daa={cursor}";
            var history = await GetAsync<AddressHistory>(url, ct).ConfigureAwait(false);
            var rows = history.Transactions ?? throw new InvalidDataException("Explorer returned no transaction list.");
            var lastBlockAt = rows.Count == 0 ? (DateTimeOffset?)null
                : await GetBlockTimeAsync(rows[^1].BlockHash, blockTimes, ct).ConfigureAwait(false);
            var complete = rows.Count < ExplorerPageSize || lastBlockAt < oldestNeeded;
            var entries = new List<RewardEntry>();
            var candidates = (lastBlockAt > scan.Through.AddMinutes(5) ? [] : rows)
                .Where(row => row.IsCoinbase && !row.IsSpend && IsTransactionId(row.Id))
                .DistinctBy(row => row.Id!, StringComparer.OrdinalIgnoreCase);

            foreach (var group in candidates.Chunk(4))
            {
                var checkedAt = DateTimeOffset.UtcNow;
                var requests = group.Select(row =>
                {
                    var key = PayoutKey(RewardKind.Block, address, row.Id!);
                    return (Id: row.Id!, Key: key, Cached: cache.ReadPayout(key, checkedAt));
                }).ToArray();
                var credits = await Task.WhenAll(requests.Select(request => request.Cached is { } known
                    ? Task.FromResult<RewardEntry?>(known)
                    : ReadExplorerCreditAsync(request.Id, RewardKind.Block, address, ct)))
                    .ConfigureAwait(false);
                for (var index = 0; index < credits.Length; index++)
                {
                    if (credits[index] is not { } entry) continue;
                    if (requests[index].Cached is null) cache.SavePayout(requests[index].Key, entry, checkedAt);
                    if (entry.At >= scan.From && entry.At <= scan.Through) entries.Add(entry);
                }
            }

            var before = scan.BeforeDaa;
            if (!complete)
            {
                if (rows[^1].DaaScore is not (>= 0 and < long.MaxValue) || rows[^1].DaaScore is not long boundary)
                    throw new InvalidDataException("Explorer cursor is missing or invalid.");
                // Repeat the boundary DAA so rows sharing the last score are included. IDs are deduplicated in SQLite.
                before = boundary + 1;
                if (scan.BeforeDaa is long prior && before >= prior)
                    throw new InvalidDataException("Explorer cursor did not advance.");
            }
            scan = scan with { BeforeDaa = before, Pages = scan.Pages + 1 };
            cache.Checkpoint(key, scan, entries);
            progress?.Report(new(scan.Pages));
            if (complete) return new(cache.Complete(key, scan, previous), scan.Pages);
        }

        return new(null, scan.Pages);
    }

    private static CachedRewards SavePool(RewardCache cache, string key, CachedRewards? previous,
        IEnumerable<RewardEntry> refreshed, DateTimeOffset from, DateTimeOffset through, HashSet<string>? unresolved = null)
    {
        var entries = refreshed.Concat(previous?.Entries.Where(entry => unresolved is not null || entry.At < from || entry.At > through) ?? [])
            .DistinctBy(entry => entry.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var partial = unresolved is { Count: > 0 };
        var previousThrough = previous?.Through ?? DateTimeOffset.MinValue;
        var coverage = partial ? previousThrough : Max(through, previousThrough);
        var result = new CachedRewards(coverage, DateTimeOffset.UtcNow, entries, partial);
        cache.Save(key, result);
        return result;
    }

    private static DateTimeOffset PoolFrom(CachedRewards? cached, DateTimeOffset start, DateTimeOffset end)
    {
        if (cached is null || cached.Through == DateTimeOffset.MinValue) return start;
        var from = (cached.Through < end ? cached.Through : end) - PoolOverlap;
        foreach (var pending in cached.Entries.Where(entry => entry.Pending && entry.At < from))
            from = pending.At;
        return Max(start, from);
    }

    private static DateTimeOffset Max(DateTimeOffset first, DateTimeOffset second) => first >= second ? first : second;

    private static string StreamScope(RewardSource source, string address, DateTimeOffset start) =>
        $"{source}:{address.ToLowerInvariant()}:{start.UtcTicks}";

    private static string PayoutKey(RewardKind kind, string address, string id) =>
        $"{kind}:{address.ToLowerInvariant()}:{id.ToLowerInvariant()}";

    private static RewardSnapshot Snapshot(RewardSource source, CachedRewards? credited, CachedRewards? paid,
        DateTimeOffset start, DateTimeOffset end, RewardSyncState state)
    {
        var credits = credited?.Entries.Where(entry => entry.At >= start && entry.At <= end).ToArray();
        var payments = paid?.Entries.Where(entry => entry.At >= start && entry.At <= end).ToArray();
        decimal? creditTotal = credits?.Where(entry => !entry.Pending).Sum(entry => entry.Krx);
        decimal? paidTotal = paid is { IsPartial: true } && paid.Through < start && payments is { Length: 0 }
            ? null : payments?.Sum(entry => entry.Krx);
        if (source == RewardSource.Solo) paidTotal += creditTotal;
        var checkedAt = credited is not null && paid is not null
            ? (credited.CheckedAt < paid.CheckedAt ? credited.CheckedAt : paid.CheckedAt)
            : credited?.CheckedAt ?? paid?.CheckedAt;
        var covered = credited is not null && paid is not null
            ? (credited.Through < paid.Through ? credited.Through : paid.Through)
            : (DateTimeOffset?)null;
        return new(creditTotal, paidTotal, (credits ?? []).Concat(payments ?? [])
            .OrderByDescending(entry => entry.At).ToArray(), checkedAt, state,
            CoveredThrough: covered > DateTimeOffset.MinValue ? covered : null);
    }

    private sealed record SoloSyncResult(CachedRewards? Result, int Pages);

    private async Task<DateTimeOffset> GetBlockTimeAsync(string? hash, Dictionary<string, long> blockTimes, CancellationToken ct)
    {
        if (!IsTransactionId(hash)) throw new InvalidDataException("Explorer returned an invalid block hash.");
        if (!blockTimes.TryGetValue(hash!, out var milliseconds))
        {
            var block = await GetAsync<ExplorerBlock>($"{Explorer}blocks/{hash}", ct).ConfigureAwait(false);
            milliseconds = block.TimestampMs ?? throw new InvalidDataException("Explorer block timestamp missing.");
            blockTimes.Add(hash!, milliseconds);
        }
        return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    private async Task<List<RewardEntry>> ReadPoolCreditsAsync(string address, DateTimeOffset start,
        DateTimeOffset end, CancellationToken ct)
    {
        var ledger = await ReadPoolLedgerAsync(address, "Credit", start, ct).ConfigureAwait(false);
        return ledger.Where(row => row.Created >= start && row.Created <= end && row.Amount > 0
                && row.Status is "pending" or "confirmed")
            .DistinctBy(row => row.Id)
            .Select(row => new RewardEntry($"sr-{row.Id}", RewardKind.PoolCredit, row.Created!.Value,
                row.Amount!.Value, Pending: row.Status == "pending"))
            .ToList();
    }

    private async Task<PoolPayoutRead> ReadPoolPayoutsAsync(string address, DateTimeOffset start,
        DateTimeOffset end, CancellationToken ct, RewardCache cache)
    {
        // The debit time can precede on-chain settlement, so use the payment's block timestamp.
        var ledger = await ReadPoolLedgerAsync(address, "Debit", start, ct, allAvailable: true).ConfigureAwait(false);
        var transactions = ledger.Where(row => row.Status == "paid" && IsTransactionId(row.TransactionId))
            .OrderByDescending(row => row.Created).Select(row => row.TransactionId!)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        const int lookupBudget = 32;
        var lookups = 0;
        var entries = new List<RewardEntry>();
        var unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in transactions)
        {
            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            var key = PayoutKey(RewardKind.PoolPayout, address, id);
            var entry = cache.ReadPayout(key, now);
            if (entry is null && lookups < lookupBudget && !cache.IsPayoutDeferred(key, now))
            {
                lookups++;
                entry = await ReadOrUnavailableAsync(() => ReadExplorerCreditAsync(id, RewardKind.PoolPayout, address, ct), ct).ConfigureAwait(false);
                if (entry is not null) cache.SavePayout(key, entry, now);
                else cache.DeferPayout(key, DateTimeOffset.UtcNow.AddMinutes(5));
            }
            if (entry is null) unresolved.Add(id);
            else if (entry.At >= start && entry.At <= end) entries.Add(entry);
        }
        return new(entries, unresolved);
    }

    private sealed record PoolPayoutRead(List<RewardEntry> Entries, HashSet<string> Unresolved);

    private async Task<List<PoolPayment>> ReadPoolLedgerAsync(string address, string type, DateTimeOffset start,
        CancellationToken ct, bool allAvailable = false)
    {
        var sinceDays = Math.Max(1, (int)Math.Ceiling((DateTimeOffset.UtcNow - start + TimeSpan.FromMinutes(5)).TotalDays));
        var encoded = Uri.EscapeDataString(address);
        var url = $"{Pool}miners/{encoded}/payments?type={type}&limit={PoolLedgerLimit}";
        if (!allAvailable) url += $"&sinceDays={sinceDays}";
        var ledger = await GetAsync<List<PoolPayment>>(url, ct).ConfigureAwait(false);
        if (ledger.Any(row => row.Id is null || row.Created is null || row.Amount is null || row.Type != type)
            || (ledger.Count >= PoolLedgerLimit && ledger.All(row => row.Created >= start)))
            throw new InvalidDataException("Suprnova returned incomplete session data.");
        return ledger;
    }

    private async Task<List<RewardEntry>> ReadEscrowPayoutsAsync(IEnumerable<string> ids, string address,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct, RewardCache cache)
    {
        var entries = new List<RewardEntry>();
        foreach (var id in ids.Where(IsTransactionId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var key = PayoutKey(RewardKind.Escrow, address, id);
                var entry = cache.ReadPayout(key, now);
                if (entry is null)
                {
                    entry = await ReadExplorerCreditAsync(id, RewardKind.Escrow, address, ct).ConfigureAwait(false);
                    if (entry is not null) cache.SavePayout(key, entry, now);
                }
                if (entry is not null && entry.At >= start && entry.At <= end) entries.Add(entry);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                throw new InvalidDataException("A submitted escrow claim is waiting for explorer indexing.", ex);
            }
        }
        return entries;
    }

    private async Task<RewardEntry?> ReadExplorerCreditAsync(string id, RewardKind kind, string address, CancellationToken ct)
    {
        var tx = await GetAsync<ExplorerTransaction>($"{Explorer}transactions/{id}", ct).ConfigureAwait(false);
        if (tx.IsAccepted is null || tx.IsCoinbase is null)
            throw new InvalidDataException("Explorer transaction verification fields are missing.");
        if (kind == RewardKind.Escrow && tx.IsAccepted != true)
            throw new InvalidDataException("A submitted escrow claim is waiting for on-chain acceptance.");
        if (tx.IsAccepted != true || tx.IsCoinbase != (kind == RewardKind.Block)) return null;
        var milliseconds = tx.Block?.TimestampMs ?? throw new InvalidDataException("Explorer transaction timestamp missing.");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        var outputs = tx.Outputs ?? throw new InvalidDataException("Explorer transaction outputs missing.");
        var sompi = outputs.Where(output => string.Equals(output.Address, address, StringComparison.OrdinalIgnoreCase))
            .Sum(output => output.Amount ?? throw new InvalidDataException("Explorer output amount missing."));
        return sompi > 0 ? new(id, kind, at, InKrx(sompi), id) : null;
    }

    private async Task<T> GetAsync<T>(string url, CancellationToken ct) where T : class =>
        await _http.GetFromJsonAsync<T>(url, Json, ct).ConfigureAwait(false)
        ?? throw new InvalidDataException("The reward source returned an empty payload.");

    private static async Task<T?> ReadOrUnavailableAsync<T>(Func<Task<T>> read, CancellationToken ct) where T : class?
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or InvalidDataException
            or ArgumentOutOfRangeException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool IsTransactionId(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public void Dispose()
    {
        _http.Dispose();
        _rewardSync.Dispose();
    }

    private sealed record ExplorerInferenceTotals(long? Answered, long? Served);
    private sealed record ExplorerServiceStrikes(
        [property: JsonPropertyName("is_miner")] bool? IsMiner,
        [property: JsonPropertyName("consecutive_misses")] long? ConsecutiveMisses,
        [property: JsonPropertyName("lifetime_strikes")] long? LifetimeStrikes,
        [property: JsonPropertyName("suspended_until_daa_score")] long? SuspendedUntil);
    private sealed record AddressHistory(List<AddressRow>? Transactions);
    private sealed record AddressRow(
        [property: JsonPropertyName("tx_id")] string? Id,
        [property: JsonPropertyName("block_hash")] string? BlockHash,
        [property: JsonPropertyName("is_coinbase")] bool IsCoinbase,
        [property: JsonPropertyName("is_spend")] bool IsSpend,
        [property: JsonPropertyName("daa_score")] long? DaaScore);
    private sealed record ExplorerTransaction(
        [property: JsonPropertyName("is_accepted")] bool? IsAccepted,
        [property: JsonPropertyName("is_coinbase")] bool? IsCoinbase,
        ExplorerBlock? Block,
        List<TransactionOutput>? Outputs);
    private sealed record ExplorerBlock([property: JsonPropertyName("timestamp_ms")] long? TimestampMs);
    private sealed record TransactionOutput(string? Address, [property: JsonPropertyName("amount_sompi")] long? Amount);
    private sealed record PoolPayment(long? Id, string? Type, DateTimeOffset? Created, decimal? Amount, string? Status,
        [property: JsonPropertyName("transactionConfirmationData")] string? TransactionId);
}
