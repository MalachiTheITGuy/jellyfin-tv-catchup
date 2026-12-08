using Jellyfin.Plugin.TvCatchup.Sources;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

/// <summary>
/// Structural playlist parse used by auto-detect. These tests lock the detection parser to
/// the same header and EXTINF/stream-URL pairing rules the runtime parser applies, without
/// the catchup-metadata requirements that used to make discovery drop valid sources.
/// </summary>
public sealed class CatchupPlaylistEntriesTests
{
    [Fact]
    public void ReadEntries_ReturnsStreamUrlAndCatchupFlag()
    {
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\" catchup=\"default\" catchup-days=\"7\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n";

        var entries = CatchupPlaylist.ReadEntries(playlist);

        var entry = Assert.Single(entries);
        Assert.Equal("bbc.one", entry.Key);
        Assert.Equal("http://live.test/bbc-one.m3u8", entry.Value.StreamUrl);
        Assert.True(entry.Value.HasCatchup);
        Assert.False(entry.Value.HasTimeshift);
    }

    [Fact]
    public void ReadEntries_RecordsTimeshiftFlagForTimeshiftOnlyChannels()
    {
        // The strict reader accepts timeshift entries without a catchup attribute, so the
        // detection capability count must see them too (issue #12).
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\" timeshift=\"2\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n";

        var entry = Assert.Single(CatchupPlaylist.ReadEntries(playlist));

        Assert.False(entry.Value.HasCatchup);
        Assert.True(entry.Value.HasTimeshift);
    }

    [Fact]
    public void ReadEntries_KeepsEntriesWithoutCatchupMetadata()
    {
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"cctv5\",CCTV5\n" +
            "http://live.test/cctv5.ts\n";

        var entries = CatchupPlaylist.ReadEntries(playlist);

        var entry = Assert.Single(entries);
        Assert.False(entry.Value.HasCatchup);
    }

    [Fact]
    public void ReadEntries_SkipsEntriesWithoutTvgId()
    {
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1,BBC One\n" +
            "http://live.test/bbc-one.m3u8\n";

        var rejections = new List<string>();
        var entries = CatchupPlaylist.ReadEntries(playlist, rejections.Add);

        Assert.Empty(entries);
        Assert.Contains("missing-tvg-id", rejections);
    }

    [Fact]
    public void ReadEntries_DropsBothEntriesWithDuplicatedTvgId()
    {
        // Mirrors the runtime parser: a repeated tvg-id makes both occurrences unusable.
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\",BBC One duplicate\n" +
            "http://live.test/bbc-one-2.m3u8\n";

        var rejections = new List<string>();
        var entries = CatchupPlaylist.ReadEntries(playlist, rejections.Add);

        Assert.Empty(entries);
        Assert.Contains("duplicate-tvg-id", rejections);
    }

    [Fact]
    public void ReadEntries_ThrowsWithoutExtendedM3UHeader()
    {
        var playlist = "#EXTINF:-1 tvg-id=\"bbc.one\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n";

        Assert.Throws<InvalidDataException>(() => CatchupPlaylist.ReadEntries(playlist));
    }

    [Fact]
    public void ReadEntries_ThrowsWhenTrailingChannelHasNoStreamUrl()
    {
        var playlist = "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"bbc.one\",BBC One\n" +
            "http://live.test/bbc-one.m3u8\n" +
            "#EXTINF:-1 tvg-id=\"cctv5\",CCTV5\n";

        var failure = Assert.Throws<InvalidDataException>(() => CatchupPlaylist.ReadEntries(playlist));
        Assert.Contains("no complete channel list", failure.Message, StringComparison.OrdinalIgnoreCase);
    }
}
