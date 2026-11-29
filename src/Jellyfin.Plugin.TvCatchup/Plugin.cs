using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TvCatchup;

public sealed class Plugin : BasePlugin
{
    public override string Name => "IPTV Catch-up";

    public override Guid Id => new("26104f9d-743e-42a8-a043-f2ce65edec27");
}

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton(TimeProvider.System);
        serviceCollection.AddSingleton<CatchupUrlResolver>();
    }
}
