using System.IO.Compression;
using System.Net;
using System.Text;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.TvCatchup.Tests;

/// <summary>Clock with a settable now, so retention and archive windows are deterministic.</summary>
internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Application paths rooted at a temp directory.</summary>
internal sealed class TestPaths(string path) : IApplicationPaths
{
    public string ProgramDataPath => throw new NotSupportedException();
    public string WebPath => throw new NotSupportedException();
    public string ProgramSystemPath => throw new NotSupportedException();
    public string DataPath => path;
    public string ImageCachePath => throw new NotSupportedException();
    public string PluginsPath => throw new NotSupportedException();
    public string PluginConfigurationsPath => throw new NotSupportedException();
    public string LogDirectoryPath => throw new NotSupportedException();
    public string ConfigurationDirectoryPath => throw new NotSupportedException();
    public string SystemConfigurationFilePath => throw new NotSupportedException();
    public string CachePath => throw new NotSupportedException();
    public string TempDirectory => path;
    public string VirtualDataPath => throw new NotSupportedException();
    public string TrickplayPath => throw new NotSupportedException();
    public string BackupPath => throw new NotSupportedException();
    public void MakeSanityCheckOrThrow() => throw new NotSupportedException();
    public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) => throw new NotSupportedException();
}

/// <summary>Dictionary-backed HTTP factory: registered URLs answer, everything else 404s.</summary>
internal sealed class TestClientFactory : IHttpClientFactory
{
    public Dictionary<(string Host, string Path), string> Responses { get; } = [];

    public (string Path, bool ContentEncoded)? CompressedGuide { get; set; }

    public HttpClient CreateClient(string name) => new(new Handler(this));

    private sealed class Handler(TestClientFactory fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var response = fixture.Responses.TryGetValue((uri.Host, uri.AbsolutePath), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (fixture.CompressedGuide is { } guide && uri.AbsolutePath == guide.Path && body is not null)
            {
                using var bytes = new MemoryStream();
                using (var gzip = new GZipStream(bytes, CompressionMode.Compress, leaveOpen: true))
                {
                    gzip.Write(Encoding.UTF8.GetBytes(body));
                }

                response.Content.Dispose();
                response.Content = new ByteArrayContent(bytes.ToArray());
                if (guide.ContentEncoded)
                {
                    response.Content.Headers.ContentEncoding.Add("gzip");
                }
            }

            return Task.FromResult(response);
        }
    }
}
