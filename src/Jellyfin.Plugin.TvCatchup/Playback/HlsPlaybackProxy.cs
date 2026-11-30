using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.TvCatchup.Sources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.TvCatchup.Playback;

internal sealed partial class HlsPlaybackProxy(Uri source, IHttpClientFactory clients, ILogger logger)
{
    private const int MaxPlaylistBytes = 8 * 1024 * 1024;
    private const int MaxResources = 32_768;
    private readonly ConcurrentDictionary<string, Uri> _resources = new(StringComparer.Ordinal);
    private readonly object _resourceLock = new();

    public async Task WriteAsync(string name, HttpContext context, CancellationToken cancellationToken)
    {
        var address = name == "index.m3u8" ? source : _resources.GetValueOrDefault(name);
        if (address is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var playlist = name.EndsWith(".m3u8", StringComparison.Ordinal);
        try
        {
            using var client = clients.CreateClient(CatchupHistory.HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            if (!playlist && RangeHeaderValue.TryParse(context.Request.Headers.Range, out var range)
                && range.Ranges.Count == 1 && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.Range = range;
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && !playlist)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                return;
            }

            if (response.StatusCode != HttpStatusCode.OK && (playlist || response.StatusCode != HttpStatusCode.PartialContent))
            {
                logger.LogWarning("Catch-up HLS provider returned HTTP {StatusCode}.", (int)response.StatusCode);
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (playlist)
            {
                await response.Content.LoadIntoBufferAsync(MaxPlaylistBytes, cancellationToken).ConfigureAwait(false);
                var manifest = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var keys = context.Request.Query["ApiKey"];
                var rewritten = Rewrite(manifest, address, keys.Count == 1 ? keys[0] : null);
                context.Response.ContentType = "application/vnd.apple.mpegurl";
                await context.Response.WriteAsync(rewritten, cancellationToken).ConfigureAwait(false);
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = response.Content.Headers.ContentLength;
            if (response.Content.Headers.ContentRange is { } contentRange)
            {
                context.Response.Headers.ContentRange = contentRange.ToString();
            }

            await response.Content.CopyToAsync(context.Response.Body, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.Abort();
        }
        catch (InvalidDataException exception)
        {
            logger.LogWarning("Catch-up HLS playlist rejected: {Reason}", exception.Message);
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            logger.LogWarning("Catch-up HLS transfer failed ({ErrorType}).", exception.GetType().Name);
            if (context.Response.HasStarted)
            {
                context.Abort();
            }
            else
            {
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
            }
        }
    }

    private string Rewrite(string manifest, Uri address, string? apiKey)
    {
        using var reader = new StringReader(manifest);
        if (reader.ReadLine()?.TrimStart('\uFEFF').TrimEnd() != "#EXTM3U")
        {
            throw new InvalidDataException("Expected an HLS playlist.");
        }

        var rewritten = new StringBuilder().AppendLine("#EXTM3U");
        var variant = false;
        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#EXT-X-CONTENT-STEERING:", StringComparison.Ordinal))
            {
                continue;
            }

            if (line[0] == '#')
            {
                if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                {
                    variant = true;
                }

                var nestedPlaylist = line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal)
                    || line.StartsWith("#EXT-X-I-FRAME-STREAM-INF:", StringComparison.Ordinal)
                    || line.StartsWith("#EXT-X-RENDITION-REPORT:", StringComparison.Ordinal);
                rewritten.AppendLine(UriAttribute().Replace(line, match =>
                    match.Groups[1].Value + Register(address, match.Groups[2].Value, nestedPlaylist, apiKey) + '"'));
            }
            else
            {
                rewritten.AppendLine(Register(address, line, variant, apiKey));
                variant = false;
            }
        }

        return rewritten.ToString();
    }

    private string Register(Uri playlist, string reference, bool isPlaylist, string? apiKey)
    {
        if (!Uri.TryCreate(playlist, reference, out var address)
            || !SourceAddress.TryParse(address.AbsoluteUri, out address)
            || !SourceAddress.SameOrigin(source, address))
        {
            throw new InvalidDataException("HLS resource is outside the channel origin.");
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.AbsoluteUri))).ToLowerInvariant();
        var name = "resource-" + hash + (isPlaylist || HlsArchive.IsPlaylist(address) ? ".m3u8" : ".bin");
        lock (_resourceLock)
        {
            if (!_resources.ContainsKey(name))
            {
                if (_resources.Count >= MaxResources)
                {
                    throw new InvalidDataException("Too many HLS resources.");
                }

                _resources.TryAdd(name, address);
            }
        }

        return apiKey is null ? name : QueryHelpers.AddQueryString(name, "ApiKey", apiKey);
    }

    [GeneratedRegex("(\\bURI=\")([^\"]+)\"")]
    private static partial Regex UriAttribute();
}
