namespace PmnMinerApp.Models;

public sealed class AppConfig
{
    public MinerConfig Miner { get; set; } = new();
    public MinerConfig SuprnovaMiner { get; set; } = CreateSuprnovaConfig();
    public NodeConfig Node { get; set; } = new();
    public List<TierConfig> Tiers { get; set; } = [];

    internal static MinerConfig CreateSuprnovaConfig() => new()
    {
        Executable = $"miner-suprnova/{MiningExecutables.Suprnova}",
        StatsPort = 4067
    };
}

internal static class MiningExecutables
{
    internal static string Reference => WithPlatformExtension("keryx-miner");
    internal static string Suprnova => OperatingSystem.IsLinux() ? "run.sh" : WithPlatformExtension("keryx-miner-supr");
    internal static string Node => WithPlatformExtension("keryxd");
    internal static string Ipfs => WithPlatformExtension("ipfs");

    private static string WithPlatformExtension(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;
}

public enum MinerBackend
{
    Reference,
    Suprnova
}

public sealed class NodeConfig
{
    public string Executable { get; set; } = $"keryxd/{MiningExecutables.Node}";
    public string DataDirectory { get; set; } = OperatingSystem.IsLinux() ? "KeryxData" : "../KeryxData";
}

public sealed class MinerConfig
{
    public string Executable { get; set; } = $"miner/{MiningExecutables.Reference}";
    public int StopTimeoutSeconds { get; set; } = 8;
    public string StatsAddress { get; set; } = "127.0.0.1";
    public int StatsPort { get; set; } = 3338;
}

public sealed class TierConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string NameFr { get; set; } = "";
    public string NameEn { get; set; } = "";
    public string Model { get; set; } = "";
    public int MinVramGb { get; set; }
    public string Argument { get; set; } = "";
    public string ForceName { get; set; } = "";
    public bool IsAuto => Id.Equals("auto", StringComparison.OrdinalIgnoreCase);

    internal static List<TierConfig> CreateDefaults() =>
    [
        new() { Id = "auto", Name = "Auto" },
        Create("very-light", 0, "Kev-4B", 8),
        Create("light", 1, "GLiDE-9B", 12),
        Create("default", 2, "Gemma-4-26B-A4B", 16),
        Create("high", 3, "Inkling-2-Mini", 24),
        Create("very-high", 4, "Qwen3.8-27B TURBO", 32),
        Create("ultra", 5, "Ling-3.2-air", 80),
        Create("very-ultra", 6, "GLM-5.3-Flash", 96),
        Create("max", 7, "DeepSeek-V4.1-Flash", 141)
    ];

    private static TierConfig Create(string id, int tier, string model, int vram) => new()
    {
        Id = id,
        ForceName = id,
        NameFr = $"T{tier} · {vram} Go",
        NameEn = $"T{tier} · {vram} GB",
        Model = model,
        MinVramGb = vram
    };
}

public sealed record GpuLaunchSelection(
    int Index,
    string Uuid,
    bool IsSelected,
    bool IsAuto,
    string ForceName,
    string AutoForceName);

public sealed record MinerConnection(string Address, int? Port, bool IsPool)
{
    public static MinerConnection Solo(string address, int port) => new(address, port, false);
    public static MinerConnection Pool(string address) => new(address, null, true);
}
