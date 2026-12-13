using System.IO;
using System.Text.Json;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

public sealed class SettingsService
{
    private readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    internal static string Folder => ApplicationPaths.UserDataDirectory;
    private static string PathName => Path.Combine(Folder, "settings.json");
    private static string LegacyPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KeryxControl", "settings.json");
    public string? LastLoadWarning { get; private set; }

    public async Task<UserSettings> LoadAsync(CancellationToken ct = default)
    {
        LastLoadWarning = null;
        var settingsPath = File.Exists(PathName) ? PathName : LegacyPath;
        try
        {
            if (!File.Exists(settingsPath)) return new();
            await using var stream = File.OpenRead(settingsPath);
            return await JsonSerializer.DeserializeAsync<UserSettings>(stream, _json, ct) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LastLoadWarning = ex.Message;
            try
            {
                var backup = Path.Combine(Folder, $"settings.invalid-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                Directory.CreateDirectory(Folder);
                if (File.Exists(settingsPath)) File.Copy(settingsPath, backup, false);
            }
            catch { }
            return new();
        }
    }

    public async Task SaveAsync(UserSettings settings, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Folder);
        var temporary = Path.Combine(Folder, "settings.tmp");
        await using (var stream = File.Create(temporary)) await JsonSerializer.SerializeAsync(stream, settings, _json, ct);
        File.Move(temporary, PathName, true);
    }
}
