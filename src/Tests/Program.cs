using System.Text.Json;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

var failures = new List<string>();

void Check(bool condition, string name)
{
    if (!condition) failures.Add(name);
}

await SessionHistoryTests.RunAsync(Check);
await LinuxProcessTests.RunAsync(Check);

await ActivityLogTests.RunAsync(Check, args.Length == 1 && int.TryParse(args[0], out var nodePort) ? nodePort : null);

var start = new DateTime(2026, 9, 2, 8, 0, 0, DateTimeKind.Utc);
var parser = new MinerLogParser();
var solo = parser.Parse("Found a block on #0: abc", new MinerStats(), false);
Check(solo.Accepted == 0, "found block must not be counted before submission");
solo = parser.Parse("Block submitted successfully!", solo, false);
Check(solo.Accepted == 1, "successful solo submission must count once");
solo = parser.Parse("[NODE] Accepted block 0123456789abcdef via relay", solo, false);
Check(solo.Accepted == 1, "relayed node block must not affect miner counters");
solo = parser.Parse("Failed submitting block: stale", solo, false);
Check(solo.Rejected == 1, "Keryx solo submission failure counts as rejected");

var pool = parser.Parse("Shares: Accepted: 12 Stale: 1 Low difficulty: 2 Duplicate: 3 Pending: 4", new MinerStats(), true);
Check(pool.Accepted == 12 && pool.Rejected == 6, "pool summary counters");
var rate = parser.Parse("Current hashrate is 1.45 Mhash/s", new MinerStats(), false);
Check(Math.Abs(rate.HashrateMh - 1.45) < 0.0001, "Mhash/s parser");

Check(MinerLogParser.TryParseDeviceShares(
        "[2026-12-10T11:55:16 INFO] Device #0 (NVIDIA GeForce RTX 5050): 1.13 Mhash/s | 70 °C | Fan 50% | A: 52 / R: 0",
        out var gpu, out var gpuAccepted, out var gpuRejected)
      && gpu == 0 && gpuAccepted == 52 && gpuRejected == 0, "Suprnova cumulative counters belong to the named CUDA device");
Check(MinerLogParser.TryParseDeviceShares("Device #12: 0 hash/s (preparing) | A: 3 / R: 2",
        out gpu, out gpuAccepted, out gpuRejected)
      && gpu == 12 && gpuAccepted == 3 && gpuRejected == 2, "GPU number and rejected share count are independent");
Check(!MinerLogParser.TryParseDeviceShares("Shares: Accepted: 52 Stale: 0 Pending: 0", out _, out _, out _)
      && !MinerLogParser.TryParseDeviceShares("Share accepted (GPU0)", out _, out _, out _),
    "aggregate and incremental log messages cannot substitute for a device snapshot");
Check(MinerLogParser.TryParseDeviceIndex("GPU3", out gpu) && gpu == 3
      && MinerLogParser.TryParseDeviceIndex("#1 (NVIDIA GeForce)", out gpu) && gpu == 1
      && !MinerLogParser.TryParseDeviceIndex("CPU0", out _), "miner API device labels");

var minerConfig = new MinerConfig { StatsAddress = "127.0.0.1", StatsPort = 3338 };
var selections = new[]
{
    new GpuLaunchSelection(1, "GPU-one", true, "light"),
    new GpuLaunchSelection(3, "GPU-three", true, null)
};
var argsList = MinerService.BuildArguments(minerConfig, MinerBackend.Reference, "keryx:testaddress1234567890", MinerConnection.Solo("127.0.0.1", 22110), selections);
Check(argsList.Contains("--max") && argsList.TakeLast(2).SequenceEqual(new[] { "--force-model", "light" }),
    "reference miner leaves trailing CUDA devices in native Auto without a T2 ceiling");
var suprnovaArgs = MinerService.BuildArguments(minerConfig, MinerBackend.Suprnova,
    "keryx:testaddress1234567890", MinerConnection.Pool("stratum+tcp://krx.suprnova.cc:4404"), selections, "rig_01");
Check(suprnovaArgs.SequenceEqual(new[]
{
    "-a", "keryx:testaddress1234567890.rig_01",
    "-s", "stratum+tcp://krx.suprnova.cc:4404",
    "--api-bind", "127.0.0.1:3338",
    "--no-tui", "--no-resident-tree", "--force-model", "light"
}), "Suprnova command-line contract");
Check(MinerService.TryParsePoolEndpoint("stratum+ssl://krx.suprnova.cc:4405", out var sslHost, out var sslPort)
      && sslHost == "krx.suprnova.cc" && sslPort == 4405, "Suprnova SSL endpoint validation");
