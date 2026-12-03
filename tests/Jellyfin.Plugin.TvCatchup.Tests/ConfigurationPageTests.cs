using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class ConfigurationPageTests
{
    [Fact]
    public void SettingsPageResourceIsEmbedded()
    {
        var names = typeof(Plugin).Assembly.GetManifestResourceNames();
        Assert.Contains(Plugin.ConfigurationPageResource, names);
    }

    [Fact]
    public void SettingsPageIsTheHtmlFormForThisPlugin()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(Plugin.ConfigurationPageResource);
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream!, System.Text.Encoding.UTF8);
        var html = reader.ReadToEnd();

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("tvCatchupConfigurationPage", html);
        Assert.Contains("26104f9d-743e-42a8-a043-f2ce65edec27", html); // must match Plugin.Id
        Assert.Contains("Catchup/DetectSources", html);
        Assert.Contains("getPluginConfiguration", html);
        Assert.Contains("updatePluginConfiguration", html);
    }
}
