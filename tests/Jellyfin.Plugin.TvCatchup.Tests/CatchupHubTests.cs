using Jellyfin.Plugin.TvCatchup.Sources;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class CatchupHubTests
{
    private static readonly Guid ChannelA = Guid.Parse("22222222-0000-0000-0000-000000000001");
    private static readonly Guid ChannelB = Guid.Parse("22222222-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Base = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SelectOrdersNewestFirst()
    {
        var oldest = Programme("Older", Base.AddHours(1), ChannelA);
        var newest = Programme("Newer", Base.AddHours(5), ChannelB);
        var middle = Programme("Middle", Base.AddHours(3), ChannelA);

        var page = CatchupHub.Select([oldest, newest, middle], ChannelName, NoState, null, null, null, 0, 200, true, true);

        Assert.Equal([newest.Id, middle.Id, oldest.Id], page.Items.Select(item => item.Id));
        Assert.Equal(3, page.TotalCount);
        Assert.All(page.Items, item => Assert.Null(item.RecordingState));
    }

    [Fact]
    public void SelectFiltersSearchCaseInsensitively()
    {
        var evening = Programme("Evening News", Base.AddHours(2), ChannelA);
        var morning = Programme("Morning Report", Base.AddHours(6), ChannelB);

        var page = CatchupHub.Select([evening, morning], ChannelName, NoState, null, null, "EVENING news", 0, 200, true, true);

        Assert.Equal(evening.Id, Assert.Single(page.Items).Id);
        Assert.Equal(1, page.TotalCount);
    }

    [Fact]
    public void SelectPaginatesAndReportsTotal()
    {
        var programmes = Enumerable.Range(0, 5)
            .Select(index => Programme($"Programme {index}", Base.AddHours(index), ChannelA))
            .ToArray();

        var page = CatchupHub.Select(programmes, ChannelName, NoState, null, null, null, 1, 2, true, true);

        Assert.Equal(2, page.Items.Count);
        Assert.Equal(5, page.TotalCount);
        Assert.Equal([programmes[3].Id, programmes[2].Id], page.Items.Select(item => item.Id));
    }

    [Fact]
    public void SelectAppliesStartAndEndRange()
    {
        var inside = Programme("Inside", Base.AddHours(10), ChannelA);
        var before = Programme("Before", Base.AddHours(1), ChannelA);

        var page = CatchupHub.Select([inside, before], ChannelName, NoState,
            Base.AddHours(5), Base.AddHours(20), null, 0, 200, true, true);

        Assert.Equal(inside.Id, Assert.Single(page.Items).Id);
    }

    [Fact]
    public void SelectProjectsChannelStateAndFlags()
    {
        var programme = Programme("Hub programme", Base.AddHours(3), ChannelB);

        var page = CatchupHub.Select([programme], id => id == ChannelB ? "Channel B" : "Channel A",
            _ => "Completed", null, null, null, 0, 200, canCatchup: false, canRecord: true);

        var item = Assert.Single(page.Items);
        Assert.Equal("Channel B", item.ChannelName);
        Assert.Equal("Completed", item.RecordingState);
        Assert.False(item.CanCatchup);
        Assert.True(item.CanRecordFromArchive);
        Assert.Equal("Hub programme", item.Name);
    }

    [Fact]
    public void SelectEmptyInputReturnsEmptyPage()
    {
        var page = CatchupHub.Select([], ChannelName, NoState, null, null, null, 0, 200, true, true);

        Assert.Empty(page.Items);
        Assert.Equal(0, page.TotalCount);
    }

    private static CatchupProgramme Programme(string name, DateTimeOffset start, Guid channel) =>
        new(Guid.NewGuid(), channel, name, $"About {name}", start, start.AddHours(1), "http://host/{tvgId}", 1);

    private static string ChannelName(Guid id) => id == ChannelB ? "Channel B" : "Channel A";

    private static string? NoState(Guid programmeId) => null;
}
