using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using Vesper.Services;
using Vesper.Settings;
using Vesper.ViewModels;
using Vesper.Views;

namespace Vesper;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Services = AppServices.Build();
        AppSettings.Current.TrackTheme();
        switch (ApplicationLifetime)
        {
            case IClassicDesktopStyleApplicationLifetime desktop:
                MacPlatform.ApplyDockIcon();
                desktop.MainWindow = new MainWindow { DataContext = CreateMainViewModel() };
                break;
            case ISingleViewApplicationLifetime singleView:
                singleView.MainView = new MainView { DataContext = CreateMainViewModel() };
                break;
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static MainViewModel CreateMainViewModel() => Services.GetRequiredService<MainViewModel>();
}
