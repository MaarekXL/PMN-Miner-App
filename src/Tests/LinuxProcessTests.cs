using System.Runtime.Versioning;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

internal static class LinuxProcessTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        if (!OperatingSystem.IsLinux()) return;
        var defaults = new AppConfig();
        check(defaults.Miner.Executable == "miner/keryx-miner", "Debian reference miner default");
        check(defaults.SuprnovaMiner.Executable == "miner-suprnova/run.sh", "Debian Suprnova launcher default");
        check(defaults.Node.Executable == "keryxd/keryxd", "Debian node default");

        var directory = Directory.CreateTempSubdirectory("pmn process test ");
        const string residentTreeVariable = "KERYX_RESIDENT_TREE";
        var originalResidentTree = Environment.GetEnvironmentVariable(residentTreeVariable);
        try
        {
            Environment.SetEnvironmentVariable(residentTreeVariable, "1");
            CheckPackagedPaths(check, directory.FullName);
            await CheckFactoryPowerLimitAsync(check, directory.FullName);
            foreach (var backend in Enum.GetValues<MinerBackend>())
            {
                var executable = MinerService.ResolveExecutablePath(directory.FullName,
                    backend == MinerBackend.Reference ? MiningExecutables.Reference : MiningExecutables.Suprnova);
                var exitFile = Path.Combine(directory.FullName, "stopped");
                await File.WriteAllTextAsync(executable, """
                    #!/bin/sh
                    trap 'printf "%s" "SIGINT" > stopped; exit 0' INT
                    printf 'ready|%s|%s|%s\n' "$HOME" "$CUDA_VISIBLE_DEVICES" "${KERYX_RESIDENT_TREE-unset}"
                    while true; do sleep 0.05; done
                    """);
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                await using var miner = new MinerService();
                var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                miner.LineReceived += (line, _, _) => { if (line.StartsWith("ready|")) ready.TrySetResult(line); };
                await miner.StartAsync(new MinerConfig { Executable = directory.FullName }, backend, "keryx:example",
                    backend == MinerBackend.Reference ? MinerConnection.Solo("127.0.0.1", 22110)
                        : MinerConnection.Pool("stratum+tcp://127.0.0.1:4404"),
                    [new GpuLaunchSelection(0, "GPU-fictional", true, null)], worker: "rig01");
                var started = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var home = backend == MinerBackend.Reference ? directory.FullName : Environment.GetEnvironmentVariable("HOME");
                check(started == $"ready|{home}|GPU-fictional|unset", $"Debian {backend} process environment");
                await miner.StopAsync(2);
                check(File.Exists(exitFile) && await File.ReadAllTextAsync(exitFile) == "SIGINT" && !miner.IsRunning,
                    $"Debian {backend} clean stop via SIGINT");
                File.Delete(exitFile);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(residentTreeVariable, originalResidentTree);
            directory.Delete(recursive: true);
        }
    }

    [SupportedOSPlatform("linux")]
    private static async Task CheckFactoryPowerLimitAsync(Action<bool, string> check, string temporaryDirectory)
    {
        var executable = Path.Combine(temporaryDirectory, "nvidia-smi");
        var commandLog = Path.Combine(temporaryDirectory, "power-command");
        await File.WriteAllTextAsync(executable, """
            #!/bin/sh
            case "$1" in
                --query-gpu=*power.default_limit*)
                    printf '%s\n' '0, GPU-first, Test GPU, 8151, 60, 160, 95, 595.40, 130' \
                                  '1, GPU-second, Test GPU, 8151, 60, 160, 100, 595.40, [N/A]'
                    ;;
                --id=*) printf '%s\n' "$*" >> "$(dirname "$0")/power-command" ;;
                *) exit 1 ;;
            esac
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", temporaryDirectory + Path.PathSeparator + originalPath);
            var nvidia = new NvidiaService();
            var gpus = await nvidia.DetectAsync();
            check(gpus.Count == 2 && gpus[0].PowerLimitW == 95 && gpus[0].FactoryPowerLimitW == 130 &&
                  gpus[1].FactoryPowerLimitW is null, "NVIDIA distinguishes current and factory power limits");
            var restored = await nvidia.RestoreFactoryPowerLimitAsync(gpus[0]);
            await nvidia.RestoreFactoryPowerLimitAsync(gpus[0] with { PowerLimitW = restored });
            try
            {
                await nvidia.RestoreFactoryPowerLimitAsync(gpus[1]);
                check(false, "NVIDIA reports an unavailable factory limit");
            }
            catch (InvalidOperationException) { }
            check(restored == 130 && (await File.ReadAllLinesAsync(commandLog)).SequenceEqual(["--id=GPU-first --power-limit=130"]),
                "NVIDIA writes the factory limit by UUID only when needed");
        }
        finally { Environment.SetEnvironmentVariable("PATH", originalPath); }
    }

    private static void CheckPackagedPaths(Action<bool, string> check, string temporaryDirectory)
    {
        const string dataHomeVariable = "XDG_DATA_HOME";
        const string packageVariable = "PMN_MINER_APP_PACKAGED";
        var originalDataHome = Environment.GetEnvironmentVariable(dataHomeVariable);
        var originalPackageMode = Environment.GetEnvironmentVariable(packageVariable);
        var newDataHome = Path.Combine(temporaryDirectory, "first launch");
        try
        {
            Environment.SetEnvironmentVariable(dataHomeVariable, newDataHome);
            Environment.SetEnvironmentVariable(packageVariable, "1");
            var userFolder = Path.Combine(newDataHome, "PmnMinerApp");
            check(ApplicationPaths.ToolsDirectory == userFolder && !Directory.Exists(userFolder),
                "Debian package resolves its data path before the first launch");
            check(ApplicationPaths.ConfigurationPath == Path.Combine(AppContext.BaseDirectory, "appsettings.json"),
                "Debian package falls back to the installed configuration");
            Directory.CreateDirectory(userFolder);
            var customConfig = Path.Combine(userFolder, "appsettings.json");
            File.WriteAllText(customConfig, "{}");
            check(ApplicationPaths.ConfigurationPath == customConfig, "Debian package honours the user configuration");
        }
        finally
        {
            Environment.SetEnvironmentVariable(dataHomeVariable, originalDataHome);
            Environment.SetEnvironmentVariable(packageVariable, originalPackageMode);
        }
    }
}