Check(MinerService.IsValidSuprnovaWorker("rig_01") && !MinerService.IsValidSuprnovaWorker("rig.01"), "Suprnova worker validation");
Check(IpfsPreflightService.ParseTcpPort("/ip4/127.0.0.1/tcp/8081") == 8081, "IPFS multiaddress port parser");

var h18Tiers = TierConfig.CreateDefaults().Where(tier => !tier.IsAuto).ToArray();
Check(h18Tiers.Select(tier => tier.MinVramGb).SequenceEqual(new[] { 8, 12, 16, 24, 32, 80, 96, 141 }),
    "reference H18 tier VRAM thresholds");
var h18Selection = new[]
{
    new GpuLaunchSelection(4, "GPU-high", true, h18Tiers[7].ForceName),
    new GpuLaunchSelection(0, "GPU-auto", true, null),
    new GpuLaunchSelection(2, "GPU-unselected", false, "light"),
    new GpuLaunchSelection(3, "GPU-mid", true, "high"),
    new GpuLaunchSelection(5, "GPU-auto-mid", true, null),
    new GpuLaunchSelection(6, "GPU-low", true, "very-light")
};
var h18Pool = MinerConnection.Pool("stratum+ssl://krx.suprnova.cc:4405");
foreach (var backend in Enum.GetValues<MinerBackend>())
{
    var launchArgs = MinerService.BuildArguments(minerConfig, backend, "keryx:example00000000000000000", h18Pool, h18Selection, "rig01");
    Check(launchArgs.TakeLast(2).SequenceEqual(new[] { "--force-model", ",high,max,,very-light" }),
        $"{backend} honors manual model choices and keeps native Auto in intervening selected CUDA slots");
    Check(!launchArgs.Contains("--port") && launchArgs.Contains(h18Pool.Address), $"{backend} takes the full pool URI");

    var autoArgs = MinerService.BuildArguments(minerConfig, backend, "keryx:example00000000000000000",
        h18Pool, h18Selection.Select(gpu => gpu with { ForcedModel = null }).ToArray(), "rig01");
    Check(!autoArgs.Contains("--force-model") && autoArgs.Contains("--max") == (backend == MinerBackend.Reference),
        $"{backend} allows each GPU to select its best tier when every model is Auto");

    var manualArgs = MinerService.BuildArguments(minerConfig, backend, "keryx:example00000000000000000",
        h18Pool, [new GpuLaunchSelection(3, "GPU-manual", true, "max")], "rig01");
    Check(!manualArgs.Contains("--max") && manualArgs.TakeLast(2).SequenceEqual(new[] { "--force-model", "max" }),
        $"{backend} preserves a manual model choice without changing the native ceiling");
}

foreach (var payload in new[] { "{}", """{"devices":null}""", """{"devices":[null]}""" })
{
    using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
    var stats = await MinerStatsService.ParseStatsAsync(stream);
    Check(stats?.Devices.Count == 0, "missing or null telemetry devices leave an empty, iterable list");
}
using (var stream = new MemoryStream("""{"devices":[null,{"id":"GPU0"}]}"""u8.ToArray()))
{
    var stats = await MinerStatsService.ParseStatsAsync(stream);
    Check(stats?.Devices.SingleOrDefault()?.Id == "GPU0", "valid telemetry survives a null device entry");
}

var officialStats = JsonSerializer.Deserialize<MinerApiStats>(
    """{"total_hashrate_hs":1000000,"accepted_blocks":3,"devices":[{"id":"GPU0","hashrate_hs":1000000,"fan_percent":42,"power_draw_w":72.5}]}""");
Check(officialStats is { AcceptedBlocks: 3, Shares: null }
      && officialStats.Devices.Single() is { Id: "GPU0", FanPercent: 42, PowerDrawW: 72.5 }, "official stats response");

var suprnovaStats = JsonSerializer.Deserialize<MinerApiStats>(
    """{"total_hashrate_hs":2300000,"shares":{"accepted":25,"rejected":2},"inference_paused_all":true,"devices":[{"name":"#0 (NVIDIA GPU):","hashrate_hs":2300000,"fan_pct":51,"power_w":98.5}]}""");
