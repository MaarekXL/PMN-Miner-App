using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

internal sealed record SessionValuationRates(decimal? Electricity, decimal? KrxPrice);

internal sealed class SessionHistoryStore(string directory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string LegacyRatePath => Path.Combine(directory, "electricity-rate.json");
    private string ValuationPath => Path.Combine(directory, "valuation-rates.json");
    private string SessionPath(Guid id) => Path.Combine(directory, $"{id:N}.session.json");
    private string DeletedPath(Guid id) => Path.Combine(directory, $"{id:N}.deleted.json");

    internal async Task<MiningSession[]> LoadAsync(Action<string> warn)
    {
        var sessions = await LoadFilesAsync<MiningSession>("*.session.json", (record, path) => record.Gpus is not null
            && record.Payouts is not null && record.EscrowClaims is not null
            && record.Gpus.All(gpu => gpu is not null) && record.Payouts.All(entry => entry is not null)
            && record.ArchivedWalletPayouts?.Any(entry => entry is null) != true
            && record.Runs?.Any(run => run is null || run.EscrowClaims is null) != true
            && SamePath(path, SessionPath(record.Id)), warn);
        return sessions.Where(record => !File.Exists(DeletedPath(record.Id)))
            .Select(record => record.Ended is null ? Recover(record) : record).ToArray();
    }

    private static MiningSession Recover(MiningSession session) => session with
    {
        Ended = session.Updated,
        Interrupted = true,
        Runs = session.MiningRuns.Select(run => run.Ended is null
            ? run with { Ended = session.Updated, RecheckAt = session.Updated } : run).ToArray()
    };

    internal Task<WalletActivity[]> LoadDeletedWalletActivityAsync(Action<string> warn) =>
        LoadFilesAsync<WalletActivity>("*.deleted.json", (record, path) => record.Payouts is not null
            && record.EscrowClaims is not null && SamePath(path, DeletedPath(record.SessionId)), warn);

    private async Task<T[]> LoadFilesAsync<T>(string pattern, Func<T, string, bool> validate, Action<string> warn) where T : class
    {
        if (!Directory.Exists(directory)) return [];
        var records = new List<T>();
        foreach (var path in Directory.EnumerateFiles(directory, pattern))
        {
            try
            {
                var record = await ReadJsonAsync<T>(path);
                if (record is null || !validate(record, path)) throw new InvalidDataException("History record is incomplete.");
                records.Add(record);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                warn($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }
        return records.ToArray();
    }

    private static bool SamePath(string path, string expected) =>
        string.Equals(Path.GetFileName(path), Path.GetFileName(expected), StringComparison.OrdinalIgnoreCase);

    internal async Task<SessionValuationRates> LoadValuationRatesAsync()
    {
        var rates = File.Exists(ValuationPath)
            ? await ReadJsonAsync<SessionValuationRates>(ValuationPath) ?? new(null, null)
            : new(File.Exists(LegacyRatePath) ? await ReadJsonAsync<decimal?>(LegacyRatePath) : null, null);
        return new(ValidRate(rates.Electricity) ? rates.Electricity : null,
            ValidKrxPrice(rates.KrxPrice) ? rates.KrxPrice : null);
    }

    private static async Task<T?> ReadJsonAsync<T>(string path)
    {
        await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json);
    }

    internal static bool TryParseRate(string text, out decimal? rate) =>
        TryParseOptionalDecimal(text.Trim().Replace(',', '.'), out rate) && ValidRate(rate);

    internal static bool TryParseKrxPrice(string text, out decimal? price)
    {
        price = null;
        var normalized = text.Trim().Replace(',', '.');
        var separator = normalized.IndexOf('.');
        if (separator >= 0 && normalized.Length - separator - 1 > 7) return false;
        return TryParseOptionalDecimal(normalized, out price) && ValidKrxPrice(price);
    }

    private static bool TryParseOptionalDecimal(string text, out decimal? result)
    {
        result = null;
        if (text.Length == 0) return true;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return false;
        result = value;
        return true;
    }

    private static bool ValidRate(decimal? rate) => rate is null or (>= 0 and <= 1000);
    private static bool ValidKrxPrice(decimal? price) =>
        price is null || price.Value >= 0 && price.Value == decimal.Round(price.Value, 7);

    internal Task SaveValuationRatesAsync(SessionValuationRates rates) => WriteAsync(ValuationPath, rates);

    internal Task SaveAsync(MiningSession session) =>
        File.Exists(DeletedPath(session.Id)) ? Task.CompletedTask : WriteAsync(SessionPath(session.Id), session);

    internal async Task DeleteAsync(WalletActivity activity, Action<string> warn)
    {
        // Persist the wallet data and deletion together before removing the session record.
        await WriteAsync(DeletedPath(activity.SessionId), activity);
        try { File.Delete(SessionPath(activity.SessionId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warn(ex.Message); }
    }

    private async Task WriteAsync<T>(string path, T data)
    {
        Directory.CreateDirectory(directory);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = File.Create(temporary))
                await JsonSerializer.SerializeAsync(stream, data, Json);
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static async Task ExportCsvAsync(string path, IReadOnlyList<MiningSession> sessions, IEnumerable<WalletActivity> deletedWalletActivity)
    {
        await using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        string[] columns = ["type", "session_id", "source", "wallet", "started_at", "ended_at", "duration_seconds", "status",
            "average_mh_s", "gpu", "accepted", "rejected", "kwh", "eur_per_kwh", "cost_eur",
            "credited_krx", "paid_krx", "paid_at", "transaction_id", "eur_per_krx", "estimated_net_eur",
            "reward_kind", "reward_at", "pending_krx", "reward_status", "rewards_covered_through"];
        await Row(columns);
        var assignedPayments = new HashSet<(string Address, string Id)>();
        foreach (var session in sessions)
        {
            await Row("session", session.Id, session.Source, session.Address, session.Started, session.Ended,
                session.Duration.TotalSeconds, session.Interrupted ? "interrupted" : session.Ended is null ? "running" : "ended",
                session.AverageHashrateMh, null, null, null, session.Kwh, session.Rate, session.Cost, session.Credited, session.Paid,
                null, null, session.KrxPrice, session.EstimatedNet(), null, null, null,
                session.Rewards?.SyncState.ToString() ?? "legacy", session.Rewards?.CoveredThrough);
            foreach (var gpu in session.Gpus)
                await Row("gpu", session.Id, session.Source, session.Address, null, null, null, null, null,
                    gpu.Name, gpu.Accepted, gpu.Rejected, gpu.Kwh, session.Rate, gpu.Kwh is double kwh ? (decimal)kwh * session.Rate : null);
            foreach (var entry in session.SessionEntries)
            {
                var payout = entry.TransactionId is not null;
                if (entry.TransactionId is { } tx) assignedPayments.Add((session.Address.ToLowerInvariant(), tx.ToLowerInvariant()));
                await Row(payout ? "payout" : "credit", session.Id, session.Source, session.Address,
                    null, null, null, null, null, null, null, null, null, null, null,
                    payout || entry.Pending ? null : entry.Krx, payout ? entry.Krx : null, payout ? entry.At : null,
                    entry.TransactionId, null, null, entry.Kind, entry.At, entry.Pending ? entry.Krx : null,
                    session.Rewards is null ? "legacy" : entry.Pending ? "pending" : "verified");
            }
        }
        foreach (var payout in WalletPayouts(sessions.Select(session => session.WalletActivity).Concat(deletedWalletActivity)))
        {
            if (payout.Entry.TransactionId is { } tx && assignedPayments.Contains((payout.Address.ToLowerInvariant(), tx.ToLowerInvariant())))
                continue;
            await Row("payout", null, payout.Source, payout.Address, null, null, null, null, null, null, null, null,
                null, null, null, null, payout.Entry.Krx, payout.Entry.At, payout.Entry.TransactionId, null, null,
                payout.Entry.Kind, payout.Entry.At, null, "wallet");
        }

        Task Row(params object?[] values) => writer.WriteLineAsync(string.Join(",",
            Enumerable.Range(0, columns.Length).Select(index => Csv(index < values.Length ? values[index] : null))));
    }

    internal static (RewardSource Source, string Address, RewardEntry Entry)[] WalletPayouts(IEnumerable<WalletActivity> activity) =>
        activity.SelectMany(wallet => wallet.Payouts.Select(entry => (wallet.Source, wallet.Address, Entry: entry)))
            .DistinctBy(payout => (payout.Source, payout.Address.ToLowerInvariant(), payout.Entry.TransactionId?.ToLowerInvariant()))
            .OrderByDescending(payout => payout.Entry.At).ToArray();

    private static string Csv(object? value)
    {
        var formatted = value switch
        {
            DateTimeOffset at => at.ToString("O", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value?.ToString() ?? ""
        };
        if (value is string && formatted.TrimStart() is ['=' or '+' or '-' or '@', ..]) formatted = "'" + formatted;
        return "\"" + formatted.Replace("\"", "\"\"") + "\"";
    }
}
