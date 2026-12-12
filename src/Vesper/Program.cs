using Avalonia;
using Vesper.Models;
using Vesper.Services;

namespace Vesper;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        RegisterCrashHandlers();
        try
        {
            LinuxFonts.Configure();
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppLogFile.Current.Write("Fatal", "Unhandled UI exception.", LogLevel.Error, ex);
            throw;
        }
        finally
        {
            if (!App.IsSystemShutdown)
            {
                AppLogFile.Current.Dispose();
            }
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().UseArcApp().LogToTrace();

    // 在应用启动最早期注册全局异常兜底，确保未捕获的后台异常和崩溃栈均经脱敏落盘。
    private static void RegisterCrashHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                AppLogFile.Current.Write("Fatal", "Unhandled domain exception.", LogLevel.Error, ex);
            }
            else
            {
                AppLogFile.Current.Write("Fatal", $"Unhandled non-exception object: {e.ExceptionObject}", LogLevel.Error);
            }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLogFile.Current.Write("Task", "Unobserved task exception.", LogLevel.Error, e.Exception);
            e.SetObserved();
        };
    }
}
