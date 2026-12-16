using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

/// <summary>A subagent and a workflow node given the same layers resolve the same, and every member the layering handles is handled for subagent entries too.</summary>
public sealed class SubAgentLayeringTests
{
    private static AgentSecuritySettingsOverrides Security(AgentApprovalPolicy? approval = null, AgentSandboxEscapePolicy? escape = null)
    {
        var result = new AgentSecuritySettingsOverrides();
        if (approval is { } policy)
            result = result with { Approval = policy };
        if (escape is { } value)
            result = result with { Sandbox = new AgentSandboxSettingsOverrides { Escape = value } };
        return result;
    }

    private static string Layers(AgentRunConfig config) =>
        $"{config.SystemInstructions?.Append}|{config.Security?.Approval.GetValueOrDefault()}|{config.AllowUserQuestions}|{config.UploadStrategy}|{config.Workspace?.GetType().Name}";

    [Fact]
    public void ClientInheritance_LayersPerFamily_AndCanReturnToFallingBackToTheParent()
    {
        var shared = new AgentClientInheritance { Chat = ClientFamilyInheritanceMode.UseOwn };
        var exact = new AgentClientInheritance { Chat = ClientFamilyInheritanceMode.FallbackToParent, Decision = ClientFamilyInheritanceMode.UseOwn };

        var layered = AgentClientInheritance.Layer(shared, exact, "the shared entry", "the exact entry");

        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, shared.For(ProviderClientFamily.Chat));
        Assert.Equal(ClientFamilyInheritanceMode.FallbackToParent, layered.For(ProviderClientFamily.Chat));
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, layered.For(ProviderClientFamily.Decision));
        Assert.Equal(ClientFamilyInheritanceMode.FallbackToParent, layered.For(ProviderClientFamily.Embeddings));
    }

    [Fact]
    public void ClientInheritance_EveryFamilyHasItsOwnDefault_AndTheDefaultsAreTheOnesThatPredateGeneration()
    {
        var none = new AgentClientInheritance();
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var expected = family is ProviderClientFamily.VoiceActivityDetection or ProviderClientFamily.EndOfTurnDetection
                ? ClientFamilyInheritanceMode.UseOwn
                : ClientFamilyInheritanceMode.FallbackToParent;
            Assert.Equal(expected, none.For(family));
            Assert.False(none.With(family, ClientFamilyInheritanceMode.InheritResolved).For(family) == expected);
        }
    }

    [Fact]
    public void ClientInheritance_ReadsAndWritesStrictJson_AndAResetReturnsAFamilyToItsDefault()
    {
        var written = new AgentClientInheritance { Realtime = ClientFamilyInheritanceMode.InheritResolved };
        using var document = JsonDocument.Parse(written.ToJson().GetRawText());

        var read = AgentClientInheritance.FromJson(document.RootElement);
        var reset = AgentClientInheritance.Layer(read, new AgentClientInheritance { Resets = ["/realtime"] });

        Assert.Equal("""{"realtime":"inheritResolved"}""", written.ToJson().GetRawText());
        Assert.Equal(ClientFamilyInheritanceMode.InheritResolved, read.For(ProviderClientFamily.Realtime));
        Assert.Equal(ClientFamilyInheritanceMode.FallbackToParent, reset.For(ProviderClientFamily.Realtime));
        using var unknown = JsonDocument.Parse("""{"telepathy":"useOwn"}""");
        Assert.Contains("telepathy", Assert.Throws<AgentRunConfigurationException>(() => AgentClientInheritance.FromJson(unknown.RootElement)).Message);
        using var named = JsonDocument.Parse("""{"chat":"UseOwn"}""");
        Assert.Equal(ClientFamilyInheritanceMode.UseOwn, AgentClientInheritance.FromJson(named.RootElement).For(ProviderClientFamily.Chat));
    }

    [Fact]
    public void SharedAndExactEntries_GiveWhatAnyTwoRunLayersGive()
    {
        var shared = new SubAgentRunConfig
        {
            SystemInstructions = new() { Append = "shared" },
            Security = Security(AgentApprovalPolicy.AutoApprove),
            AllowUserQuestions = true,
            UploadStrategy = UploadStrategy.Local
        };
        var exact = new SubAgentRunConfig
        {
            Target = SubAgentTarget.Agent("worker"),
            SystemInstructions = new() { Append = "exact" },
            Security = Security(AgentApprovalPolicy.ReviewProtectedActions),
            UploadStrategy = UploadStrategy.Auto
        };

        var asSubAgent = SubAgentRunConfigurations.Layer(shared, exact, composition: null);
        var asNode = AgentRunConfig.Layer(shared, exact);

        Assert.Equal(Layers(asNode), Layers(asSubAgent));
        Assert.Equal("shared\nexact", asSubAgent.SystemInstructions!.Append);
        // Choosing the default explicitly overrides a looser shared entry, and Auto given explicitly is a value.
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, asSubAgent.Security!.Approval.Value);
        Assert.Equal(UploadStrategy.Auto, asSubAgent.UploadStrategy);
        Assert.True(asSubAgent.AllowUserQuestions);
        Assert.Equal(SubAgentTarget.Agent("worker"), asSubAgent.Target);
    }

    [Fact]
    public void AnExactEntryKeepsTheMembersThatWereLost()
    {
        var pin = new SubAgentDeclarationCatalogPin([], SubAgentDeclarationCatalog.Create([]));
        var function = AIFunctionFactory.Create(() => "x", "runtimeTool");
        var harness = new HarnessExecutionConfiguration(new object(), System.Collections.Immutable.ImmutableDictionary<string, object>.Empty);
        var exact = new SubAgentRunConfig
        {
            RuntimeTools = [function],
            RuntimeToolMode = ChatToolMode.RequireAny,
            HarnessConfiguration = harness,
            SubAgentCatalogPin = pin
        };

        var merged = SubAgentRunConfigurations.Layer(new SubAgentRunConfig(), exact, composition: null);

        Assert.Same(function, Assert.Single(merged.RuntimeTools!));
        Assert.Equal(ChatToolMode.RequireAny, merged.RuntimeToolMode);
        Assert.Same(harness, merged.HarnessConfiguration);
        Assert.Same(pin, merged.SubAgentCatalogPin);
        Assert.Equal(ChatToolMode.RequireAny, SubAgentRunConfigurations.Layer(null, exact, null).RuntimeToolMode);
    }

    [Fact]
    public void AnExactEntryCannotLiftASharedSandboxDenial_AndTheErrorNamesTheItemAndTheLayer()
    {
        var shared = new SubAgentRunConfig { Security = Security(escape: AgentSandboxEscapePolicy.Deny) };
        var exact = new SubAgentRunConfig { Security = Security(escape: AgentSandboxEscapePolicy.Ask) };

        var error = Assert.Throws<AgentRunConfigurationException>(() => SubAgentRunConfigurations.Layer(shared, exact, composition: null));

        Assert.Equal("override_narrow_violation", error.Code);
        Assert.Contains("\"Deny\"", error.Message);
        Assert.Contains("the shared sub-agent run config", error.Message);
        Assert.Contains("the exact sub-agent run config", error.Message);
    }

    [Fact]
    public void PermissionOverrides_Append_BecauseTheyAreGrantsAndRequirementsTheHostGates()
    {
        var first = new HPD.Agent.Permissions.PermissionOverride(new HPD.Agent.Permissions.PermissionOverrideSelector { FunctionName = "a" }, true);
        var second = new HPD.Agent.Permissions.PermissionOverride(new HPD.Agent.Permissions.PermissionOverrideSelector { FunctionName = "b" }, false);
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { Security = new() { PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(first) } },
            new AgentRunConfig { Security = new() { PermissionOverrides = System.Collections.Immutable.ImmutableArray.Create(second) } });

        Assert.Equal(["a", "b"], layered.Security!.PermissionOverrides.Value.Select(item => item.Selector.FunctionName));
        // The loosening entry is what the host's authorizer is asked about.
        Assert.Single(RunSecurityLoosenings.Find(layered));
    }

    [Fact]
    public void DescendantDefaults_AreAGeneratedSubsetOfTheRunMembers()
    {
        var members = typeof(SubAgentRunDefaults).GetProperties()
            .Select(property => property.Name)
            .Except([nameof(SubAgentRunDefaults.ConfigurationType)])
            .Order()
            .ToArray();

        Assert.Equal(
            ["AllowUserQuestions", "Collapsing", "Compaction", "Context", "HandoffCompaction", "Harnesses", "Security", "ToolGraph", "ToolOutputs"],
            members);
        foreach (var name in members.Except([nameof(SubAgentRunConfig.HandoffCompaction)]))
            Assert.NotNull(typeof(AgentRunConfig).GetProperty(name));
    }

    [Fact]
    public void DescendantDefaults_AllowUserQuestionsIsNotOred_AndAMoreSpecificLayerCanTurnItOff()
    {
        var shared = new SubAgentRunDefaults { AllowUserQuestions = true };
        var exact = new SubAgentRunDefaults { AllowUserQuestions = false };

        Assert.False(SubAgentRunDefaults.Layer(shared, exact).AllowUserQuestions);
        Assert.True(SubAgentRunDefaults.Layer(shared, new SubAgentRunDefaults()).AllowUserQuestions);
        var viaEntries = SubAgentRunConfigurations.Layer(
            new SubAgentRunConfig { DescendantDefaults = shared }, new SubAgentRunConfig { DescendantDefaults = exact }, null);
        Assert.False(viaEntries.DescendantDefaults!.AllowUserQuestions);
    }

    [Fact]
    public void DescendantDefaults_LayerLikeRunLayers_ReachDescendants_AndRoundTripJson()
    {
        var shared = new SubAgentRunDefaults
        {
            ToolOutputs = new ToolOutputConfigOverrides { MaxInlineResultBytes = 1000L, FailureMode = ToolOutputFailureMode.FailClosed },
            Security = Security(escape: AgentSandboxEscapePolicy.Deny)
        };
        var exact = new SubAgentRunDefaults { ToolOutputs = new ToolOutputConfigOverrides { MaxInlineResultBytes = 2000L } };

        var layered = SubAgentRunDefaults.Layer(shared, exact);
        var descendant = SubAgentRuntime.CreateDescendantRunConfig(new SubAgentRunConfig { DescendantDefaults = layered })!;
        using var document = JsonDocument.Parse(layered.ToJson().GetRawText());
        var read = SubAgentRunDefaults.FromJson(document.RootElement);

        Assert.Equal(2000L, descendant.ToolOutputs!.MaxInlineResultBytes.Value);
        Assert.Equal(ToolOutputFailureMode.FailClosed, descendant.ToolOutputs.FailureMode.Value);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, descendant.Security!.Sandbox.Value.Escape.Value);
        Assert.Same(layered.ToolOutputs, descendant.DescendantDefaults!.ToolOutputs);
        Assert.Equal(2000L, read.ToolOutputs!.MaxInlineResultBytes.Value);
        using var unknown = JsonDocument.Parse("""{"voice":{}}""");
        Assert.Contains("voice", Assert.Throws<AgentRunConfigurationException>(() => SubAgentRunDefaults.FromJson(unknown.RootElement)).Message);
        // A narrowing default beneath cannot be loosened by a more specific entry.
        Assert.Throws<AgentRunConfigurationException>(() => SubAgentRunDefaults.Layer(shared, new SubAgentRunDefaults { Security = Security(escape: AgentSandboxEscapePolicy.Ask) }));
    }
}
