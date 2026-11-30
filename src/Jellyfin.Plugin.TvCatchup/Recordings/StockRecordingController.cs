#if !NATIVE_DVR
using System.Text.Json.Serialization;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

[ApiController]
[Authorize]
[Authorize(Policy = Policies.LiveTvAccess)]
[Authorize(Policy = Policies.LiveTvManagement)]
[Route("Catchup/Recordings")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class StockRecordingController(CatchupHistory history, StockRecordingJobs jobs,
    IUserManager users, ILibraryManager library) : ControllerBase
{
    [HttpPost("{id:guid}")]
    public ActionResult<RecordingState> Start(Guid id)
    {
        if (Plugin.Instance is not { } plugin
            || history.GetProgramme(plugin.Configuration, id) is not { } programme
            || programme.End <= programme.Start || programme.End - programme.Start > TimeSpan.FromHours(6)
            || UserChannel(programme.ChannelId) is not { } channel)
        {
            return NotFound();
        }

        var job = jobs.Start(programme, channel.Name);
        return Accepted(new RecordingState(job.State, job.Progress));
    }

    [HttpGet("{id:guid}")]
    public ActionResult<RecordingState> Status(Guid id)
    {
        return FindVisibleJob(id) is { } job ? new RecordingState(job.State, job.Progress) : NotFound();
    }

    [HttpDelete("{id:guid}")]
    public IActionResult Cancel(Guid id)
    {
        if (FindVisibleJob(id) is null)
        {
            return NotFound();
        }

        jobs.Cancel(id);
        return NoContent();
    }

    private StockRecordingJobs.StockJob? FindVisibleJob(Guid id) => jobs.Find(id) is { } job
        && UserChannel(job.ChannelId) is not null ? job : null;

    private LiveTvChannel? UserChannel(Guid id) =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
        && users.GetUserById(userId) is { } user
        && !user.HasPermission(PermissionKind.IsDisabled)
            ? library.GetItemById<LiveTvChannel>(id, user) : null;

    public sealed record RecordingState(
        [property: JsonPropertyName("State")] string State, [property: JsonPropertyName("Progress")] int Progress);
}
#endif
