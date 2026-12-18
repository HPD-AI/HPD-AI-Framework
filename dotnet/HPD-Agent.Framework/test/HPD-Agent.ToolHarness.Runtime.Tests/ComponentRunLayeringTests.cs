using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Serialization;

namespace HPD.Agent.Tests;

/// <summary>Harness and middleware run entries are combined by the component's own settings rules wherever runs are stacked.</summary>
public sealed class ComponentRunLayeringTests
{
    private static AgentRunConfig Harness(Action<HarnessRunOverrideSelection<ConfiguredHarness>> configure)
    {
        var run = new AgentRunConfig();
        configure(run.Harnesses.For<ConfiguredHarness>());
        return run;
    }

    private static string Raw(RunOverride entry) => entry.Config?.GetRawText() ?? "";

    [Fact]
    public void Layer_CombinesEntriesForTheSameHarnessMemberByMember()
    {
        var first = Harness(selection => selection.Override(new HarnessTestSettings { MaxItems = 3 }));
        var second = Harness(selection => selection.Override(new HarnessTestSettings { Nested = new HarnessNestedSettings { Label = "x" } }));

        var layered = AgentRunConfig.Layer(first, second);

        var entry = Assert.Single(layered.Harnesses);
        Assert.Equal("""{"maxItems":3,"nested":{"label":"x"}}""", Raw(entry));
    }

    [Fact]
    public void Layer_LaterValueWinsAndLaterResetClearsEarlierValue()
    {
        var first = Harness(selection => selection.Override(new HarnessTestSettings { MaxItems = 3 }));
        var second = Harness(selection => selection.Override(new HarnessTestSettings { MaxItems = 4 }));
        var third = Harness(selection => selection.Override(new HarnessTestSettings(), "/maxItems"));

        Assert.Equal("""{"maxItems":4}""", Raw(Assert.Single(AgentRunConfig.Layer(first, second).Harnesses)));
        var reset = Assert.Single(AgentRunConfig.Layer(first, second, third).Harnesses);
        Assert.Equal("", Raw(reset));
        Assert.Equal(["/maxItems"], reset.Resets);
    }

    [Fact]
    public void Layer_CombinesEntriesForTheSameMiddleware()
    {
        var first = new AgentRunConfig();
        first.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 2 });
        var second = new AgentRunConfig();
        second.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 3 });

        var entry = Assert.Single(AgentRunConfig.Layer(first, second).Middlewares);

        Assert.Equal("""{"limit":3}""", Raw(entry));
    }

    [Fact]
    public void Layer_KeepsEntriesForDifferentComponentsSeparate()
    {
        var first = Harness(selection => selection.Override(new HarnessTestSettings { MaxItems = 3 }));
        first.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 2 });
        var second = new AgentRunConfig();
        second.Harnesses.For<ComposedSettingsHarness>().Override(new ComposedOwnerSettings { MaxItems = 8 });

        var layered = AgentRunConfig.Layer(first, second);

        Assert.Equal(2, layered.Harnesses.Count);
        Assert.Single(layered.Middlewares);
    }

    [Fact]
    public void Layer_KeepsAnEntryForAnUnknownComponentAsIs()
    {
        var first = new AgentRunConfig { Harnesses = [new() { Name = "NotRegistered", Config = JsonDocument.Parse("""{"a":1}""").RootElement.Clone() }] };
        var second = new AgentRunConfig { Harnesses = [new() { Name = "NotRegistered", Config = JsonDocument.Parse("""{"b":2}""").RootElement.Clone() }] };

        Assert.Equal(2, AgentRunConfig.Layer(first, second).Harnesses.Count);
    }

    [Fact]
    public void SubAgentMerge_CombinesSharedAndExactHarnessAndMiddlewareEntries()
    {
        var shared = new SubAgentRunConfig();
        shared.Harnesses.For<ConfiguredHarness>().Override(new HarnessTestSettings { MaxItems = 3 });
        shared.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 2 });
        var exact = new SubAgentRunConfig();
        exact.Harnesses.For<ConfiguredHarness>().Override(new HarnessTestSettings { Nested = new HarnessNestedSettings { Label = "x" } });
        exact.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 5 });

        var merged = SubAgentRunConfigurations.Merge(shared, exact, composition: null);

        Assert.Equal("""{"maxItems":3,"nested":{"label":"x"}}""", Raw(Assert.Single(merged.Harnesses)));
        Assert.Equal("""{"limit":5}""", Raw(Assert.Single(merged.Middlewares)));
    }

    [Theory]
    [InlineData(HpdConfigFormat.Json)]
    [InlineData(HpdConfigFormat.Yaml)]
    public void DescendantDefaults_CarryAndLayerHarnessAndMiddlewareEntries_AndSurviveTheWire(HpdConfigFormat format)
    {
        var lower = new SubAgentRunDefaults();
        lower.Harnesses.For<ConfiguredHarness>().Override(new HarnessTestSettings { MaxItems = 3 });
        lower.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 2 });
        var higher = new SubAgentRunDefaults();
        higher.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 9 });

        var layered = lower.Layer(higher);
        var run = layered.CreateRun();
        var document = HpdAgentConfigSerializer.Serialize(run, format);
        var loaded = HpdAgentConfigSerializer.DeserializeSubAgentRunConfig(document, format)!;

        Assert.Equal("""{"maxItems":3}""", Raw(Assert.Single(layered.Harnesses)));
        Assert.Equal("""{"limit":9}""", Raw(Assert.Single(layered.Middlewares)));
        Assert.Equal("""{"limit":9}""", Raw(Assert.Single(run.Middlewares)));
        Assert.Equal("""{"limit":9}""", Raw(Assert.Single(loaded.DescendantDefaults!.Middlewares)));
        Assert.Equal("""{"limit":9}""", Raw(Assert.Single(loaded.Middlewares)));
    }

    [Fact]
    public void Layer_RefusesAnUnknownMemberOfAKnownComponent()
    {
        var defaults = new SubAgentRunDefaults();
        defaults.Middlewares.For<GlobalLimitMiddleware>().Override(new GlobalLimitConfig { Limit = 9 });
        defaults.Middlewares[0].Config = JsonDocument.Parse("""{"limt":9}""").RootElement.Clone();

        var run = defaults.CreateRun();

        Assert.Equal("override_unknown_member", Assert.Throws<AgentRunConfigurationException>(() =>
            AgentRunConfig.Layer(new AgentRunConfig { Middlewares = run.Middlewares }, new AgentRunConfig { Middlewares = run.Middlewares })).Code);
    }
}
