using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Goals;
using HPD.Agent.Permissions;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using HPD.Agent.Serialization;

namespace HPD.Agent.Tests.Core;

/// <summary>The generated overrides of the run-only concerns (instructions, tools, context, streaming, security, goals, tool graph) and how AgentRunConfig.Layer composes them.</summary>
public sealed class RunConcernSettingsOverridesTests
{
    private static JsonElement Parse(string json) { using var d = JsonDocument.Parse(json); return d.RootElement.Clone(); }

    [Fact]
    public void SystemInstructions_ReadsValues_RefusesUnknownLockedWrongTypeAndNull()
    {
        var layer = SystemInstructionsSettingsOverrides.FromJson(Parse("""{"override":"Be brief","append":"Use tools."}"""), "SystemInstructions");
        var effective = layer.Apply(new SystemInstructionsSettings(), "SystemInstructions");
        Assert.Equal("Be brief", effective.Override);
        Assert.Equal("Use tools.", effective.Append);

        Assert.Equal("override_unknown_member", Assert.Throws<AgentRunConfigurationException>(() => SystemInstructionsSettingsOverrides.FromJson(Parse("""{"overide":"x"}"""), "SystemInstructions")).Code);
        Assert.Equal("override_invalid_value", Assert.Throws<AgentRunConfigurationException>(() => SystemInstructionsSettingsOverrides.FromJson(Parse("""{"append":3}"""), "SystemInstructions")).Code);
        Assert.Equal("x", SystemInstructionsSettingsOverrides.FromJson(Parse("""{"append":null}"""), "SystemInstructions").Apply(new SystemInstructionsSettings { Append = "x" }, "SystemInstructions").Append);
    }

    [Fact]
    public void SystemInstructions_Append_Appends_AndOverride_Replaces()
    {
        var lower = new SystemInstructionsSettingsOverrides { Override = "A", Append = "x" };
        var higher = new SystemInstructionsSettingsOverrides { Override = "B", Append = "y" };
        var layered = SystemInstructionsSettingsOverrides.Layer(lower, higher, "lower", "higher", "SystemInstructions")!;

        Assert.Equal("B", layered.Override.Value);
        Assert.Contains("x", layered.Append.Value);
        Assert.Contains("y", layered.Append.Value);
        Assert.True(layered.Append.Value.IndexOf('x') < layered.Append.Value.IndexOf('y'));
    }

    [Fact]
    public void Tools_OpaqueMembersAreRefusedOverTheWire_AndClientInputIsAWholeValue()
    {
        var mode = Assert.Throws<AgentRunConfigurationException>(() => AgentToolsSettingsOverrides.FromJson(Parse("""{"mode":"Auto"}"""), "Tools"));
        Assert.Equal("override_member_not_readable", mode.Code);
        Assert.Equal("Tools.mode", mode.Path);
        var additional = Assert.Throws<AgentRunConfigurationException>(() => AgentToolsSettingsOverrides.FromJson(Parse("""{"additional":[]}"""), "Tools"));
        Assert.Equal("Tools.additional", additional.Path);
        Assert.NotNull(AgentToolsSettingsOverrides.FromJson(Parse("""{"clientInput":{}}"""), "Tools"));
    }

    [Fact]
    public void Tools_Additional_Appends_AcrossLayers_AndModeReplaces()
    {
        var one = AIFunctionFactory.Create(() => 1, "one");
        var two = AIFunctionFactory.Create(() => 2, "two");
        var lower = new AgentToolsSettingsOverrides { Additional = ImmutableArray.Create<AIFunction>(one), Mode = ChatToolMode.Auto };
        var higher = new AgentToolsSettingsOverrides { Additional = ImmutableArray.Create<AIFunction>(two), Mode = ChatToolMode.None };
        var layered = AgentToolsSettingsOverrides.Layer(lower, higher, "lower", "higher", "Tools")!;

        Assert.Equal(["one", "two"], layered.Additional.Value.Select(f => f.Name).ToArray());
        Assert.Equal(ChatToolMode.None, layered.Mode.Value);
    }

    [Fact]
    public void Context_PropertiesRoundTripThroughJson_AndSharedPropertiesAreOpaque()
    {
        var layer = AgentContextSettingsOverrides.FromJson(Parse("""{"properties":{"tenant":"a","n":2,"flag":true}}"""), "Context");
        var applied = layer.Apply(new AgentContextSettings(), "Context");
        Assert.Equal(3, applied.Properties!.Count);
        Assert.Equal("Context.sharedProperties", Assert.Throws<AgentRunConfigurationException>(() => AgentContextSettingsOverrides.FromJson(Parse("""{"sharedProperties":["a"]}"""), "Context")).Path);
        Assert.Contains("tenant", layer.ToJson().ToString());
    }

