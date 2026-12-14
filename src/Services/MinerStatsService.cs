using System.IO;
using System.Net.Http;
using System.Text.Json;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

public sealed class MinerStatsService : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(1.5) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public async Task<MinerApiStats?> TryGetAsync(string address, int port, CancellationToken ct = default)
    {
        try
        {
            await using var stream = await _http.GetStreamAsync($"http://{address}:{port}/stats", ct);
            return await ParseStatsAsync(stream, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    internal static async Task<MinerApiStats?> ParseStatsAsync(Stream stream, CancellationToken ct = default)
    {
        var stats = await JsonSerializer.DeserializeAsync<MinerApiStats>(stream, Json, ct);
        if (stats is null) return null;
        stats.Devices ??= [];
        stats.Devices.RemoveAll(device => device is null);
        return stats;
    }

    public void Dispose() => _http.Dispose();
}
