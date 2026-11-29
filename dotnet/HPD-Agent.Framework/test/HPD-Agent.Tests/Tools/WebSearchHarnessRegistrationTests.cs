using HPD.Agent.ToolHarness.WebSearch;

namespace HPD.Agent.Tests.Tools;

public class WebSearchHarnessRegistrationTests
{
    [Fact]
    public void WithTavilyWebSearch_WithApiKeySecret_RegistersConfiguredHarness()
    {
        var exception = Record.Exception(() => new AgentConfig()
            .WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:TestKey")));

        Assert.Null(exception);
    }

    [Fact]
    public void WithTavilyWebSearch_WithoutApiKeySecret_ReadsTheDefaultSecretFromTheRuntime()
    {
        var builder = new TavilyWebSearchBuilder();
        Assert.Equal("Tavily:ApiKey", builder.GetConfig().ApiKeySecret);
        Assert.Throws<ArgumentException>(() => builder.WithApiKeySecret(" "));

        var definition = new AgentConfig().WithTavilyWebSearch();

        Assert.IsType<WebSearchTools>(Assert.Single(definition.ToolHarnesses).Instance);
    }

    [Fact]
    public void WebSearchPackage_DoesNotExportUnimplementedProviderConnectors()
    {
        var exportedTypeNames = typeof(TavilyConnector).Assembly
            .GetExportedTypes()
            .Select(type => type.Name)
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("BraveConnector", exportedTypeNames);
        Assert.DoesNotContain("BingConnector", exportedTypeNames);
        Assert.DoesNotContain("BraveWebSearchBuilder", exportedTypeNames);
        Assert.DoesNotContain("BingWebSearchBuilder", exportedTypeNames);
        Assert.DoesNotContain("BraveConfig", exportedTypeNames);
        Assert.DoesNotContain("BingConfig", exportedTypeNames);
        Assert.DoesNotContain("IBraveWebSearchBuilder", exportedTypeNames);
        Assert.DoesNotContain("IBingWebSearchBuilder", exportedTypeNames);
    }
}
