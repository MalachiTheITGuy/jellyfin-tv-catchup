using System.Text.Json;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

/// <summary>
/// Guards the plugin repository files (manifest.json and repository.json) that
/// Jellyfin consumes when the fork is added as a plugin repository.
/// </summary>
public sealed class ManifestTests
{
    private const string PluginGuid = "26104f9d-743e-42a8-a043-f2ce65edec27";

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "manifest.json")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }

    [Fact]
    public void CatalogManifestIsValidJellyfinCatalog()
    {
        var path = Path.Combine(RepositoryRoot(), "manifest.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);

        var plugins = document.RootElement.EnumerateArray().ToArray();
        Assert.NotEmpty(plugins);

        var plugin = plugins.Single(entry =>
            string.Equals(entry.GetProperty("guid").GetString(), PluginGuid, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("IPTV Catch-up", plugin.GetProperty("name").GetString());

        var versions = plugin.GetProperty("versions").EnumerateArray().ToArray();
        Assert.NotEmpty(versions);

        foreach (var entry in plugins)
        {
            Assert.True(Guid.TryParse(entry.GetProperty("guid").GetString(), out _), "every plugin needs a real guid");
            foreach (var version in entry.GetProperty("versions").EnumerateArray())
            {
                Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", version.GetProperty("version").GetString());
                Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", version.GetProperty("targetAbi").GetString());
                Assert.Matches("^[0-9a-f]{32}$", version.GetProperty("checksum").GetString());
                var sourceUrl = version.GetProperty("sourceUrl").GetString();
                Assert.StartsWith("https://", sourceUrl);
                Assert.EndsWith(".zip", sourceUrl);
                Assert.True(
                    DateTimeOffset.TryParse(version.GetProperty("timestamp").GetString(), out _),
                    "timestamp must be ISO 8601");
            }
        }
    }

    [Fact]
    public void RepositoryJsonPointsAtACatalogManifest()
    {
        var path = Path.Combine(RepositoryRoot(), "repository.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);

        var entries = document.RootElement.EnumerateArray().ToArray();
        Assert.NotEmpty(entries);
        foreach (var entry in entries)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("name").GetString()));
            var url = entry.GetProperty("url").GetString();
            Assert.StartsWith("https://", url);
            Assert.EndsWith("/manifest.json", url);
        }
    }
}
