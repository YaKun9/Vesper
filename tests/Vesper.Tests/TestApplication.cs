using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;
using Vesper.Services;
using Vesper.Tests;

[assembly: AvaloniaTestApplication(typeof(TestApplication))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Vesper.Tests;

public static class TestApplication
{
    [ModuleInitializer]
    public static void IsolateAppData()
    {
        // 早于 AppSettings、指纹表与滚动日志的静态初始化，包含非 Avalonia 测试。
        var directory = Directory.CreateTempSubdirectory("vesper-test-");
        AppContext.SetData("Vesper.DataDirectory", directory.FullName);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            AppLogFile.Current.Dispose();
            directory.Delete(true);
        };
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).UseArcApp();
}
