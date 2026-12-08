using System.Globalization;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Model.LiveTv;
using Xunit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.TvCatchup.Tests;

/// <summary>
/// Auto-detect gate chain and channel matching. Every skipped tuner must leave a
/// human-readable diagnostic, and a playlist that was read successfully must always
/// produce a source even when no channel matches yet (the settings page can then map
/// channels manually).
/// </summary>
public sealed class LiveTvSourceDiscoveryTests
{
    private const string TunerUrl = "http://live.test/playlist.m3u";

    private static readonly string Playlist = "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"bbc.one\" catchup=\"default\" catchup-days=\"7\",BBC One\n" +
        "http://live.test/bbc-one.m3u8\n";

    private static LiveTvOptions Options(
        string tunerUrl = TunerUrl,
        string[]? tunerTypes = null,
        ListingsProviderInfo? guide = null)
    {
        return new LiveTvOptions
        {
            TunerHosts =
            [
                new TunerHostInfo
                {
                    Id = "tuner-1",
                    Type = tunerTypes?[0] ?? "m3u",
                    Url = tunerUrl,
                    UserAgent = "CatchupTest/1.0"
                }
            ],
            ListingProviders = guide is null ? [] : [guide]
        };
    }

    private static ListingsProviderInfo Guide(
        string path = "http://live.test/guide.xml",
        bool enableAllTuners = true,
        string[]? enabledTuners = null)
    {
        return new ListingsProviderInfo
        {
            Type = "xmltv",
            Path = path,
            EnableAllTuners = enableAllTuners,
            EnabledTuners = enabledTuners ?? []
        };
    }

    private static Task<IReadOnlyDictionary<string, string>> NoCache(string tunerId)
    {
        return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    }

    private static ILookup<string, Guid> NoChannels()
    {
        return Array.Empty<string>().ToLookup(key => key, _ => Guid.Empty);
    }

    private static Task<string> Fetch(string playlist, Uri? address = null, string? userAgent = null)
    {
        _ = address;
        _ = userAgent;
        return Task.FromResult(playlist);
    }

