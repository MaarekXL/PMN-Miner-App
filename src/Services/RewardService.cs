using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

internal sealed class RewardService : IDisposable
{
    private const string Explorer = "https://keryx-labs.com/api/v1/";
    private const string Pool = "https://krx.suprnova.cc/api/pools/krx/";
    private const int ExplorerPageSize = 50;
    private const int PoolLedgerLimit = 2000;
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    internal RewardService(HttpMessageHandler? handler = null)
    {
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

    internal async Task<RewardSnapshot> ReadAsync(RewardSource source, string address,
        DateTimeOffset start, DateTimeOffset end, IReadOnlyCollection<string> claims, CancellationToken ct)
    {
        if (source == RewardSource.Unavailable) return new(null, null, []);
        if (source == RewardSource.Solo)
        {
            var credits = ReadOrUnavailableAsync(() => ReadSoloBlocksAsync(address, start, end, ct), ct);
            var escrow = ReadOrUnavailableAsync(() => ReadPayoutsAsync(claims, RewardKind.Escrow, address, start, end, ct), ct);
            await Task.WhenAll(credits, escrow).ConfigureAwait(false);
            return new(Sum(credits.Result),
                credits.Result is not null && escrow.Result is not null ? Sum(credits.Result) + Sum(escrow.Result) : null,
                Merge(credits.Result, escrow.Result));
        }

        var poolCredits = ReadOrUnavailableAsync(() => ReadPoolCreditsAsync(address, start, end, ct), ct);
        var poolPayouts = ReadOrUnavailableAsync(() => ReadPoolPayoutsAsync(address, start, end, ct), ct);
        await Task.WhenAll(poolCredits, poolPayouts).ConfigureAwait(false);
        return new(Sum(poolCredits.Result), Sum(poolPayouts.Result), Merge(poolCredits.Result, poolPayouts.Result));
    }

    internal async Task<IReadOnlyList<RewardEntry>?> ReadWalletPayoutsAsync(RewardSource source, string address,
        DateTimeOffset start, DateTimeOffset end, IReadOnlyCollection<string> claims, CancellationToken ct)
    {
        if (source == RewardSource.Suprnova)
            return await ReadOrUnavailableAsync(() => ReadPoolPayoutsAsync(address, start, end, ct), ct).ConfigureAwait(false);
        if (source != RewardSource.Solo) return null;

        var blocks = ReadOrUnavailableAsync(() => ReadSoloBlocksAsync(address, start, end, ct), ct);
        var escrow = ReadOrUnavailableAsync(() => ReadPayoutsAsync(claims, RewardKind.Escrow, address, start, end, ct), ct);
        await Task.WhenAll(blocks, escrow).ConfigureAwait(false);
        return blocks.Result is not null && escrow.Result is not null ? Merge(blocks.Result, escrow.Result) : null;
    }

    private async Task<List<RewardEntry>> ReadSoloBlocksAsync(string address, DateTimeOffset start,
        DateTimeOffset end, CancellationToken ct)
    {
        var entries = new List<RewardEntry>();
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var encoded = Uri.EscapeDataString(address);
        // The address history is ordered by DAA, so keep a small overlap for block timestamps near the boundary.
        var oldestNeeded = start.AddMinutes(-5);
        var blockTimes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (var offset = 0; offset < 1000; offset += ExplorerPageSize)
        {
            var history = await GetAsync<AddressHistory>(
                $"{Explorer}addresses/{encoded}?limit={ExplorerPageSize}&offset={offset}", ct).ConfigureAwait(false);
            var rows = history.Transactions ?? throw new InvalidDataException("Explorer returned no transaction list.");
            foreach (var row in rows.Where(row => row.IsCoinbase && !row.IsSpend && IsTransactionId(row.Id) && inspected.Add(row.Id!)))
            {
                var blockTime = await GetBlockTimeAsync(row.BlockHash, blockTimes, ct).ConfigureAwait(false);
                if (blockTime < start || blockTime > end) continue;
                var entry = await ReadExplorerCreditAsync(row.Id!, RewardKind.Block, address, start, end, ct).ConfigureAwait(false);
                if (entry is not null) entries.Add(entry);
            }
            if (rows.Count < ExplorerPageSize
                || await GetBlockTimeAsync(rows[^1].BlockHash, blockTimes, ct).ConfigureAwait(false) < oldestNeeded)
                return entries;
        }
        throw new InvalidDataException("The explorer history exceeded the session scan limit.");
    }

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

    private async Task<List<RewardEntry>> ReadPoolPayoutsAsync(string address, DateTimeOffset start,
        DateTimeOffset end, CancellationToken ct)
    {
        // The pool records a gross debit. Its transaction can reach the chain after the debit timestamp.
        var ledger = await ReadPoolLedgerAsync(address, "Debit", start.AddHours(-2), ct).ConfigureAwait(false);
        var transactions = ledger.Where(row => row.Created >= start.AddHours(-2) && row.Created <= end
                && row.Status == "paid" && IsTransactionId(row.TransactionId))
            .Select(row => row.TransactionId!);
        return await ReadPayoutsAsync(transactions, RewardKind.PoolPayout, address, start, end, ct).ConfigureAwait(false);
    }

    private async Task<List<PoolPayment>> ReadPoolLedgerAsync(string address, string type, DateTimeOffset start,
        CancellationToken ct)
    {
        var sinceDays = Math.Max(1, (int)Math.Ceiling((DateTimeOffset.UtcNow - start).TotalDays) + 1);
        var encoded = Uri.EscapeDataString(address);
        var ledger = await GetAsync<List<PoolPayment>>(
            $"{Pool}miners/{encoded}/payments?type={type}&limit={PoolLedgerLimit}&sinceDays={sinceDays}", ct)
            .ConfigureAwait(false);
        if (ledger.Any(row => row.Id is null || row.Created is null || row.Amount is null || row.Type != type)
            || (ledger.Count >= PoolLedgerLimit && ledger.All(row => row.Created >= start)))
            throw new InvalidDataException("Suprnova returned incomplete session data.");
        return ledger;
    }

    private async Task<List<RewardEntry>> ReadPayoutsAsync(IEnumerable<string> ids, RewardKind kind, string address,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var entries = new List<RewardEntry>();
        foreach (var id in ids.Where(IsTransactionId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var entry = await ReadExplorerCreditAsync(id, kind, address, start, end, ct).ConfigureAwait(false);
                if (entry is not null) entries.Add(entry);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound && kind == RewardKind.Escrow)
            {
                // A just-submitted escrow claim may still be waiting for indexing.
            }
        }
        return entries;
    }

    private async Task<RewardEntry?> ReadExplorerCreditAsync(string id, RewardKind kind, string address,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var tx = await GetAsync<ExplorerTransaction>($"{Explorer}transactions/{id}", ct).ConfigureAwait(false);
        if (tx.IsAccepted != true || tx.IsCoinbase != (kind == RewardKind.Block)) return null;
        var milliseconds = tx.Block?.TimestampMs ?? throw new InvalidDataException("Explorer transaction timestamp missing.");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        if (at < start || at > end) return null;
        var outputs = tx.Outputs ?? throw new InvalidDataException("Explorer transaction outputs missing.");
        var sompi = outputs.Where(output => string.Equals(output.Address, address, StringComparison.OrdinalIgnoreCase))
            .Sum(output => output.Amount ?? throw new InvalidDataException("Explorer output amount missing."));
        return sompi > 0 ? new(id, kind, at, InKrx(sompi), id) : null;
    }

    private async Task<T> GetAsync<T>(string url, CancellationToken ct) where T : class =>
        await _http.GetFromJsonAsync<T>(url, Json, ct).ConfigureAwait(false)
        ?? throw new InvalidDataException("The reward source returned an empty payload.");

    private static async Task<T?> ReadOrUnavailableAsync<T>(Func<Task<T>> read, CancellationToken ct) where T : class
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

    private static decimal? Sum(List<RewardEntry>? entries) => entries?.Sum(entry => entry.Krx);
    private static RewardEntry[] Merge(List<RewardEntry>? first, List<RewardEntry>? second) =>
        (first ?? []).Concat(second ?? []).OrderByDescending(entry => entry.At).ToArray();
    private static bool IsTransactionId(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public void Dispose() => _http.Dispose();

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
        [property: JsonPropertyName("is_spend")] bool IsSpend);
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
