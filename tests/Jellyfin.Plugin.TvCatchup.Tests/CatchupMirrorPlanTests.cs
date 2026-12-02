using System.Xml.Serialization;
using Jellyfin.Plugin.TvCatchup.Recordings;
using Jellyfin.Plugin.TvCatchup.Sources;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class CatchupMirrorPlanTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    private static CatchupProgramme Programme() =>
        new(Guid.NewGuid(), Guid.NewGuid(), "Programme", "Plot", Start, Start.AddHours(1),
            "http://127.0.0.1:8097/archive.ts?utc={utc}&duration={duration}", 1);

    private static MirrorFolder Folder(CatchupProgramme programme, bool video, bool strm) =>
        new(programme.Id, $"/recordings/Archive {programme.Start:yyyy-MM-dd HH-mm-ss 'UTC'} {programme.Id:N}",
            video, strm);

    [Fact]
    public void CreatesFolderForEveryLiveProgramme()
    {
        var programme = Programme();

        var plan = CatchupMirrorPlan.Plan([programme], []);

        Assert.Equal([programme], plan.Create);
        Assert.Empty(plan.Expire);
        Assert.Empty(plan.DropStrm);
    }

    [Fact]
    public void RechecksMirroredStreamWhileProgrammeIsLive()
    {
        // The folder is queued so the service can verify its URL still matches the configured
        // source; a stale entry from an edited configuration is rewritten in place.
        var programme = Programme();
        var folder = Folder(programme, video: false, strm: true);

        var plan = CatchupMirrorPlan.Plan([programme], [folder]);

        Assert.Equal([programme], plan.Create);
        Assert.Empty(plan.Expire);
        Assert.Empty(plan.DropStrm);
    }

    [Fact]
    public void RepairsFolderWithoutStreamOrVideo()
    {
        var programme = Programme();

        var plan = CatchupMirrorPlan.Plan([programme], [Folder(programme, video: false, strm: false)]);

        Assert.Equal([programme], plan.Create);
    }

    [Fact]
    public void ExpiresStreamPastTheCatchupWindow()
    {
        var programme = Programme();
        var folder = Folder(programme, video: false, strm: true);

        var plan = CatchupMirrorPlan.Plan([], [folder]);

        Assert.Empty(plan.Create);
        Assert.Equal([folder.Directory], plan.Expire);
        Assert.Empty(plan.DropStrm);
    }

    [Fact]
    public void NeverExpiresRetainedRecording()
    {
        var programme = Programme();
        var retained = Folder(programme, video: true, strm: false);

        var plan = CatchupMirrorPlan.Plan([], [retained]);

        Assert.Empty(plan.Expire);
        Assert.Empty(plan.DropStrm);
    }

    [Fact]
    public void DropsStrmBesideRetainedRecordingWithoutExpiringFolder()
    {
        var programme = Programme();
        var both = Folder(programme, video: true, strm: true);

        var plan = CatchupMirrorPlan.Plan([], [both]);

        Assert.Empty(plan.Expire);
        Assert.Equal([both.Directory], plan.DropStrm);
    }

    [Fact]
    public void NeverRecreatesFolderBesideRetainedRecording()
    {
        var programme = Programme();
        var retained = Folder(programme, video: true, strm: false);

        var plan = CatchupMirrorPlan.Plan([programme], [retained]);

        Assert.Empty(plan.Create);
        Assert.Empty(plan.Expire);
        Assert.Empty(plan.DropStrm);
    }

    [Fact]
    public void AutoMirrorDefaultsToEnabled()
    {
        using var input = new StringReader("<CatchupConfiguration></CatchupConfiguration>");
        var configuration = Assert.IsType<CatchupConfiguration>(
            new XmlSerializer(typeof(CatchupConfiguration)).Deserialize(input));

        Assert.True(configuration.AutoMirror);
    }

    [Fact]
    public void ArchiveFolderNameRoundTrips()
    {
        var programme = Programme();
        var name = ArchivePaths.FolderName(programme);

        Assert.StartsWith("Archive ", name, StringComparison.Ordinal);
        Assert.True(ArchivePaths.TryParse(Path.Combine("/recordings", name), out var parsed));
        Assert.Equal(programme.Id, parsed);
    }

    [Fact]
    public void ArchiveFolderNameRejectsForeignFolders()
    {
        Assert.False(ArchivePaths.TryParse("/recordings/.catchup-staging", out _));
        Assert.False(ArchivePaths.TryParse("/recordings/Archive not-a-guid", out _));
    }
}
