namespace Vesper.Utilities;

internal static class AppPaths
{
    private const string AppFolderName = "Vesper";

    // 嵌入式宿主（包括无界面测试）可在首次使用前指定独立目录，避免读写桌面用户的数据。
    private static readonly string? _dataDirectory = AppContext.GetData("Vesper.DataDirectory") as string;

    internal static string AppDataDirectory { get; } = _dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), AppFolderName);

    internal static string LocalDataDirectory { get; } = _dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    internal static string SettingsFile { get; } = Path.Combine(AppDataDirectory, "settings.json");

    internal static string CommandsFile { get; } = Path.Combine(AppDataDirectory, "commands.json");

    internal static string KnownHostsFile { get; } = Path.Combine(AppDataDirectory, "known_hosts.json");

    internal static string VaultKeyFile { get; } = Path.Combine(LocalDataDirectory, ".vault.key");

    internal static string LogsDirectory { get; } = Path.Combine(AppDataDirectory, "logs");

    internal static void EnsureParentDirectory(string filePath)
    {
        if (Path.GetDirectoryName(filePath) is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
        }
    }
}