    [Fact]
    public async Task DiscoverAsync_MapsMatchingChannelAndReportsSteps()
    {
        var externalId = ExternalId(TunerUrl, "http://live.test/bbc-one.m3u8");
        var channelId = Guid.NewGuid();
        var channels = new[] { new { ExternalId = externalId, Id = channelId } }
            .ToLookup(channel => channel.ExternalId, channel => channel.Id, StringComparer.OrdinalIgnoreCase);

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (address, userAgent, _) => Fetch(Playlist, address, userAgent),
            channels,
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        var source = Assert.Single(result.Sources);
        Assert.Equal("http://live.test/playlist.m3u", source.PlaylistUrl);
        Assert.Equal("http://live.test/guide.xml", source.GuideUrl);
        var mapping = Assert.Single(source.ChannelMappings);
        Assert.Equal("bbc.one", mapping.TvgId);
        Assert.Equal(channelId, mapping.ChannelId);
        Assert.Contains(result.Diagnostics, step => step.Contains("1 of 1 entries matched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_WarnsWhenPlaylistCarriesNoCatchupMetadata()
    {
        // The live report behind issue #12: 784 mappings over a playlist with zero catch-up
        // attributes — detection must say the refresh will mirror nothing, not look healthy.
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n";
        var externalId = ExternalId(TunerUrl, "http://live.test/bbc-one.m3u8");
        var channels = new[] { new { ExternalId = externalId, Id = Guid.NewGuid() } }
            .ToLookup(channel => channel.ExternalId, channel => channel.Id, StringComparer.OrdinalIgnoreCase);
        var logger = new RecordingLogger<LiveTvSourceDiscovery>();

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (address, userAgent, _) => Fetch(playlist, address, userAgent),
            channels,
            NoCache,
            logger,
            CancellationToken.None);

        Assert.Contains(result.Diagnostics, step => step.Contains("NO channel carries catch-up metadata", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, step => step.Contains("0 carrying catch-up metadata", StringComparison.Ordinal));
        Assert.True(logger.Contains(LogLevel.Warning, "playlist carries no catch-up metadata"), logger.Dump());
    }

    [Fact]
    public async Task DiscoverAsync_StaysSilentWhenCatchupMetadataIsPresent()
    {
        var externalId = ExternalId(TunerUrl, "http://live.test/bbc-one.m3u8");
        var channels = new[] { new { ExternalId = externalId, Id = Guid.NewGuid() } }
            .ToLookup(channel => channel.ExternalId, channel => channel.Id, StringComparer.OrdinalIgnoreCase);
        var logger = new RecordingLogger<LiveTvSourceDiscovery>();

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (address, userAgent, _) => Fetch(Playlist, address, userAgent),
            channels,
            NoCache,
            logger,
            CancellationToken.None);

        Assert.DoesNotContain(result.Diagnostics, step => step.Contains("NO channel carries catch-up metadata", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, step => step.Contains("1 carrying catch-up metadata", StringComparison.Ordinal));
        Assert.False(logger.Contains(LogLevel.Warning, "playlist carries no catch-up metadata"), logger.Dump());
    }

    [Fact]
    public async Task DiscoverAsync_TreatsTimeshiftOnlyPlaylistAsCapable()
    {
        // timeshift entries pass the strict reader without a catchup attribute — no warning.
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\" timeshift=\"2\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n";
        var externalId = ExternalId(TunerUrl, "http://live.test/bbc-one.m3u8");
        var channels = new[] { new { ExternalId = externalId, Id = Guid.NewGuid() } }
            .ToLookup(channel => channel.ExternalId, channel => channel.Id, StringComparer.OrdinalIgnoreCase);
        var logger = new RecordingLogger<LiveTvSourceDiscovery>();

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (address, userAgent, _) => Fetch(playlist, address, userAgent),
            channels,
            NoCache,
            logger,
            CancellationToken.None);

        Assert.Contains(result.Diagnostics, step => step.Contains("1 carrying catch-up metadata", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Diagnostics, step => step.Contains("NO channel carries catch-up metadata", StringComparison.Ordinal));
        Assert.False(logger.Contains(LogLevel.Warning, "playlist carries no catch-up metadata"), logger.Dump());
    }

    [Fact]
    public async Task DiscoverAsync_ReportsMissingM3UTuner()
    {
        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(tunerTypes: ["hdhomerun"]),
            (_, _, _) => Fetch(Playlist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Empty(result.Sources);
        Assert.Contains(result.Diagnostics, step => step.Contains("no M3U tuner", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_ReportsGuideNotAssignedToTuner()
    {
        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide(enableAllTuners: false, enabledTuners: ["other-tuner"])),
            (_, _, _) => Fetch(Playlist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Empty(result.Sources);
        Assert.Contains(result.Diagnostics, step => step.Contains("not enabled for this tuner", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_ReportsLocalFileGuide()
    {
        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide(path: "/var/lib/jellyfin/guide.xml")),
            (_, _, _) => Fetch(Playlist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Empty(result.Sources);
        Assert.Contains(result.Diagnostics, step => step.Contains("local file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_ReportsPlaylistFetchFailure()
    {
        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (_, _, _) => Task.FromException<string>(new HttpRequestException("denied", null, System.Net.HttpStatusCode.Forbidden)),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Empty(result.Sources);
        Assert.Contains(result.Diagnostics, step => step.Contains("could not be fetched (HTTP 403)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_ReportsPlaylistParseFailure()
    {
        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (_, _, _) => Fetch("not a playlist"),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Empty(result.Sources);
        Assert.Contains(result.Diagnostics, step => step.Contains("could not be parsed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_EmitsSourceEvenWhenNoChannelMatches()
    {
        // A read playlist with no indexed-channel matches must still become a source so the
        // settings page can map channels manually instead of dead-ending in "no sources".
        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (_, _, _) => Fetch(Playlist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        var source = Assert.Single(result.Sources);
        Assert.Empty(source.ChannelMappings);
        Assert.Contains(result.Diagnostics, step => step.Contains("Refresh guide", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_FallsBackToTunerChannelCache()
    {
        var externalId = ExternalId(TunerUrl, "http://live.test/rotated-address.m3u8");
        var channelId = Guid.NewGuid();
        var channels = new[] { new { ExternalId = externalId, Id = channelId } }
            .ToLookup(channel => channel.ExternalId, channel => channel.Id, StringComparer.OrdinalIgnoreCase);
        var cache = new Dictionary<string, string> { ["bbc.one"] = externalId };

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (_, _, _) => Fetch(Playlist),
            channels,
            _ => Task.FromResult<IReadOnlyDictionary<string, string>>(cache),
            NullLogger.Instance,
            CancellationToken.None);

        // The playlist stream URL no longer matches, but the tuner cache ties the tvg-id to
        // the external ID Jellyfin indexed, so the mapping still resolves.
        var source = Assert.Single(result.Sources);
        Assert.Single(source.ChannelMappings);
        Assert.Contains(result.Diagnostics, step => step.Contains("via tuner cache 1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_UsesFirstGuideAndReportsTheRest()
    {
        var options = Options(guide: Guide(path: "http://live.test/guide.xml"));
        options.ListingProviders =
        [
            Guide(path: "http://live.test/guide.xml"),
            Guide(path: "http://live.test/second-guide.xml")
        ];

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            options,
            (_, _, _) => Fetch(Playlist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        Assert.Contains(result.Diagnostics, step => step.Contains("using the first", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_RecordsCrossOriginArchiveOrigin()
    {
        var crossOriginPlaylist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="bbc.one" catchup="default" catchup-days="7" catchup-source="https://archive.example/archive.ts?utc={utc}&duration={duration}",BBC One
            http://live.example/bbc-one.m3u8
            """;

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (_, _, _) => Fetch(crossOriginPlaylist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        // The playlist is on http://live.example but the archive URLs live on
        // https://archive.example: the source records that origin so the strict reader
        // at refresh time does not reject every channel.
        var source = Assert.Single(result.Sources);
        Assert.Equal("https://archive.example", source.ArchiveOrigin);
        Assert.Contains(
            result.Diagnostics,
            step => step.Contains("records https://archive.example as its archive origin", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverAsync_LeavesSameOriginArchiveOriginUnset()
    {
        var sameOriginPlaylist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="bbc.one" catchup="default" catchup-days="7" catchup-source="http://live.test/archive.ts?utc={utc}&duration={duration}",BBC One
            http://live.example/bbc-one.m3u8
            """;

        var result = await LiveTvSourceDiscovery.DiscoverAsync(
            Options(guide: Guide()),
            (_, _, _) => Fetch(sameOriginPlaylist),
            NoChannels(),
            NoCache,
            NullLogger.Instance,
            CancellationToken.None);

        var source = Assert.Single(result.Sources);
        Assert.Null(source.ArchiveOrigin);
        Assert.DoesNotContain(result.Diagnostics, step => step.Contains("archive origin", StringComparison.Ordinal));
    }

    private static string ExternalId(string tunerUrl, string streamUrl)
    {
        return "m3u_" + tunerUrl.GetMD5().ToString("N", CultureInfo.InvariantCulture) +
            streamUrl.GetMD5().ToString("N", CultureInfo.InvariantCulture);
    }
}