    [Fact]
    public void Streaming_CoalesceDeltas_ReadsAndResets()
    {
        var layer = StreamingSettingsOverrides.FromJson(Parse("""{"coalesceDeltas":true}"""), "Streaming");
        Assert.True(layer.Apply(new StreamingSettings(), "Streaming").CoalesceDeltas);
        var reset = StreamingSettingsOverrides.FromJson(Parse("""{"resets":["/coalesceDeltas"]}"""), "Streaming");
        Assert.Equal(new StreamingSettings { CoalesceDeltas = false }, reset.Apply(new StreamingSettings { CoalesceDeltas = false }, "Streaming"));
        Assert.Equal("override_member_not_readable", Assert.Throws<AgentRunConfigurationException>(() => StreamingSettingsOverrides.FromJson(Parse("""{"callback":1}"""), "Streaming")).Code);
    }

    [Fact]
    public void Security_ReadsApprovalSandboxAndPermissionOverrides_AndRefusesTypos()
    {
        var layer = AgentSecuritySettingsOverrides.FromJson(Parse("""
            {"approval":"AutoApprove","sandbox":{"escape":"Deny"},"permissionOverrides":[{"selector":{"functionName":"write"},"requiresPermission":true}]}
            """), "Security");
        var effective = layer.Apply(new AgentSecuritySettings(), "Security");
        Assert.Equal(AgentApprovalPolicy.AutoApprove, effective.Approval);
        Assert.Equal(AgentSandboxEscapePolicy.Deny, effective.Sandbox.Escape);
        Assert.Single(effective.PermissionOverrides);

        Assert.Throws<AgentRunConfigurationException>(() => AgentSecuritySettingsOverrides.FromJson(Parse("""{"approvals":"AutoApprove"}"""), "Security"));
        Assert.ThrowsAny<Exception>(() => AgentSecuritySettingsOverrides.FromJson(Parse("""{"permissionOverrides":[{"selector":{"functionName":"write"},"requiresPermision":false}]}"""), "Security"));
    }

    [Fact]
    public void Security_PermissionOverrides_AppendAcrossLayers_AndApprovalReplaces()
    {
        var a = new PermissionOverride(new PermissionOverrideSelector { FunctionName = "a" }, true);
        var b = new PermissionOverride(new PermissionOverrideSelector { FunctionName = "b" }, true);
        var layered = AgentSecuritySettingsOverrides.Layer(
            new AgentSecuritySettingsOverrides { PermissionOverrides = ImmutableArray.Create(a), Approval = AgentApprovalPolicy.AutoApprove },
            new AgentSecuritySettingsOverrides { PermissionOverrides = ImmutableArray.Create(b), Approval = AgentApprovalPolicy.ReviewProtectedActions },
            "lower", "higher", "Security")!;

        Assert.Equal([a, b], layered.PermissionOverrides.Value.ToArray());
        Assert.Equal(AgentApprovalPolicy.ReviewProtectedActions, layered.Approval.Value);
    }

    [Fact]
    public void Goals_ReadsPoliciesAndAccess_AndRefusesUnknownMembers()
    {
        var layer = GoalRunSettingsOverrides.FromJson(Parse("""{"toolAccess":"ReadOnly"}"""), "Goals");
        Assert.True(layer.ToolAccess.IsSpecified);
        Assert.Throws<AgentRunConfigurationException>(() => GoalRunSettingsOverrides.FromJson(Parse("""{"toolAcces":"ReadOnly"}"""), "Goals"));
    }

    [Fact]
    public void ToolGraph_ExcludedTools_NarrowKeepsEveryLowerItem_NamingItemAndLayer()
    {
        var lower = new ToolGraphConfigOverrides { ExcludedTools = ImmutableArray.Create("shell.exec", "net") };
        var higher = new ToolGraphConfigOverrides { ExcludedTools = ImmutableArray.Create("net") };

        var error = Assert.Throws<AgentRunConfigurationException>(() => ToolGraphConfigOverrides.Layer(lower, higher, "run layer 1", "run layer 2", "ToolGraph"));
        Assert.Equal("override_narrow_violation", error.Code);
        Assert.Contains("would drop \"shell.exec\" set by run layer 1", error.Message);
        Assert.Contains("run layer 2", error.Message);
    }

