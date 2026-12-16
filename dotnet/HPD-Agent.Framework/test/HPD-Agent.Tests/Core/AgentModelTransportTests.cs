using System.Text.Json;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Core;

/// <summary>How the model transport is written, read, and set.</summary>
public sealed class AgentModelTransportTests
{
    [Fact]
    public void Transport_IsUnsetByDefault()
    {
        Assert.Null(new AgentClientsConfig().Transport);
        Assert.Null(new AgentConfig().Clients.Transport);
        Assert.False(new AgentRunConfig().Clients.Transport.IsSpecified);
    }

    [Theory]
    [InlineData("\"realtime\"", AgentModelTransportMode.Realtime)]
    [InlineData("\"chat\"", AgentModelTransportMode.Chat)]
    [InlineData("\"Realtime\"", AgentModelTransportMode.Realtime)]
    public void Json_ReadsTransportNames(string value, AgentModelTransportMode expected)
    {
        var run = HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "clients": { "transport": {{value}} } }""");
        var agent = HpdAgentConfigSerializer.Deserialize($$"""{ "name": "a", "clients": { "transport": {{value}} } }""");

        Assert.Equal(expected, run!.Clients.Transport);
        Assert.Equal(expected, agent!.Clients.Transport);
    }

    [Theory]
    [InlineData("\"auto\"")]
    [InlineData("\"Auto\"")]
    [InlineData("0")]
    [InlineData("2")]
    public void Json_RefusesAutoAndNumbers(string value)
    {
        // A run's clients are read by the generated strict reader, which names the member that is wrong.
        Assert.Throws<AgentRunConfigurationException>(() =>
            HpdAgentConfigSerializer.DeserializeRunConfig($$"""{ "clients": { "transport": {{value}} } }"""));
        Assert.ThrowsAny<JsonException>(() =>
            HpdAgentConfigSerializer.Deserialize($$"""{ "name": "a", "clients": { "transport": {{value}} } }"""));
    }

    [Fact]
    public void Json_WritesTheTransportName_AndOmitsAnUnsetTransport()
    {
        var set = HpdAgentConfigSerializer.Serialize(
            new AgentRunConfig { Clients = new AgentClientsConfigOverrides { Transport = AgentModelTransportMode.Realtime } });
        var unset = HpdAgentConfigSerializer.Serialize(new AgentRunConfig());

        Assert.Contains("\"transport\": \"realtime\"", set, StringComparison.Ordinal);
        Assert.DoesNotContain("transport", unset, StringComparison.Ordinal);
        Assert.Equal(
            AgentModelTransportMode.Realtime,
            HpdAgentConfigSerializer.DeserializeRunConfig(set)!.Clients.Transport);
    }

    [Fact]
    public void WithTransport_SetsTheAgentTransport()
    {
        var config = new AgentConfig().WithTransport(AgentModelTransportMode.Realtime);

        Assert.Equal(AgentModelTransportMode.Realtime, config.Clients.Transport);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AgentConfig().WithTransport((AgentModelTransportMode)7));
    }

    [Fact]
    public void WithDefaultTransport_RefusesAnUndefinedTransport()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AgentRuntimeBuilder().WithDefaultTransport((AgentModelTransportMode)7));
    }

    [Fact]
    public void Layering_KeepsALowerTransportWhenTheHigherLayerSetsNone()
    {
        var lower = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Transport = AgentModelTransportMode.Realtime }
        };
        var higher = new AgentRunConfig();

        Assert.Equal(AgentModelTransportMode.Realtime, AgentRunConfig.Layer(lower, higher).Clients.Transport);
        Assert.Equal(
            AgentModelTransportMode.Chat,
            AgentRunConfig.Layer(lower, new AgentRunConfig
            {
                Clients = new AgentClientsConfigOverrides { Transport = AgentModelTransportMode.Chat }
            }).Clients.Transport);
    }
}
