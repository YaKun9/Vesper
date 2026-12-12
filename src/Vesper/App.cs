using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Vesper.Models;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    internal static bool IsSystemShutdown { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Services = AppServices.Build();
        AgentSlashCommands.Initialize();
        AppSettings.Current.TrackTheme();
        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                MacPlatform.ApplyDockIcon();
                desktop.MainWindow = new MainWindow { DataContext = CreateMainViewModel() };
                desktop.MainWindow.Closing += (_, e) => IsSystemShutdown = e.CloseReason == WindowCloseReason.OSShutdown;
                desktop.Exit += OnDesktopExit;
                break;
            case ISingleViewApplicationLifetime singleView:
                singleView.MainView = new MainView { DataContext = CreateMainViewModel() };
                break;
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        // 到 Exit 才确定用户没有取消退出。不可取消的系统关机不等待网络与磁盘。
        if (IsSystemShutdown)
        {
            return;
        }

        var preferences = AppSettings.Current.FlushPreferencesAsync();
        var sessions = Services.GetRequiredService<SessionManager>().CloseAsync();
        try
        {
            if (!Task.WhenAll(preferences, sessions).Wait(TimeSpan.FromSeconds(3)))
            {
                AppLogFile.Current.Write("Shutdown", "Timed out waiting for preferences and session cleanup.", LogLevel.Warning);
            }
        }
        catch (AggregateException ex)
        {
            AppLogFile.Current.Write("Shutdown", "Failed to flush pending changes during shutdown.", LogLevel.Error, ex.GetBaseException());
        }
    }

    private static MainViewModel CreateMainViewModel() => Services.GetRequiredService<MainViewModel>();
}
