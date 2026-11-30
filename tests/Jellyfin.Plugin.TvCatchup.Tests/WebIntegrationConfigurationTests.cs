using System.Xml.Serialization;
using Jellyfin.Plugin.TvCatchup.Sources;
using Xunit;

namespace Jellyfin.Plugin.TvCatchup.Tests;

public sealed class WebIntegrationConfigurationTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("<EnableWebIntegration>false</EnableWebIntegration>", false)]
    [InlineData("<DisableWebIntegration>true</DisableWebIntegration>", true)]
    public void WebIntegrationDefaultsToEnabled(string settings, bool disabled)
    {
        using var input = new StringReader($"<CatchupConfiguration>{settings}</CatchupConfiguration>");
        var configuration = Assert.IsType<CatchupConfiguration>(
            new XmlSerializer(typeof(CatchupConfiguration)).Deserialize(input));

        Assert.Equal(disabled, configuration.DisableWebIntegration);
    }
}
