using System.Text.Json;
using Microsoft.Extensions.AI;
using HPD.Agent.Providers;

namespace HPD.Agent.Tests;

public class AgentRunConfigTests
{
    [Fact]
    public void Security_IsNotChosenByDefault_AndItsEffectiveValueIsReviewAndSandbox()
    {
        var runConfig = new AgentRunConfig();

        Assert.Null(runConfig.Security);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, runConfig.EffectiveSecurity().Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Ask, runConfig.EffectiveSecurity().Sandbox.Escape);
    }

    [Fact]
    public void Security_RoundTripsThroughSourceGeneratedJson()
    {
        var runConfig = new AgentRunConfig
        {
            Security = new AgentSecuritySettingsOverrides
            {
                Approval = AgentApprovalPolicy.AutoApprove,
                Sandbox = new AgentSandboxSettingsOverrides
                {
                    Escape = AgentSandboxEscapePolicy.Deny
                }
            }
        };

        var json = JsonSerializer.Serialize(runConfig, HPDJsonContext.Default.AgentRunConfig);
        var deserialized = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentRunConfig);

        Assert.NotNull(deserialized);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, deserialized.EffectiveSecurity().Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, deserialized.EffectiveSecurity().Sandbox.Escape);
    }

    [Fact]
    public void ChatClientConfig_MergeWith_ShouldLetRunSeedOverrideDefaultSeed()
    {
        var defaults = new ChatOptions
        {
            Seed = 1,
            Temperature = 0.2f
        };

        var runConfig = new ChatClientConfig
        {
            Seed = 42
        };

        var merged = runConfig.MergeWith(defaults);

        Assert.NotNull(merged);
        Assert.Equal(42, merged!.Seed);
        Assert.Equal(0.2f, merged.Temperature);
    }

    [Fact]
    public void AuthenticationSelection_UsesPortableDiscriminatedUnion()
    {
        var runConfig = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
            {
                Provider = new ProviderReference
                {
                    Key = "openai",
                    Backend = "platform",
                    Authentication = new OAuthProviderAuthentication { AccountId = "openai-work" }
                },
                ModelName = "gpt-test",
            }) }
        };

        var json = JsonSerializer.Serialize(runConfig, HPDJsonContext.Default.AgentRunConfig);

        Assert.Contains("\"type\": \"oauth\"", json, StringComparison.Ordinal);
        Assert.Contains("openai-work", json, StringComparison.Ordinal);
    }

    [Fact]
    public void StaticJsonContext_DoesNotSerializeTypedProviderPayloadWithoutComposition()
    {
        var runConfig = new AgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides { Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig
            {
                ProviderConfig = new TestProviderConfig()
            }) }
        };

        var json = JsonSerializer.Serialize(runConfig, HPDJsonContext.Default.AgentRunConfig);

        Assert.DoesNotContain("ProviderConfig", json, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TestProviderConfig : IProviderConfig;
}
