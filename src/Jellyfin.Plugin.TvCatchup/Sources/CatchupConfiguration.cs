using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.TvCatchup.Sources;

public sealed class CatchupConfiguration : BasePluginConfiguration
{
    public bool DisableWebIntegration { get; set; }

    /// <summary>
    /// Mirror every completed catch-up programme into the DVR recordings folder as a .strm entry
    /// pointing at the provider archive. Enabled by default.
    /// </summary>
    public bool AutoMirror { get; set; } = true;

    public CatchupSourceConfiguration[] Sources { get; set; } = [];
}

public sealed class CatchupSourceConfiguration
{
    public string Id { get; set; } = string.Empty;

    public string PlaylistUrl { get; set; } = string.Empty;

    public string? PlaylistUserAgent { get; set; }

    public string GuideUrl { get; set; } = string.Empty;
    public string? ArchiveOrigin { get; set; }

    public CatchupChannelMapping[] ChannelMappings { get; set; } = [];
}

public sealed class CatchupChannelMapping
{
    public string TvgId { get; set; } = string.Empty;

    public Guid ChannelId { get; set; }

    public string? GuideChannelId { get; set; }
}