Check(suprnovaStats is { Shares: { Accepted: 25, Rejected: 2 }, InferencePausedAll: true }
      && suprnovaStats.Devices.Single() is { Name: "#0 (NVIDIA GPU):", SuprnovaFanPercent: 51, SuprnovaPowerDrawW: 98.5, BlocksAccepted: null, BlocksRejected: null },
    "Suprnova 0.18 stats response");

var previousSettings = JsonSerializer.Deserialize<UserSettings>(
    """{"Language":"en","RemovedDisplayOption":true,"Gpus":{"GPU-1":{"Selected":true,"TierId":"very-high"}}}""");
Check(previousSettings?.Language == "en" && previousSettings.Gpus["GPU-1"].TierId == "very-high",
    "existing settings load with removed fields and preserve GPU tier IDs");

var tooltip = TrayTextFormatter.Format(4, "5,82 MH/s", "61 °C");
Check(tooltip == "PMN Miner App\n4 GPU • 5,82 MH/s • 61 °C", "tray tooltip content");
Check(tooltip.Length <= 63, "tray tooltip Windows length limit");

var health = new MiningHealthMonitor();
var healthStart = health.Evaluate(start, true, true, 0, 70, false);
Check(healthStart.NewAlerts.Count == 0, "zero hashrate must not alert immediately");
Check(health.Evaluate(start.AddMinutes(4).AddSeconds(59), true, true, 0, 70, false).NewAlerts.Count == 0,
    "zero hashrate grace period");
var zeroAlert = health.Evaluate(start.AddMinutes(5), true, true, 0, 70, false);
Check(zeroAlert.ZeroHashrateWarning
    && zeroAlert.NewAlerts.SingleOrDefault()?.Kind == MiningHealthAlertKind.ZeroHashrate,
    "zero hashrate warning after five minutes");
Check(health.Evaluate(start.AddMinutes(6), true, true, 0, 70, false).NewAlerts.Count == 0,
    "zero hashrate warning must not repeat continuously");
Check(health.Evaluate(start.AddMinutes(6).AddSeconds(1), true, true, 0.5, 70, false).HashrateRecovered,
    "hashrate recovery");

health.Reset();
health.Evaluate(start, true, true, 1, 85, false);
Check(health.Evaluate(start.AddSeconds(29), true, true, 1, 85, false).NewAlerts.Count == 0,
    "temperature warning delay");
health.Evaluate(start.AddSeconds(30), true, true, 1, 82, false);
health.Evaluate(start.AddSeconds(31), true, true, 1, 85, false);
Check(health.Evaluate(start.AddSeconds(60), true, true, 1, 85, false).NewAlerts.Count == 0,
    "temperature warning requires a continuous interval");
var temperatureAlert = health.Evaluate(start.AddSeconds(61), true, true, 1, 85, false);
Check(temperatureAlert.TemperatureWarning
    && temperatureAlert.NewAlerts.SingleOrDefault()?.Kind == MiningHealthAlertKind.HighTemperature,
    "temperature alert after sustained threshold");
Check(health.Evaluate(start.AddSeconds(62), true, true, 1, 82, false).TemperatureWarning,
    "temperature warning hysteresis");
Check(health.Evaluate(start.AddSeconds(63), true, true, 1, 80, false).TemperatureRecovered,
    "temperature warning recovery");

health.Reset();
health.Evaluate(start, true, true, 0, 74, false, 75);
health.Evaluate(start.AddSeconds(1), true, true, 1, 76, false, 75);
Check(health.Evaluate(start.AddSeconds(31), true, true, 1, 76, false, 75).TemperatureWarning,
    "selected temperature warning threshold is used");
Check(!health.Evaluate(start.AddSeconds(32), true, true, 1, 76, false, 80).TemperatureWarning,
    "changing the GPU temperature threshold clears its old warning");
health.Reset();
health.Evaluate(start, true, true, 0, 70, false);
Check(health.Evaluate(start.AddMinutes(6), true, true, 0.000001, 70, false).NewAlerts.Count == 0,
    "a positive hashrate is never treated as zero");

health.Reset();
health.Evaluate(start, true, true, 0, 70, true);
Check(health.Evaluate(start.AddMinutes(5), true, true, 0, 70, true).NewAlerts.Count == 0,
    "OPoI inference must not trigger a zero hashrate warning");

await RewardsTests.RunAsync(Check);

if (failures.Count == 0)
{
    Console.WriteLine("All PMN Miner App smoke tests passed.");
    return 0;
}

foreach (var failure in failures) Console.Error.WriteLine("FAILED: " + failure);
return 1;
