using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.TvCatchup.Sources;

public sealed class RefreshCatchupHistoryTask(CatchupHistory history) : IScheduledTask
{
    public string Name => "Refresh IPTV catch-up history";

    public string Key => "RefreshIptvCatchupHistory";

    public string Description => "Import configured IPTV playlists and XMLTV programmes.";

    public string Category => "Live TV";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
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
