using Avalonia;
using PmnMinerApp.Services;

namespace PmnMinerApp;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsLinux()) return 1;

        var folder = ApplicationPaths.UserDataDirectory;
        Directory.CreateDirectory(folder);
        using var instanceLock = new FileStream(Path.Combine(folder, ".instance.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.ReadWrite);
        try { instanceLock.Lock(0, 1); }
        catch (IOException)
        {
            Console.Error.WriteLine("PMN Miner App est déjà ouvert / is already running.");
            return 1;
        }

        try
        {
            if (ApplicationPaths.IsDebianPackage)
            {
                foreach (var backend in new[] { "miner", "miner-suprnova", "keryxd" })
                    Directory.CreateDirectory(Path.Combine(folder, backend));
            }

            return AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            File.AppendAllText(Path.Combine(folder, "crash.log"), $"[{DateTimeOffset.Now:O}] {ex}{Environment.NewLine}");
            return 1;
        }
    }
}
