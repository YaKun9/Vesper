namespace Vesper.Utilities;

internal static class AppPaths
{
    private const string AppFolderName = "Vesper";

    internal static string AppDataDirectory { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), AppFolderName);

    internal static string LocalDataDirectory { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    internal static string SettingsFile { get; } = Path.Combine(AppDataDirectory, "settings.json");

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
