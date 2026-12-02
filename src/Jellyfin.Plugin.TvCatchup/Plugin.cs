using Jellyfin.Plugin.TvCatchup.Playback;
using Jellyfin.Plugin.TvCatchup.Recordings;
#if NATIVE_DVR
using MediaBrowser.Controller.LiveTv;
#endif
using Jellyfin.Plugin.TvCatchup.Sources;
using Jellyfin.Plugin.TvCatchup.WebIntegration;
using Microsoft.AspNetCore.Hosting;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyfin.Plugin.TvCatchup;

public sealed class Plugin : BasePlugin<CatchupConfiguration>
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer)
        : base(paths, serializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "IPTV Catch-up";

    public override Guid Id => new("26104f9d-743e-42a8-a043-f2ce65edec27");
}

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.TryAddSingleton(TimeProvider.System);
        serviceCollection.AddTransient<IStartupFilter, WebIntegrationStartupFilter>();
        serviceCollection.AddSingleton<CatchupUrlResolver>();
        serviceCollection.AddSingleton<CatchupHistory>();
        serviceCollection.AddSingleton<LiveTvSourceDiscovery>();
        serviceCollection.AddSingleton<ArchivePlayback>();
#if NATIVE_DVR
        serviceCollection.AddSingleton<IArchiveRecordingProvider, CatchupRecordingProvider>();
        serviceCollection.AddSingleton<IProgrammeRecordingState, CatchupRecordingState>();
#else
        serviceCollection.AddSingleton<StockRecordingJobs>();
        serviceCollection.AddSingleton<IProgrammeRecordingState>(services => services.GetRequiredService<StockRecordingJobs>());
        serviceCollection.AddHostedService(services => services.GetRequiredService<StockRecordingJobs>());
#endif
        serviceCollection.AddHostedService(services => services.GetRequiredService<ArchivePlayback>());
        serviceCollection.AddHttpClient(CatchupHistory.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    }
}
