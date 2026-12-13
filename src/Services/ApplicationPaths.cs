using System.IO;

namespace PmnMinerApp.Services;

internal static class ApplicationPaths
{
    internal static bool IsDebianPackage => OperatingSystem.IsLinux()
        && Environment.GetEnvironmentVariable("PMN_MINER_APP_PACKAGED") == "1";

    internal static string UserDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify), "PmnMinerApp");

    internal static string ToolsDirectory => IsDebianPackage ? UserDataDirectory : AppContext.BaseDirectory;

    internal static string ConfigurationPath
    {
        get
        {
            var userConfig = Path.Combine(UserDataDirectory, "appsettings.json");
            return IsDebianPackage && File.Exists(userConfig)
                ? userConfig : Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        }
    }
}
