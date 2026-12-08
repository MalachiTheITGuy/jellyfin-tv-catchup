using System.IO.Compression;
using System.Net;
using System.Text;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class CatchupHistoryTests : IDisposable
{
    private const string FirstHost = "first.example";
    private const string SecondHost = "second.example";
    private static readonly Guid FirstChannel = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid SecondChannel = Guid.Parse("11111111-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Midnight = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);

    private readonly string _directory = Directory.CreateTempSubdirectory("catchup-tests-").FullName;
    private readonly TestClock _clock = new(Midnight.AddHours(1));
    private readonly TestClientFactory _clients = new();

    [Fact]
    public async Task SharedTvgIdMapsToDistinctChannels()
    {
        SetSource(FirstHost, "First programme");
        SetSource(SecondHost, "Second programme");
        var configuration = Configuration(
            Source("first", FirstHost, FirstChannel),
            Source("second", SecondHost, SecondChannel));
        using var history = History();

        await history.RefreshAsync(configuration, CancellationToken.None);

        var programmes = history.GetProgrammes(configuration, new HashSet<Guid> { FirstChannel, SecondChannel },
            Midnight.AddMinutes(-5), Midnight.AddMinutes(5));
        Assert.Equal(2, programmes.Count);
        Assert.Collection(programmes,
            first =>
            {
                Assert.Equal(FirstChannel, first.ChannelId);
                Assert.Equal("First programme", first.Name);
                Assert.Equal(Midnight.AddMinutes(-1), first.Start);
                Assert.Equal(Midnight.AddMinutes(1), first.End);
            },
            second =>
            {
                Assert.Equal(SecondChannel, second.ChannelId);
                Assert.Equal("Second programme", second.Name);
            });
        Assert.NotEqual(programmes[0].Id, programmes[1].Id);
    }

    [Fact]
    public async Task FailedRefreshPreservesDataAndExpiredDataIsRemoved()
    {
        SetSource(FirstHost, "Last good programme");
        var configuration = Configuration(Source("first", FirstHost, FirstChannel));
        Guid id;
        using (var history = History())
        {
            await history.RefreshAsync(configuration, CancellationToken.None);
            id = Assert.Single(history.GetProgrammes(configuration, new HashSet<Guid> { FirstChannel },
                Midnight.AddMinutes(-5), Midnight.AddMinutes(5))).Id;
        }

        _clients.Responses[(FirstHost, "/guide.xml")] = "<tv><programme";
        using (var history = History())
        {
            await history.RefreshAsync(configuration, CancellationToken.None);
            Assert.Equal("Last good programme", history.GetProgramme(configuration, id)?.Name);

            _clock.Now = Midnight.AddDays(1);
            Assert.Null(history.GetProgramme(configuration, id));
            await history.RefreshAsync(configuration, CancellationToken.None);
        }

        using var reopened = History();
        _clock.Now = Midnight.AddHours(1);
        Assert.Null(reopened.GetProgramme(configuration, id));
    }

    [Fact]
    public async Task InvalidPlaylistDoesNotPreventAnotherSourceFromRefreshing()
    {
        SetSource(FirstHost, "Original first programme");
        SetSource(SecondHost, "Original second programme");
        var configuration = Configuration(
            Source("first", FirstHost, FirstChannel),
            Source("second", SecondHost, SecondChannel));
        using var history = History();

        await history.RefreshAsync(configuration, CancellationToken.None);
        var channelIds = new HashSet<Guid> { FirstChannel, SecondChannel };
        var original = history.GetProgrammes(configuration, channelIds, Midnight.AddMinutes(-5), Midnight.AddMinutes(5));

        _clients.Responses[(FirstHost, "/playlist.m3u")] = "#EXTM3U\n#EXTINF:-1 tvg-id=\"shared\", Incomplete";
        SetSource(SecondHost, "Updated second programme");

        await history.RefreshAsync(configuration, CancellationToken.None);

        Assert.Equal("Original first programme", history.GetProgramme(configuration, original[0].Id)?.Name);
        Assert.Equal("Updated second programme", history.GetProgramme(configuration, original[1].Id)?.Name);
    }

    [Theory]
    [InlineData("https://second.example/live.m3u8?quality=hd", "https://second.example/live.m3u8?quality=hd&")]
    [InlineData("/ch854/mono.m3u8", "https://first.example/ch854/mono.m3u8?")]
    public async Task TimeshiftUsesChannelUrlForArchive(string streamUrl, string expectedPrefix)
    {
        SetSource(FirstHost, "Archived programme");
        _clients.Responses[(FirstHost, "/playlist.m3u")] = $$"""
            #EXTM3U
            #EXTINF:0 tvg-id="shared" timeshift="7", Shared
            #EXTGRP:1. Poland
            {{streamUrl}}
            """;
        var source = Source("first", FirstHost, FirstChannel);
        source.ArchiveOrigin = "https://archive.example";
        var configuration = Configuration(source);
        using var history = History();

        await history.RefreshAsync(configuration, CancellationToken.None);

        var programme = Assert.Single(history.GetProgrammes(configuration, new HashSet<Guid> { FirstChannel },
            Midnight.AddMinutes(-5), Midnight.AddMinutes(5)));
        Assert.Equal(expectedPrefix + "utc={utc}&lutc={now}", programme.SourceTemplate);
    }

    [Theory]
    [InlineData("/guide.xml.gz", false)]
    [InlineData("/guide.xml", true)]
    public async Task ImportsGzipGuide(string path, bool contentEncoded)
    {
        SetSource(FirstHost, "Compressed programme");
        _clients.Responses[(FirstHost, path)] = _clients.Responses[(FirstHost, "/guide.xml")];
        _clients.CompressedGuide = (path, contentEncoded);
        var source = Source("first", FirstHost, FirstChannel);
        source.GuideUrl = $"https://{FirstHost}{path}?format=xml";
        var configuration = Configuration(source);
        using var history = History();

        await history.RefreshAsync(configuration, CancellationToken.None);

        var programme = Assert.Single(history.GetProgrammes(configuration, new HashSet<Guid> { FirstChannel },
            Midnight.AddMinutes(-5), Midnight.AddMinutes(5)));
        Assert.Equal("Compressed programme", programme.Name);
    }

    [Fact]
    public async Task WrongOriginAndAmbiguousMappingsDisablePlayback()
    {
        SetSource(FirstHost, "First programme", SecondHost);
        using var history = History();
        var firstSource = Source("first", FirstHost, FirstChannel);
        var configuration = Configuration(firstSource);

        await history.RefreshAsync(configuration, CancellationToken.None);
        Assert.Null(history.GetWindowStart(configuration));

        firstSource.ArchiveOrigin = $"https://{SecondHost}";
        await history.RefreshAsync(configuration, CancellationToken.None);
        Assert.Equal(Midnight.AddMinutes(-1), history.GetWindowStart(configuration));

        configuration.Sources = [firstSource, Source("second", SecondHost, FirstChannel)];
        Assert.Null(history.GetWindowStart(configuration));
    }

    [Fact]
    public async Task FutureAndExpiredProgrammesAreExcludedFromQueries()
    {
        SetSource(FirstHost, "Programme");
        var configuration = Configuration(Source("first", FirstHost, FirstChannel));
        using var history = History();

        _clock.Now = Midnight;
        await history.RefreshAsync(configuration, CancellationToken.None);
        Assert.Null(history.GetWindowStart(configuration));

        _clock.Now = Midnight.AddMinutes(1);
        Assert.Equal(Midnight.AddMinutes(-1), history.GetWindowStart(configuration));

        _clock.Now = Midnight.AddDays(1).AddMinutes(-1);
        Assert.Equal(Midnight.AddMinutes(-1), history.GetWindowStart(configuration));

        _clock.Now = _clock.Now.AddSeconds(1);
        Assert.Null(history.GetWindowStart(configuration));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private CatchupHistory History() =>
        new(new TestPaths(_directory), _clients, _clock, NullLogger<CatchupHistory>.Instance);

    private void SetSource(string host, string title, string? archiveHost = null)
    {
        _clients.Responses[(host, "/playlist.m3u")] = $$"""
            #EXTM3U
            #EXTINF:-1 tvg-id="shared" catchup="default" catchup-days="1" catchup-source="https://{{archiveHost ?? host}}/archive.ts?utc={utc}&duration={duration}", Shared
            https://{{host}}/live.m3u8
            """;
        _clients.Responses[(host, "/guide.xml")] = $$"""
            <!DOCTYPE tv SYSTEM "http://invalid.example/xmltv.dtd">
            <tv><programme channel="shared" start="20261128232900 -0030" stop="20261129000100 +0000">
            <title>{{title}}</title>
            </programme></tv>
            """;
    }

    private static CatchupConfiguration Configuration(params CatchupSourceConfiguration[] sources) =>
        new() { Sources = sources };

    private static CatchupSourceConfiguration Source(string id, string host, Guid channelId) =>
        new()
        {
            Id = id,
            PlaylistUrl = $"https://{host}/playlist.m3u",
            GuideUrl = $"https://{host}/guide.xml",
            ChannelMappings = [new() { TvgId = "shared", ChannelId = channelId }]
        };

    [Fact]
    public async Task RefreshWarnsWhenAConfiguredSourceIsUnreadable()
    {
        SetSource(FirstHost, "First programme");
        var source = Source("first", FirstHost, FirstChannel);
        source.ArchiveOrigin = $"https://{FirstHost}/has/a/path";
        var configuration = Configuration(source);
        var logger = new RecordingLogger<CatchupHistory>();
        using var history = new CatchupHistory(new TestPaths(_directory), _clients, _clock, logger);

        await history.RefreshAsync(configuration, CancellationToken.None);

        Assert.True(logger.Contains(LogLevel.Warning, "source \"first\""), logger.Dump());
        Assert.True(logger.Contains(LogLevel.Warning, "must be a bare origin"), logger.Dump());
        Assert.True(logger.Contains(LogLevel.Warning, "none of the 1 configured sources are readable"), logger.Dump());
    }

    [Fact]
    public async Task RefreshWarnsWhenThePlaylistRejectsEveryMappedChannel()
    {
        SetSource(FirstHost, "First programme");
        _clients.Responses[(FirstHost, "/playlist.m3u")] = """
            #EXTM3U
            #EXTINF:-1 tvg-id="shared", Shared
            https://first.example/live.m3u8
            """;
        var configuration = Configuration(Source("first", FirstHost, FirstChannel));
        var logger = new RecordingLogger<CatchupHistory>();
        using var history = new CatchupHistory(new TestPaths(_directory), _clients, _clock, logger);

        await history.RefreshAsync(configuration, CancellationToken.None);

        Assert.True(logger.Contains(LogLevel.Warning, "accepted 0 of 1 mapped channels"), logger.Dump());
        Assert.True(logger.Contains(LogLevel.Warning, "no-catchup-metadata=1"), logger.Dump());
        Assert.Empty(history.GetProgrammes(configuration, new HashSet<Guid> { FirstChannel }, DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
    }

    [Fact]
    public async Task RefreshWarnsWhenTheGuideMatchesNoMappedChannel()
    {
        SetSource(FirstHost, "First programme");
        _clients.Responses[(FirstHost, "/guide.xml")] = """
            <!DOCTYPE tv SYSTEM "http://invalid.example/xmltv.dtd">
            <tv><programme channel="something.else" start="20261128232900 -0030" stop="20261129000100 +0000">
            <title>Other channel</title>
            </programme></tv>
            """;
        var configuration = Configuration(Source("first", FirstHost, FirstChannel));
        var logger = new RecordingLogger<CatchupHistory>();
        using var history = new CatchupHistory(new TestPaths(_directory), _clients, _clock, logger);

        await history.RefreshAsync(configuration, CancellationToken.None);

        Assert.True(logger.Contains(LogLevel.Warning, "the guide matched 0 of 1 mapped channels"), logger.Dump());
        Assert.True(logger.Contains(LogLevel.Warning, "something.else"), logger.Dump());
        Assert.Empty(history.GetProgrammes(configuration, new HashSet<Guid> { FirstChannel }, DateTimeOffset.MinValue, DateTimeOffset.MaxValue));
    }

    [Fact]
    public async Task RefreshLogsAPerSourceSummaryWithCounts()
    {
        SetSource(FirstHost, "First programme");
        var configuration = Configuration(Source("first", FirstHost, FirstChannel));
        var logger = new RecordingLogger<CatchupHistory>();
        using var history = new CatchupHistory(new TestPaths(_directory), _clients, _clock, logger);

        await history.RefreshAsync(configuration, CancellationToken.None);

        Assert.True(logger.Contains(LogLevel.Information, "1 mapped channels"), logger.Dump());
        Assert.True(logger.Contains(LogLevel.Information, "1 guide programmes"), logger.Dump());
        Assert.True(logger.Contains(LogLevel.Information, "1 snapshot programmes"), logger.Dump());
    }
}
