using System.Runtime.InteropServices;

namespace Vesper;

/// <summary>
/// 部分 Web 字体和旧式 Type 1 字体没有 Skia 所需的 SFNT 表，可能导致首帧布局失败。
/// Skia 独立加载 Fontconfig，须在它初始化之前指定配置文件。只影响本进程。
/// </summary>
internal static partial class LinuxFonts
{
    internal static void Configure()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("FONTCONFIG_FILE") is not null ||
            Environment.GetEnvironmentVariable("FONTCONFIG_PATH") is not null || !File.Exists("/etc/fonts/fonts.conf"))
        {
            return;
        }

        var config = Path.Combine(AppContext.BaseDirectory, "Assets", "vesper-fonts.conf");
        if (File.Exists(config))
        {
            // 在 Unix 上 Environment.SetEnvironmentVariable 不会更新原生库读取的 environ。
            _ = SetEnvironment("FONTCONFIG_FILE", config, 0);
        }
    }

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnvironment(string name, string value, int overwrite);
}
