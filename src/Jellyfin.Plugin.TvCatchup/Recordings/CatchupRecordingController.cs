#if NATIVE_DVR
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
public sealed class CatchupRecordingController(
    CatchupHistory history,
    ILibraryManager library,
    IUserManager users,
    IEnumerable<ILiveTvService> services) : ControllerBase
{
    [HttpPost("{id:guid}")]
    public ActionResult<ArchiveTimerStatus> StartRecording(Guid id)
    {
        if (FindProgramme(id) is not { } programme
            || programme.End - programme.Start <= TimeSpan.Zero
            || programme.End - programme.Start > TimeSpan.FromHours(6)
            || GetUserChannel(programme.ChannelId) is not { } channel
            || services.FirstOrDefault(service => service is IArchiveDvr) is not IArchiveDvr dvr)
        {
            return NotFound();
        }

        var state = dvr.CreateArchiveTimer(new TimerInfo
        {
            Archive = new ArchiveRecording(CatchupRecordingProvider.ProviderKey, id),
            ChannelId = channel.ExternalId,
            ArchiveChannelName = channel.Name,
            Name = programme.Name,
            Overview = programme.Overview ?? string.Empty,
            StartDate = programme.Start.UtcDateTime,
            EndDate = programme.End.UtcDateTime,
            OriginalAirDate = programme.Start.UtcDateTime
        });
        return Accepted(new ArchiveTimerStatus(state.TimerId, state.Status.ToString(), state.Progress));
    }

    [HttpGet("{id:guid}")]
    public ActionResult<ArchiveTimerStatus> GetRecording(Guid id)
    {
        if (services.OfType<IArchiveDvr>().FirstOrDefault() is not { } dvr
            || dvr.GetArchiveTimer(new ArchiveRecording(CatchupRecordingProvider.ProviderKey, id)) is not { } state
            || GetUserChannel(state.ChannelId) is null)
        {
            return NotFound();
        }

        return new ArchiveTimerStatus(state.TimerId, state.Status.ToString(), state.Progress);
    }

    private CatchupProgramme? FindProgramme(Guid id) => Plugin.Instance is { } plugin
        ? history.GetProgramme(plugin.Configuration, id)
        : null;

    private LiveTvChannel? GetUserChannel(Guid channelId) =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId)
        && users.GetUserById(userId) is { } user
        && !user.HasPermission(PermissionKind.IsDisabled)
            ? library.GetItemById<LiveTvChannel>(channelId, user)
            : null;

    public sealed record ArchiveTimerStatus(
        [property: JsonPropertyName("TimerId")] string TimerId,
        [property: JsonPropertyName("State")] string State,
        [property: JsonPropertyName("Progress")] int Progress);
}
#endif
