using Microsoft.Extensions.DependencyInjection;
using Vesper.ViewModels;

namespace Vesper.Services;

public static class AppServices
{
    public static IServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<SessionManager>();
        services.AddSingleton<OpsAgentService>();
        services.AddSingleton<MainViewModel>();
        return services.BuildServiceProvider();
    }
}
