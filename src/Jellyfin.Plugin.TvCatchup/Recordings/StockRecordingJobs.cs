#if !NATIVE_DVR
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Jellyfin.Plugin.TvCatchup.Sources;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Recordings;

public sealed class StockRecordingJobs(
    IServerApplicationHost host,
    IConfigurationManager configuration,
    CatchupHistory history,
    CatchupUrlResolver resolver,
    IHttpClientFactory clients,
    IMediaEncoder encoder,
    IRecordingsManager recordings,
    ILibraryManager library,
    ILibraryMonitor monitor,
    ILogger<StockRecordingJobs> logger) : BackgroundService, IProgrammeRecordingState
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _activeCancellation;
    private Guid? _activeId;
    private string JobsPath => Path.Combine(configuration.CommonApplicationPaths.DataPath, "iptv-catchup", "recordings");

    public string? GetState(Guid programmeId) => Find(programmeId)?.State;

    public StockJob Start(CatchupProgramme programme, string channelName)
    {
        lock (_gate)
        {
            var existing = Read(programme.Id);
            if (existing is { State: "New" or "InProgress" or "Completed" })
            {
                return existing;
            }

            var options = configuration.GetConfiguration<LiveTvOptions>("livetv");
            var root = string.IsNullOrWhiteSpace(options.RecordingPath)
                ? Path.Combine(configuration.CommonApplicationPaths.DataPath, "livetv", "recordings")
                : options.RecordingPath;
            var time = programme.Start.ToString("yyyy-MM-dd HH-mm-ss 'UTC'", CultureInfo.InvariantCulture);
            var path = Path.Combine(root, $"Archive {time} {programme.Id:N}");
            var job = new StockJob(programme.Id, programme.ChannelId, programme.Name, programme.Overview, channelName,
                programme.Start, programme.End, path, "New", 0);
            Save(job);
            return job;
        }
    }

    public StockJob? Find(Guid id)
    {
        lock (_gate)
        {
            return Read(id);
        }
    }

    public void Cancel(Guid id)
    {
        lock (_gate)
        {
            if (Read(id) is { State: "New" or "InProgress" } job)
            {
                Save(job with { State = "Cancelled", Progress = 0 });
                if (_activeId == id)
                {
                    _activeCancellation?.Cancel();
                }
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (!host.CoreStartupHasCompleted || !Directory.Exists(JobsPath))
                {
                    continue;
                }

                StockJob? job;
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                lock (_gate)
                {
                    job = Directory.EnumerateFiles(JobsPath, "*.json")
                        .Select(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ? Read(id) : null)
                        .Where(item => item is { State: "New" or "InProgress" })
                        .OrderBy(item => item!.Start)
                        .FirstOrDefault();
                    _activeId = job?.Id;
                    _activeCancellation = job is null ? null : cancellation;
                }

                try
                {
                    if (job is not null)
                    {
                        await RecordAsync(job, cancellation.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _activeId = null;
                        _activeCancellation = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task RecordAsync(StockJob job, CancellationToken cancellationToken)
    {
        var root = Path.GetDirectoryName(job.Destination)!;
        var staging = Path.Combine(root, ".catchup-staging", job.Id.ToString("N"));
        var media = Path.Combine(staging, "Recording.ts");
        var published = Path.Combine(job.Destination, "Recording.ts");
        try
        {
            if (!File.Exists(published))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var duration = job.End - job.Start;
                deadline.CancelAfter(duration * 2 + TimeSpan.FromMinutes(1));
                var token = deadline.Token;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    Save(job with { State = "InProgress", Progress = 0 });
                }

                if (Plugin.Instance is not { } plugin
                    || history.GetProgramme(plugin.Configuration, job.Id) is not { } programme
                    || programme.Start != job.Start || programme.End != job.End || programme.ChannelId != job.ChannelId
                    || resolver.Resolve(programme.SourceTemplate, programme.CatchupDays, programme.Start, programme.End) is not { } source)
                {
                    throw new IOException("Programme unavailable.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
                using (File.Open(Path.Combine(Path.GetDirectoryName(staging)!, ".ignore"), FileMode.OpenOrCreate))
                {
                }

                Directory.CreateDirectory(staging);
                await TransferAsync(job, source, media, token).ConfigureAwait(false);
                var proof = await encoder.GetMediaInfo(new MediaInfoRequest
                {
                    MediaType = DlnaProfileType.Video,
                    MediaSource = new MediaSourceInfo { Path = media, Protocol = MediaProtocol.File, Container = "ts" }
                }, token).ConfigureAwait(false);
                var actual = TimeSpan.FromTicks(proof.RunTimeTicks ?? 0);
                var tolerance = TimeSpan.FromSeconds(Math.Min(2, duration.TotalSeconds * 0.05));
                if ((actual - duration).Duration() > tolerance || !proof.MediaStreams.Any(stream => stream.Type == MediaStreamType.Video))
                {
                    throw new IOException("The archive does not contain the full programme.");
                }

                if (configuration.GetConfiguration<LiveTvOptions>("livetv").SaveRecordingNFO)
                {
                    var metadata = new XDocument(new XElement("movie",
                        new XElement("title", job.Name),
                        new XElement("studio", job.ChannelName),
                        new XElement("premiered", job.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                        new XElement("plot", job.Overview),
                        new XElement("lockdata", "true")));
                    await using var nfo = File.Create(Path.ChangeExtension(media, ".nfo"));
                    await metadata.SaveAsync(nfo, SaveOptions.None, token).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    Directory.Move(staging, job.Destination);
                    Save(job with { State = "Completed", Progress = 100 });
                }
            }

            await recordings.CreateRecordingFolders().ConfigureAwait(false);
            monitor.ReportFileSystemChanged(published);
            library.QueueLibraryScan();
            lock (_gate)
            {
                Save(job with { State = "Completed", Progress = 100 });
            }
        }
        catch (Exception failure)
        {
            lock (_gate)
            {
                if (File.Exists(published))
                {
                    Save(job with { State = "Completed", Progress = 100 });
                }
                else if (!cancellationToken.IsCancellationRequested)
                {
                    Save(job with { State = "Error", Progress = 0 });
                }
            }

            logger.LogWarning("Archive job {Id} stopped ({FailureType})", job.Id, failure.GetType().Name);
        }
        finally
        {
            try
            {
                if (Directory.Exists(staging))
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch (IOException)
            {
                logger.LogWarning("Cannot remove staging files for archive job {Id}", job.Id);
            }
            catch (UnauthorizedAccessException)
            {
                logger.LogWarning("Cannot remove staging files for archive job {Id}", job.Id);
            }
        }
    }

    private async Task TransferAsync(StockJob job, Uri source, string media, CancellationToken token)
    {
        using var client = clients.CreateClient(CatchupHistory.HttpClientName);
        if (HlsArchive.IsPlaylist(source))
        {
            var transport = media + ".source";
            try
            {
                var offset = await HlsArchive.DownloadAsync(client, source, job.Start, job.End, transport, token)
                    .ConfigureAwait(false);
                var start = new ProcessStartInfo(encoder.EncoderPath)
                {
                    UseShellExecute = false,
                    RedirectStandardError = true
                };
                string[] arguments =
                [
                    "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "mpegts", "-i", transport,
                    "-ss", offset.TotalSeconds.ToString(CultureInfo.InvariantCulture),
                    "-t", (job.End - job.Start).TotalSeconds.ToString(CultureInfo.InvariantCulture),
                    "-map", "0:v:0", "-map", "0:a:0?", "-c:v", "libx264", "-preset", "veryfast",
                    "-threads", "2", "-c:a", "aac", "-f", "mpegts", media
                ];
                foreach (var argument in arguments)
                {
                    start.ArgumentList.Add(argument);
                }

                using var process = Process.Start(start) ?? throw new IOException("Cannot start FFmpeg.");
                var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
                try
                {
                    await process.WaitForExitAsync(token).ConfigureAwait(false);
                    if (process.ExitCode != 0)
                    {
                        throw new IOException("Cannot trim the archive recording.");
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
            finally
            {
                File.Delete(transport);
            }

            return;
        }

        using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = File.Create(media);
        var length = response.Content.Headers.ContentLength;
        var buffer = new byte[64 * 1024];
        long total = 0;
        var lastProgress = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            total += read;
            if (length is > 0)
            {
                var progress = Math.Min(99, (int)(total * 100d / length.Value));
                if (progress > lastProgress)
                {
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        Save(job with { State = "InProgress", Progress = progress });
                    }

                    lastProgress = progress;
                }
            }
        }
    }

    private StockJob? Read(Guid id)
    {
        try
        {
            return JsonSerializer.Deserialize<StockJob>(File.ReadAllText(Path.Combine(JobsPath, id.ToString("N") + ".json")));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    private void Save(StockJob job)
    {
        Directory.CreateDirectory(JobsPath);
        var path = Path.Combine(JobsPath, job.Id.ToString("N") + ".json");
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(job));
        File.Move(temporary, path, overwrite: true);
    }

    public sealed record StockJob(Guid Id, Guid ChannelId, string Name, string? Overview, string ChannelName,
        DateTimeOffset Start, DateTimeOffset End, string Destination,
        [property: JsonPropertyName("State")] string State, [property: JsonPropertyName("Progress")] int Progress);
}
#endif
