using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.TvCatchup.Playback;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class HlsPlaybackProxyTests
{
    private static readonly Uri Archive = new("https://iptv.example/ch854/mono.m3u8?utc=100&lutc=200&token=secret");

    [Fact]
    public async Task RewritesVariantAndResourcesAndStreamsMediaWithoutTimestamps()
    {
        var requested = new List<Uri>();
        var proxy = new HlsPlaybackProxy(Archive, new ClientFactory(request =>
        {
            requested.Add(request.RequestUri!);
            return request.RequestUri!.AbsolutePath switch
            {
                "/ch854/mono.m3u8" => Playlist("#EXT-X-STREAM-INF:BANDWIDTH=123\nquality/hd\n"),
                "/ch854/quality/hd" => Playlist("""
                    #EXT-X-KEY:METHOD=AES-128,URI="key.bin?token=secret"
                    #EXTINF:6.720,
                    segment.ts?token=secret
                    #EXT-X-ENDLIST
                    """),
                "/ch854/quality/segment.ts" => Segment(request),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }), NullLogger.Instance);

        var master = await ReadAsync(proxy, "index.m3u8");
        Assert.Equal(StatusCodes.Status200OK, master.Status);
        var variant = Assert.Single(master.Text.Split('\n'), line => line.StartsWith("resource-", StringComparison.Ordinal));
        var media = await ReadAsync(proxy, variant);
        Assert.Equal(StatusCodes.Status200OK, media.Status);
        Assert.DoesNotContain("secret", media.Text);
        Assert.Matches("URI=\"resource-[a-f0-9]{64}\\.bin\"", media.Text);
        var segment = Assert.Single(media.Text.Split('\n'), line => line.StartsWith("resource-", StringComparison.Ordinal));
        var resource = await ReadAsync(proxy, segment, "bytes=4-5");
        Assert.Equal(StatusCodes.Status206PartialContent, resource.Status);
        Assert.Equal("bytes 4-5/20", resource.Range);
        Assert.Equal("ts", resource.Text);
        Assert.Equal(Archive, requested[0]);
        Assert.Equal(new Uri("https://iptv.example/ch854/quality/segment.ts?token=secret"), requested[^1]);
    }

    [Fact]
    public async Task RejectsCrossOriginResourcesAndUnregisteredNames()
    {
        var requests = 0;
        var proxy = new HlsPlaybackProxy(Archive, new ClientFactory(_ =>
        {
            requests++;
            return Playlist("#EXTINF:2,\nhttps://different.example/segment.ts\n");
        }), NullLogger.Instance);

        Assert.Equal(StatusCodes.Status404NotFound, (await ReadAsync(proxy, "anything.bin")).Status);
        Assert.Equal(StatusCodes.Status502BadGateway, (await ReadAsync(proxy, "index.m3u8")).Status);
        Assert.Equal(1, requests);
    }

    private static HttpResponseMessage Playlist(string content) =>
        new(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n" + content) };

    private static HttpResponseMessage Segment(HttpRequestMessage request)
    {
        Assert.Equal("bytes=4-5", request.Headers.Range?.ToString());
        var content = new StringContent("ts");
        content.Headers.ContentRange = new ContentRangeHeaderValue(4, 5, 20);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    private static async Task<(int Status, string Text, string Range)> ReadAsync(HlsPlaybackProxy proxy, string name, string? range = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Range = range;
        using var output = new MemoryStream();
        context.Response.Body = output;
        await proxy.WriteAsync(name, context, CancellationToken.None);
        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(output.ToArray()),
            context.Response.Headers.ContentRange.ToString());
    }

    private sealed class ClientFactory(Func<HttpRequestMessage, HttpResponseMessage> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send));

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(send(request));
        }
    }
}
