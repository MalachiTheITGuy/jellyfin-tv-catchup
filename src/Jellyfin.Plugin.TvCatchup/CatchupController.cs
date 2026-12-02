using System.Text.Json.Serialization;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.TvCatchup.Playback;
using Jellyfin.Plugin.TvCatchup.Recordings;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.TvCatchup;

[ApiController]
[Route("Catchup")]
[Authorize]
[Authorize(Policy = Policies.LiveTvAccess)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CatchupController(
    CatchupHistory history,
    CatchupUrlResolver urls,
    ArchivePlayback playback,
    IUserManager users,
    ILibraryManager library,
    INetworkManager network,
    IProgrammeRecordingState recordingState) : ControllerBase
{
    private const long MaxDurationSeconds = 6 * 60 * 60;
    private static readonly CatchupConfiguration EmptyConfiguration = new();

    private static CatchupConfiguration Configuration => Plugin.Instance?.Configuration ?? EmptyConfiguration;

    // This is the authenticated user claim in Jellyfin 12.4.
    private Guid UserId => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    [HttpGet("Window")]
    public ActionResult<GuideWindow> GetWindow()
    {
        var user = users.GetUserById(UserId);
        if (user is null)
        {
            return Forbid();
        }

        if (!CanPlayArchive(user) && !CanRecordArchive(user))
        {
            return new GuideWindow(null);
        }

        var configuration = Configuration;
        var ids = history.GetEffectiveConfiguration(configuration).Sources.SelectMany(source => source.ChannelMappings)
            .Select(mapping => mapping.ChannelId)
            .Distinct()
            .Where(id => library.GetItemById<LiveTvChannel>(id, user) is not null)
            .ToHashSet();
        return new GuideWindow(history.GetWindowStart(configuration, ids));
    }

    [HttpGet("Guide")]
    public ActionResult<GuideResult> GetGuide(string channelIds, DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start || !TryParseChannels(channelIds, out var ids))
        {
            return BadRequest();
        }

        var user = users.GetUserById(UserId);
        if (user is null)
        {
            return Forbid();
        }

        if (!CanPlayArchive(user) && !CanRecordArchive(user))
        {
            return new GuideResult([], null);
        }

        ids.RemoveWhere(id => library.GetItemById<LiveTvChannel>(id, user) is null);
        var configuration = Configuration;
        var items = history.GetProgrammes(configuration, ids, start, end)
            .Where(HasSupportedDuration)
            .Select(programme =>
            new GuideProgramme(programme.Id, programme.ChannelId, programme.Name, programme.Overview,
                programme.Start, programme.End, CanPlayArchive(user),
                CanRecordArchive(user))).ToArray();
        return new GuideResult(items, history.GetWindowStart(configuration, ids));
    }

    [HttpGet("Hub")]
    public ActionResult<HubPage> GetHub(string? channelIds, DateTimeOffset? start, DateTimeOffset? end,
        string? search, int offset = 0, int limit = CatchupHub.DefaultLimit)
    {
        if (offset < 0 || limit is < 1 or > CatchupHub.MaxLimit
            || (start is not null && end is not null && end <= start))
        {
            return BadRequest();
        }

        HashSet<Guid>? requested = null;
        if (channelIds is not null)
        {
            if (!TryParseChannels(channelIds, out var parsed))
            {
                return BadRequest();
            }

            requested = parsed;
        }

        var user = users.GetUserById(UserId);
        if (user is null)
        {
            return Forbid();
        }

        if (!CanPlayArchive(user) && !CanRecordArchive(user))
        {
            return new HubPage([], 0);
        }

        IEnumerable<Guid> mapped = history.GetEffectiveConfiguration(Configuration).Sources
            .SelectMany(source => source.ChannelMappings)
            .Select(mapping => mapping.ChannelId)
            .Distinct();
        if (requested is not null)
        {
            mapped = mapped.Where(requested.Contains);
        }

        var names = new Dictionary<Guid, string>();
        foreach (var id in mapped)
        {
            if (library.GetItemById<LiveTvChannel>(id, user) is { } channel)
            {
                names[id] = channel.Name;
            }
        }

        var programmes = history.GetProgrammes(Configuration, names.Keys.ToHashSet(),
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue)
            .Where(HasSupportedDuration)
            .ToArray();
        return CatchupHub.Select(programmes, id => names[id], recordingState.GetState,
            start, end, search, offset, limit, CanPlayArchive(user), CanRecordArchive(user));
    }

    [HttpPost("Playback/{id:guid}")]
    public ActionResult<PlaybackResult> StartPlayback(Guid id)
    {
        var userId = UserId;
        if (userId == Guid.Empty)
        {
            return Forbid();
        }

        var programme = FindPlayable(id, userId);
        if (programme is null || !HasSupportedDuration(programme))
        {
            return NotFound();
        }

        var source = urls.Resolve(programme.SourceTemplate, programme.CatchupDays, programme.Start, programme.End);
        var duration = GetDuration(programme);
        if (source is null)
        {
            return NotFound();
        }

        var token = playback.Start(userId, programme, source, duration);
        return token is null
            ? StatusCode(StatusCodes.Status503ServiceUnavailable)
            : new PlaybackResult($"Catchup/Media/{token}/index.m3u8", token, duration);
    }

    [HttpDelete("Playback/{token:length(64)}")]
    public async Task<IActionResult> StopPlayback(string token)
    {
        await playback.RevokeAsync(token, UserId).ConfigureAwait(false);
        return NoContent();
    }

    [HttpGet("Media/{token:length(64)}/{name}")]
    public async Task<IActionResult> GetMedia(string token, string name, CancellationToken cancellationToken)
    {
        var grant = playback.Find(token);
        if (grant is null || grant.UserId != UserId || !CanReadMedia(grant))
        {
            return NotFound();
        }

        if (grant.Hls is { } hls)
        {
            playback.MarkRead(grant);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, grant.Revoked.Token);
            await hls.WriteAsync(name, HttpContext, linked.Token).ConfigureAwait(false);
            return new EmptyResult();
        }

        if (!ArchivePlayback.IsMediaFile(name))
        {
            return NotFound();
        }

        playback.MarkRead(grant);
        var path = await playback.WaitForFileAsync(grant, name, cancellationToken).ConfigureAwait(false);
        if (path is null || playback.Find(token) is null || !CanReadMedia(grant))
        {
            return NotFound();
        }

        try
        {
            if (name == "index.m3u8" && Request.Query["ApiKey"] is { Count: 1 } keys)
            {
                var lines = await System.IO.File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (ArchivePlayback.IsMediaFile(lines[i]) && lines[i] != "index.m3u8")
                    {
                        lines[i] = QueryHelpers.AddQueryString(lines[i], "ApiKey", keys.ToString());
                    }
                }

                return Content(string.Join('\n', lines) + "\n", "application/vnd.apple.mpegurl");
            }

            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return File(stream, name == "index.m3u8" ? "application/vnd.apple.mpegurl" : "video/mp2t");
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (DirectoryNotFoundException)
        {
            return NotFound();
        }
    }

    private bool CanReadMedia(ArchivePlayback.Grant grant) =>
        FindPlayable(grant.Programme.Id, grant.UserId) is { } current
        && current.ChannelId == grant.Programme.ChannelId
        && current.Start == grant.Programme.Start
        && current.End == grant.Programme.End
        && current.SourceTemplate == grant.Programme.SourceTemplate;

    private static long GetDuration(CatchupProgramme programme) =>
        programme.End.ToUnixTimeSeconds() - programme.Start.ToUnixTimeSeconds();

    private static bool HasSupportedDuration(CatchupProgramme programme) =>
        GetDuration(programme) is > 0 and <= MaxDurationSeconds;

    private CatchupProgramme? FindPlayable(Guid id, Guid userId)
    {
        var user = users.GetUserById(userId);
        if (user is null || user.HasPermission(PermissionKind.IsDisabled)
            || !user.HasPermission(PermissionKind.EnableLiveTvAccess) || !CanPlayArchive(user))
        {
            return null;
        }

        if ((!user.HasPermission(PermissionKind.EnableRemoteAccess)
                && !network.IsInLocalNetwork(HttpContext.GetNormalizedRemoteIP()))
            || (!user.HasPermission(PermissionKind.IsAdministrator) && !user.IsParentalScheduleAllowed()))
        {
            return null;
        }

        var programme = history.GetProgramme(Configuration, id);
        return programme is not null && library.GetItemById<LiveTvChannel>(programme.ChannelId, user) is not null
            ? programme : null;
    }

    private static bool CanRecordArchive(User user) => user.HasPermission(PermissionKind.EnableLiveTvManagement);

    private static bool CanPlayArchive(User user) =>
        user.HasPermission(PermissionKind.EnableMediaPlayback)
        && user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding)
        && user.HasPermission(PermissionKind.EnableAudioPlaybackTranscoding);

    private static bool TryParseChannels(string value, out HashSet<Guid> channels)
    {
        channels = [];
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (channels.Count == 200 || !Guid.TryParse(part, out var id) || id == Guid.Empty)
            {
                return false;
            }

            channels.Add(id);
        }

        return channels.Count > 0;
    }

    public sealed record GuideWindow([property: JsonPropertyName("StartDate")] DateTimeOffset? StartDate);

    public sealed record GuideResult(
        [property: JsonPropertyName("Items")] IReadOnlyList<GuideProgramme> Items,
        [property: JsonPropertyName("StartDate")] DateTimeOffset? StartDate);

    public sealed record GuideProgramme(
        [property: JsonPropertyName("Id")] Guid Id,
        [property: JsonPropertyName("ChannelId")] Guid ChannelId,
        [property: JsonPropertyName("Name")] string Name,
        [property: JsonPropertyName("Overview")] string? Overview,
        [property: JsonPropertyName("StartDate")] DateTimeOffset StartDate,
        [property: JsonPropertyName("EndDate")] DateTimeOffset EndDate,
        [property: JsonPropertyName("CanCatchup")] bool CanCatchup,
        [property: JsonPropertyName("CanRecordFromArchive")] bool CanRecordFromArchive)
    {
        [JsonPropertyName("Type")]
        public string Type => "Program";
    }

    public sealed record PlaybackResult(
        [property: JsonPropertyName("Url")] string Url,
        [property: JsonPropertyName("Token")] string Token,
        [property: JsonPropertyName("DurationSeconds")] long DurationSeconds);
}
