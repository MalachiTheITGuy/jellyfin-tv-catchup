using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Playback;

public sealed partial class ArchivePlayback(
    IApplicationPaths paths,
    IMediaEncoder encoder,
    IHttpClientFactory clients,
    TimeProvider clock,
    ILogger<ArchivePlayback> logger) : BackgroundService
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstRequestTimeout = TimeSpan.FromSeconds(45);
    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots = new(4, 4);
    private readonly string _root = Path.Combine(paths.TempDirectory, "iptv-catchup-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _shutdown = new();

    public string? Start(Guid userId, CatchupProgramme programme, Uri source, long durationSeconds)
    {
        if (_shutdown.IsCancellationRequested || !_slots.Wait(0))
        {
            return null;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var directory = Path.Combine(_root, token);
        var archiveExpiry = programme.Start.AddDays(programme.CatchupDays);
        var now = clock.GetUtcNow();
        var playbackExpiry = now.AddSeconds(durationSeconds).AddMinutes(10);
        var expiry = archiveExpiry < playbackExpiry ? archiveExpiry : playbackExpiry;
        var grant = new Grant(userId, programme, expiry, directory, now + FirstRequestTimeout);
        _grants[token] = grant;
        grant.Work = PrepareAsync(token, grant, source, durationSeconds);
        return token;
    }

    public Grant? Find(string token)
    {
        var now = clock.GetUtcNow();
        if (!_grants.TryGetValue(token, out var grant) || IsExpired(grant, now))
        {
            return null;
        }

        return grant;
    }

    public void MarkRead(Grant grant) => grant.SetIdleDeadline(clock.GetUtcNow() + IdleTimeout);

    private static bool IsExpired(Grant grant, DateTimeOffset now) =>
        grant.Revoked.IsCancellationRequested || now >= grant.Expires || now.UtcTicks >= grant.IdleDeadlineTicks;

    public async Task RevokeAsync(string token, Guid userId)
    {
        if (_grants.TryGetValue(token, out var grant) && grant.UserId == userId)
        {
            await grant.Revoked.CancelAsync().ConfigureAwait(false);
            await grant.Work.ConfigureAwait(false);
            RemoveGrant(token, grant);
        }
    }

    public static bool IsMediaFile(string name) => name == "index.m3u8" || SegmentName().IsMatch(name);

    public async Task<string?> WaitForFileAsync(Grant grant, string name, CancellationToken cancellationToken)
    {
        var path = Path.Combine(grant.Directory, name);
        var watch = Stopwatch.StartNew();
        while (!IsExpired(grant, clock.GetUtcNow()) && watch.Elapsed < StartupTimeout)
        {
            if (File.Exists(path))
            {
                return path;
            }

            if (grant.Work.IsCompleted)
            {
                return File.Exists(path) ? path : null;
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                foreach (var (token, grant) in _grants)
                {
                    if (IsExpired(grant, clock.GetUtcNow()))
                    {
                        await grant.Revoked.CancelAsync().ConfigureAwait(false);
                        if (grant.Work.IsCompleted)
                        {
                            RemoveGrant(token, grant);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(_grants.Values.Select(grant => grant.Work)).ConfigureAwait(false);
            DeleteDirectory(_root);
        }
    }

    private void RemoveGrant(string token, Grant grant)
    {
        if (_grants.TryRemove(token, out _))
        {
            DeleteDirectory(grant.Directory);
            _slots.Release();
        }
    }

    private async Task PrepareAsync(string key, Grant grant, Uri source, long durationSeconds)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, grant.Revoked.Token);
        var remaining = grant.Expires - clock.GetUtcNow();
        var token = deadline.Token;
        var prepared = false;
        try
        {
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            deadline.CancelAfter(remaining);
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(grant.Directory);
            }
            else
            {
                Directory.CreateDirectory(grant.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite
                    | UnixFileMode.UserExecute);
            }
            using var client = clients.CreateClient(CatchupHistory.HttpClientName);
            if (HlsArchive.IsPlaylist(source))
            {
                var transport = Path.Combine(grant.Directory, "source.ts");
                try
                {
                    var offset = await HlsArchive.DownloadAsync(client, source, grant.Programme.Start,
                        grant.Programme.End, transport, token).ConfigureAwait(false);
                    await using var input = File.OpenRead(transport);
                    await EncodeAsync(grant.Directory, durationSeconds, input, token, offset).ConfigureAwait(false);
                }
                finally
                {
                    File.Delete(transport);
                }
            }
            else
            {
                using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                await EncodeAsync(grant.Directory, durationSeconds, input, token).ConfigureAwait(false);
            }

            prepared = File.Exists(Path.Combine(grant.Directory, "index.m3u8"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (HlsArchiveException exception)
        {
            logger.LogWarning("Catch-up preparation failed for {ProgrammeId} (HLS): {Reason}",
                grant.Programme.Id, exception.Message);
        }
        catch (Exception exception)
        {
            // Exception details can contain the IPTV URL or provider credentials.
            logger.LogWarning("Catch-up preparation failed for {ProgrammeId} ({ErrorType})",
                grant.Programme.Id, exception.GetType().Name);
        }
        finally
        {
            if (!prepared)
            {
                RemoveGrant(key, grant);
            }
        }
    }

    private async Task EncodeAsync(string directory, long durationSeconds, Stream input, CancellationToken token, TimeSpan offset = default)
    {
        var start = new ProcessStartInfo(encoder.EncoderPath)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true
        };

        // Limit the encoded size with a bitrate budget that decreases for long programmes.
        const long audioBitrate = 96000;
        var videoBitrate = Math.Min(3_000_000, 6_000_000_000 / durationSeconds - audioBitrate);
        // FFmpeg receives MPEG-TS on stdin. Only the media output uses local files.
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "pipe",
            "-f", "mpegts", "-i", "pipe:0", "-ss", offset.TotalSeconds.ToString(CultureInfo.InvariantCulture),
            "-t", durationSeconds.ToString(CultureInfo.InvariantCulture),
            "-map", "0:v:0", "-map", "0:a:0?", "-c:v", "libx264", "-preset", "veryfast",
            "-pix_fmt", "yuv420p", "-threads", "2",
            "-vf", "scale=w='min(1920,iw)':h='min(1080,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2",
            "-maxrate", videoBitrate.ToString(CultureInfo.InvariantCulture),
            "-bufsize", (videoBitrate * 2).ToString(CultureInfo.InvariantCulture),
            "-force_key_frames", "expr:gte(t,n_forced*2)",
            "-c:a", "aac", "-b:a", audioBitrate.ToString(CultureInfo.InvariantCulture),
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "event",
            "-hls_flags", "independent_segments+temp_file", "-hls_segment_filename",
            "segment-%06d.ts", "index.m3u8"
        ];

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new IOException("Cannot start FFmpeg.");
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            using var copyCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var copy = CopyInputAsync(input, process.StandardInput.BaseStream, copyCancellation.Token);
            var exit = process.WaitForExitAsync(token);
            await Task.WhenAny(copy, exit).ConfigureAwait(false);
            if (exit.IsCompleted)
            {
                await copyCancellation.CancelAsync().ConfigureAwait(false);
            }

            await copy.ConfigureAwait(false);
            await exit.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                throw new IOException("FFmpeg failed to prepare the archive.");
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await drain.ConfigureAwait(false);
        }
    }

    private static async Task CopyInputAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        try
        {
            var buffer = new byte[64 * 1024];
            int bytesRead;
            while ((bytesRead = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                try
                {
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // FFmpeg can close stdin after it encodes the requested duration.
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            await output.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            logger.LogWarning("Cannot remove a temporary catch-up directory");
        }
        catch (UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot remove a temporary catch-up directory");
        }
    }

    [GeneratedRegex(@"\Asegment-[0-9]{6}\.ts\z", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentName();

    public sealed class Grant(Guid userId, CatchupProgramme programme, DateTimeOffset expires,
        string directory, DateTimeOffset firstRequestDeadline)
    {
        private long _idleDeadlineTicks = firstRequestDeadline.UtcTicks;

        public Guid UserId { get; } = userId;

        public CatchupProgramme Programme { get; } = programme;

        public DateTimeOffset Expires { get; } = expires;

        public string Directory { get; } = directory;

        internal long IdleDeadlineTicks => Interlocked.Read(ref _idleDeadlineTicks);

        internal CancellationTokenSource Revoked { get; } = new();

        internal Task Work { get; set; } = Task.CompletedTask;

        internal void SetIdleDeadline(DateTimeOffset deadline) =>
            Interlocked.Exchange(ref _idleDeadlineTicks, deadline.UtcTicks);
    }
}
