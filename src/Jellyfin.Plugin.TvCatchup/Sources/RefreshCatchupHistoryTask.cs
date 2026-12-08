using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.TvCatchup.Sources;

public sealed class RefreshCatchupHistoryTask(CatchupHistory history, LiveTvSourceDiscovery discovery) : IScheduledTask
{
    public string Name => "Refresh IPTV catch-up history";

    public string Key => "RefreshIptvCatchupHistory";

    public string Description => "Import configured IPTV playlists and XMLTV programmes.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            if (plugin.Configuration.Sources.Length == 0)
            {
                var detected = await discovery.DetectAsync(cancellationToken).ConfigureAwait(false);
                if (detected.Sources.Length > 0)
                {
                    history.UseDetectedSources(new CatchupConfiguration { Sources = detected.Sources });
                }
            }

            await history.RefreshAsync(plugin.Configuration, cancellationToken);
        }

        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new() { Type = TaskTriggerInfoType.StartupTrigger },
        new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(1).Ticks }
    ];
}
