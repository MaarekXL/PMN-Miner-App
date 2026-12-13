using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

internal sealed record CachedRewards(DateTimeOffset Through, DateTimeOffset CheckedAt, RewardEntry[] Entries, bool IsPartial = false);
internal sealed record SoloRewardScan(DateTimeOffset From, DateTimeOffset Through, long? BeforeDaa, int Pages);

internal sealed class RewardCache : IDisposable
{
    internal const int VerificationCacheLimit = 8192;
    private const int DeferredCacheLimit = 4096;
    private readonly SqliteConnection _db;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal RewardCache(string? path)
    {
        if (path is not null) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path ?? ":memory:",
            DefaultTimeout = 2,
            Pooling = false
        }.ToString());
        try
        {
            _db.Open();
            using var command = _db.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                CREATE TABLE IF NOT EXISTS reward_stream (
                    scope TEXT PRIMARY KEY, coverage_ms INTEGER NOT NULL,
                    checked_ms INTEGER NOT NULL, entries TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS partial_reward_stream (
                    scope TEXT PRIMARY KEY, checked_ms INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS solo_scan (
                    scope TEXT PRIMARY KEY, from_ms INTEGER NOT NULL, through_ms INTEGER NOT NULL,
                    before_daa INTEGER, pages INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS solo_scan_entry (
                    scope TEXT NOT NULL, id TEXT NOT NULL, entry TEXT NOT NULL, PRIMARY KEY(scope, id)
                );
                CREATE TABLE IF NOT EXISTS confirmed_payout (
                    scope TEXT PRIMARY KEY, checked_ms INTEGER NOT NULL, entry TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS confirmed_payout_checked ON confirmed_payout(checked_ms DESC, scope DESC);
                CREATE TABLE IF NOT EXISTS deferred_payout (scope TEXT PRIMARY KEY, retry_ms INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS deferred_payout_retry ON deferred_payout(retry_ms DESC, scope DESC);
                """;
            command.ExecuteNonQuery();
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    internal CachedRewards? Read(string scope)
    {
        using var command = Command("""
            SELECT stream.coverage_ms, stream.checked_ms, stream.entries, partial.scope IS NOT NULL
            FROM reward_stream stream
            LEFT JOIN partial_reward_stream partial ON partial.scope = stream.scope AND partial.checked_ms = stream.checked_ms
            WHERE stream.scope = $scope
            """, scope);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(At(reader.GetInt64(0)), At(reader.GetInt64(1)),
            JsonSerializer.Deserialize<RewardEntry[]>(reader.GetString(2), Json) ?? [], reader.GetBoolean(3)) : null;
    }

    internal void Save(string scope, CachedRewards stream, SqliteTransaction? transaction = null)
    {
        using var owned = transaction is null ? _db.BeginTransaction() : null;
        transaction ??= owned;
        using var command = Command("""
            INSERT INTO reward_stream VALUES ($scope, $through, $checked, $entries)
            ON CONFLICT(scope) DO UPDATE SET coverage_ms = excluded.coverage_ms,
                checked_ms = excluded.checked_ms, entries = excluded.entries
            WHERE excluded.coverage_ms >= reward_stream.coverage_ms
            """, scope, transaction);
        command.Parameters.AddWithValue("$through", stream.Through.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$checked", stream.CheckedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$entries", JsonSerializer.Serialize(stream.Entries, Json));
        if (command.ExecuteNonQuery() > 0)
        {
            using var flag = Command(stream.IsPartial
                ? "INSERT OR REPLACE INTO partial_reward_stream VALUES ($scope, $checked)"
                : "DELETE FROM partial_reward_stream WHERE scope = $scope", scope, transaction);
            if (stream.IsPartial) flag.Parameters.AddWithValue("$checked", stream.CheckedAt.ToUnixTimeMilliseconds());
            flag.ExecuteNonQuery();
        }
        owned?.Commit();
    }

    internal SoloRewardScan? ReadScan(string scope)
    {
        using var command = Command("SELECT from_ms, through_ms, before_daa, pages FROM solo_scan WHERE scope = $scope", scope);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(At(reader.GetInt64(0)), At(reader.GetInt64(1)),
            reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt32(3)) : null;
    }

    internal void Checkpoint(string scope, SoloRewardScan scan, IEnumerable<RewardEntry> entries)
    {
        using var transaction = _db.BeginTransaction();
        using var checkpoint = Command("INSERT OR REPLACE INTO solo_scan VALUES ($scope, $from, $through, $before, $pages)", scope, transaction);
        checkpoint.Parameters.AddWithValue("$from", scan.From.ToUnixTimeMilliseconds());
        checkpoint.Parameters.AddWithValue("$through", scan.Through.ToUnixTimeMilliseconds());
        checkpoint.Parameters.AddWithValue("$before", (object?)scan.BeforeDaa ?? DBNull.Value);
        checkpoint.Parameters.AddWithValue("$pages", scan.Pages);
        checkpoint.ExecuteNonQuery();

        using var insert = Command("INSERT OR REPLACE INTO solo_scan_entry VALUES ($scope, $id, $entry)", scope, transaction);
        var id = insert.Parameters.Add("$id", SqliteType.Text);
        var entry = insert.Parameters.Add("$entry", SqliteType.Text);
        foreach (var reward in entries)
        {
            id.Value = reward.Id;
            entry.Value = JsonSerializer.Serialize(reward, Json);
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    internal CachedRewards Complete(string scope, SoloRewardScan scan, CachedRewards? previous)
    {
        using var transaction = _db.BeginTransaction();
        var rows = new List<RewardEntry>();
        using (var command = Command("SELECT entry FROM solo_scan_entry WHERE scope = $scope", scope, transaction))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read()) rows.Add(JsonSerializer.Deserialize<RewardEntry>(reader.GetString(0), Json)!);
        }
        if (previous is not null) rows.AddRange(previous.Entries.Where(entry => entry.At < scan.From || entry.At > scan.Through));
        var entries = rows.DistinctBy(row => row.Id, StringComparer.OrdinalIgnoreCase).OrderByDescending(row => row.At).ToArray();
        var coverage = previous is { } known && known.Through > scan.Through ? known.Through : scan.Through;
        var result = new CachedRewards(coverage, DateTimeOffset.UtcNow, entries);
        Save(scope, result, transaction);
        ResetScan(scope, transaction);
        transaction.Commit();
        return result;
    }

    internal void ResetScan(string scope, SqliteTransaction? transaction = null)
    {
        if (transaction is null)
        {
            using var batch = _db.BeginTransaction();
            ResetScan(scope, batch);
            batch.Commit();
            return;
        }
        using var clear = Command("DELETE FROM solo_scan WHERE scope = $scope; DELETE FROM solo_scan_entry WHERE scope = $scope;", scope, transaction);
        clear.ExecuteNonQuery();
    }

    internal RewardEntry? ReadPayout(string scope, DateTimeOffset now)
    {
        using var command = Command("SELECT checked_ms, entry FROM confirmed_payout WHERE scope = $scope", scope);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var checkedAt = At(reader.GetInt64(0));
        var entry = JsonSerializer.Deserialize<RewardEntry>(reader.GetString(1), Json)!;
        return now - checkedAt < TimeSpan.FromMinutes(5) || checkedAt - entry.At >= TimeSpan.FromHours(12) ? entry : null;
    }

    internal void SavePayout(string scope, RewardEntry entry, DateTimeOffset now)
    {
        using var command = Command("INSERT OR REPLACE INTO confirmed_payout VALUES ($scope, $checked, $entry)", scope);
        command.Parameters.AddWithValue("$checked", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$entry", JsonSerializer.Serialize(entry, Json));
        command.ExecuteNonQuery();
    }

    internal bool IsPayoutDeferred(string scope, DateTimeOffset now)
    {
        using var command = Command("SELECT retry_ms FROM deferred_payout WHERE scope = $scope", scope);
        return command.ExecuteScalar() is long retry && retry > now.ToUnixTimeMilliseconds();
    }

    internal void DeferPayout(string scope, DateTimeOffset retry)
    {
        using var command = Command("INSERT OR REPLACE INTO deferred_payout VALUES ($scope, $retry)", scope);
        command.Parameters.AddWithValue("$retry", retry.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    internal void TrimLookupCaches(DateTimeOffset now, int verificationLimit = VerificationCacheLimit)
    {
        using var command = _db.CreateCommand();
        command.CommandText = """
            DELETE FROM confirmed_payout WHERE scope IN (
                SELECT scope FROM confirmed_payout ORDER BY checked_ms DESC, scope DESC LIMIT -1 OFFSET $confirmed);
            DELETE FROM deferred_payout WHERE retry_ms <= $now;
            DELETE FROM deferred_payout WHERE scope IN (
                SELECT scope FROM deferred_payout ORDER BY retry_ms DESC, scope DESC LIMIT -1 OFFSET $deferred);
            """;
        command.Parameters.AddWithValue("$confirmed", verificationLimit);
        command.Parameters.AddWithValue("$deferred", DeferredCacheLimit);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, string scope, SqliteTransaction? transaction = null)
    {
        var command = _db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$scope", scope);
        return command;
    }

    private static DateTimeOffset At(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);
    public void Dispose() => _db.Dispose();
}
