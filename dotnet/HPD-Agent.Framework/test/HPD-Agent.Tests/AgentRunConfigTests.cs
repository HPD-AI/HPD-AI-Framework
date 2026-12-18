using System.Text.Json;
using Microsoft.Extensions.AI;
using HPD.Agent.Providers;

namespace HPD.Agent.Tests;

public class AgentRunConfigTests
{
    [Fact]
    public void Security_DefaultsToReviewAndSandbox()
    {
        var runConfig = new AgentRunConfig();

        Assert.Null(runConfig.Security);   // a run that says nothing inherits the agent
        var effective = RunSections.Security.Resolve(new AgentSecuritySettings(), runConfig);
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, effective.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Ask, effective.Sandbox.Escape);
    }

    [Fact]
    public void Security_RoundTripsThroughSourceGeneratedJson()
    {
        var runConfig = new AgentRunConfig
        {
            Security = new AgentSecuritySettings
            {
                Approval = AgentApprovalPolicy.AutoApprove,
                Sandbox = new AgentSandboxSettings
                {
                    Escape = AgentSandboxEscapePolicy.Deny
                }
            }
        };

        var json = JsonSerializer.Serialize(runConfig, HPDJsonContext.Default.AgentRunConfig);
        var deserialized = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentRunConfig);

        Assert.NotNull(deserialized);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, deserialized.Security.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, deserialized.Security.Sandbox.Escape);
    }

    [Fact]
    public void ChatClientConfig_MergeWith_ShouldLetRunSeedOverrideDefaultSeed()
    {
        var defaults = new ChatOptions
        {
            Seed = 1,
            Temperature = 0.2f
        };

        var runConfig = new ChatClientSettings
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
            Clients = new ClientsSettings { Chat = new ChatClientSettings
            {
                Provider = new ProviderReference
                {
                    Key = "openai",
                    Backend = "platform",
                    Authentication = new OAuthProviderAuthentication { AccountId = "openai-work" }
                },
                ModelName = "gpt-test",
            } }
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
            Clients = new ClientsSettings { Chat = new ChatClientSettings
            {
                ProviderConfig = new TestProviderConfig()
            } }
        };

        var json = JsonSerializer.Serialize(runConfig, HPDJsonContext.Default.AgentRunConfig);

        Assert.DoesNotContain("ProviderConfig", json, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TestProviderConfig : IProviderConfig;
}