    [Fact]
    public void ToolGraph_ReadsScalars_AndRefusesDefinitionOnlyMembers()
    {
        var layer = ToolGraphConfigOverrides.FromJson(Parse("""{"maxSteps":4,"countApprovalWaits":true}"""), "ToolGraph");
        var applied = layer.Apply(new ToolGraphConfig(), "ToolGraph");
        Assert.Equal(4, applied.MaxSteps);
        Assert.True(applied.CountApprovalWaits);
        Assert.Equal("override_not_overridable", Assert.Throws<AgentRunConfigurationException>(() => ToolGraphConfigOverrides.FromJson(Parse("""{"fullSchema":true}"""), "ToolGraph")).Code);
        Assert.Equal("override_invalid_value", Assert.Throws<AgentRunConfigurationException>(() => ToolGraphConfigOverrides.FromJson(Parse("""{"maxSteps":"x"}"""), "ToolGraph")).Code);
    }

    [Fact]
    public void AgentRunConfigLayer_MergesEachConcernMemberByMember()
    {
        var first = new AgentRunConfig
        {
            SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "one" },
            Streaming = new StreamingSettingsOverrides { CoalesceDeltas = true },
            Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove },
        };
        var second = new AgentRunConfig
        {
            SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "two" },
            ToolGraph = new ToolGraphConfigOverrides { MaxSteps = 2 },
        };

        var layered = AgentRunConfig.Layer(first, second);

        Assert.Contains("one", layered.SystemInstructions!.Append.Value);
        Assert.Contains("two", layered.SystemInstructions.Append.Value);
        Assert.True(layered.Streaming!.CoalesceDeltas.Value);
        Assert.Equal(AgentApprovalPolicy.AutoApprove, layered.EffectiveSecurity().Approval);
        Assert.Equal(2, layered.ToolGraph!.MaxSteps.Value);
        Assert.Null(AgentRunConfig.Layer(new AgentRunConfig(), new AgentRunConfig()).Security);
    }

    [Fact]
    public void AgentRunConfigLayer_ExplicitUploadStrategyAutoOverridesAnEarlierLayer()
    {
        var layered = AgentRunConfig.Layer(
            new AgentRunConfig { UploadStrategy = UploadStrategy.Hosted },
            new AgentRunConfig { UploadStrategy = UploadStrategy.Auto });
        var untouched = AgentRunConfig.Layer(new AgentRunConfig { UploadStrategy = UploadStrategy.Hosted }, new AgentRunConfig());

        Assert.Equal(UploadStrategy.Auto, layered.UploadStrategy);
        Assert.Equal(UploadStrategy.Hosted, untouched.UploadStrategy);
        Assert.Null(AgentRunConfig.Layer(new AgentRunConfig()).UploadStrategy);
    }

    [Fact]
    public void AgentRunConfigLayer_NamesTheRunLayerWhenAToolGraphNarrowIsViolated()
    {
        var first = new AgentRunConfig { ToolGraph = new ToolGraphConfigOverrides { ExcludedTools = ImmutableArray.Create("shell.exec") } };
        var second = new AgentRunConfig { ToolGraph = new ToolGraphConfigOverrides { ExcludedTools = ImmutableArray<string>.Empty } };

        var error = Assert.Throws<AgentRunConfigurationException>(() => AgentRunConfig.Layer(first, second));

        Assert.Contains("would drop \"shell.exec\"", error.Message);
        Assert.Contains("run layer", error.Message);
    }

    [Fact]
    public void ConcernOverrides_RoundTripThroughSystemTextJson()
    {
        var config = new AgentRunConfig
        {
            Security = new AgentSecuritySettingsOverrides { Approval = AgentApprovalPolicy.AutoApprove },
            ToolGraph = new ToolGraphConfigOverrides { MaxSteps = 7 },
            Streaming = new StreamingSettingsOverrides { CoalesceDeltas = true },
            SystemInstructions = new SystemInstructionsSettingsOverrides { Append = "x" },
        };

        var json = JsonSerializer.Serialize(config, HPDJsonContext.Default.AgentRunConfig);
        var back = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentRunConfig)!;

        Assert.Equal(AgentApprovalPolicy.AutoApprove, back.EffectiveSecurity().Approval);
        Assert.Equal(7, back.ToolGraph!.MaxSteps.Value);
        Assert.True(back.Streaming!.CoalesceDeltas.Value);
        Assert.Equal("x", back.SystemInstructions!.Append.Value);
    }
}
