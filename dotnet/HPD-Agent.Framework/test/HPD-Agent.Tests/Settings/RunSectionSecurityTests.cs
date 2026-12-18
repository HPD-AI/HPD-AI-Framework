using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent;
using HPD.Agent.Goals;
using HPD.Agent.Permissions;
using Xunit;

namespace HPD.Agent.Tests.AgentConfigSettings;

/// <summary>
/// Proposal 059 slice 2C: the run sections that carry security. A run may tighten what the agent set; it may never widen it.
/// Narrow members: security.permissionOverrides, security.sandbox.escape, goals.toolAccess, toolGraph.excludedTools.
/// Replace members that are policed by the host authorizer instead: security.approval.
/// </summary>
public class RunSectionSecurityTests
{
    private static List<string> R(params string[] items) => [.. items];
    private static AgentRunConfigurationException Fails(Action action) => Assert.Throws<AgentRunConfigurationException>(action);
    private static PermissionOverrideSelector Sel(string name) => new(name);
    private static AgentSecuritySettings Agent(params (string Name, bool Requires)[] items)
    {
        var security = new AgentSecuritySettings();
        foreach (var (name, requires) in items) security = security.WithPermission(Sel(name), requires);
        return security;
    }

    // ── permission overrides ─────────────────────────────────────────────────────────────

    [Fact]
    public void PermissionOverrides_ARunThatDropsAnAgentOverride_IsRefused()
    {
        var agent = Agent(("Delete", true), ("Read", false));
        var run = new AgentRunConfig { Security = new AgentSecuritySettings { PermissionOverrides = [new(Sel("Delete"), true)] } };
        var error = Fails(() => RunSections.Security.Resolve(agent, run));
        Assert.Equal("override_narrow_violation", error.Code);
        Assert.Contains("security.permissionOverrides", error.Message);
    }

    [Fact]
    public void PermissionOverrides_ARunCannotWaiveAPermissionTheAgentRequires()
    {
        var agent = Agent(("Delete", true));
        var run = new AgentRunConfig { Security = new AgentSecuritySettings { PermissionOverrides = [new(Sel("Delete"), false)] } };
        Fails(() => RunSections.Security.Resolve(agent, run));
    }

    [Fact]
    public void PermissionOverrides_ARunCannotWaiveByAddingAMoreSpecificOverride()
    {
        var agent = Agent(("Portfolio", true));
        var specific = new PermissionOverrideSelector("Portfolio", "submit", "function/Portfolio/action/submit");
        var run = new AgentRunConfig
        {
            Security = new AgentSecuritySettings
            {
                PermissionOverrides = [.. agent.PermissionOverrides, new PermissionOverride(specific, false)]
            }
        };
        Fails(() => RunSections.Security.Resolve(agent, run));
    }

    [Fact]
    public void PermissionOverrides_ARunMayRestateAndAddRequirements()
    {
        var agent = Agent(("Delete", true));
        var run = new AgentRunConfig
        {
            Security = new AgentSecuritySettings
            {
                PermissionOverrides = [.. agent.PermissionOverrides, new PermissionOverride(Sel("Write"), true)]
            }
        };
        var effective = RunSections.Security.Resolve(agent, run);
        Assert.Equal(2, effective.PermissionOverrides.Length);
    }

    [Fact]
    public void PermissionOverrides_ARunMayRelaxWhatTheAgentDidNotRequire()
    {
        // The agent said nothing about "Read"; a run saying "no permission needed" does not widen anything the agent narrowed.
        var agent = Agent(("Delete", true));
        var run = new AgentRunConfig
        {
            Security = new AgentSecuritySettings { PermissionOverrides = [.. agent.PermissionOverrides, new PermissionOverride(Sel("Read"), false)] }
        };
        var effective = RunSections.Security.Resolve(agent, run);
        Assert.Contains(effective.PermissionOverrides, static o => o.Selector.FunctionName == "Read" && !o.RequiresPermission);
    }

    [Fact]
    public void PermissionOverrides_AResetCannotLiftWhatTheAgentOrALowerRunSet()
    {
        // A reset returns a member to the layer below it; it never reaches past the agent, so the agent's requirement stays.
        var agent = Agent(("Delete", true));
        var reset = new AgentRunConfig { Resets = R("/security/permissionOverrides") };
        Assert.Single(RunSections.Security.Resolve(agent, reset).PermissionOverrides);

        // A lower run layer that narrowed cannot be reset away by a higher one.
        var narrowed = new AgentRunConfig { Security = new AgentSecuritySettings { PermissionOverrides = [.. agent.PermissionOverrides, new PermissionOverride(Sel("Write"), true)] } };
        Assert.Equal("override_narrow_violation", Fails(() => AgentRunConfig.Layer(narrowed, reset)).Code);
    }

    // ── sandbox escape ───────────────────────────────────────────────────────────────────

    [Fact]
    public void SandboxEscape_ARunCannotLiftDenyBackToAsk()
    {
        var agent = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } };
        var run = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Ask } } };
        var error = Fails(() => RunSections.Security.Resolve(agent, run));
        Assert.Equal("override_narrow_violation", error.Code);
        Assert.Contains("security.sandbox.escape", error.Message);
    }

    [Fact]
    public void SandboxEscape_ARunMayTightenAskToDeny_AndRestateDeny()
    {
        var ask = new AgentSecuritySettings();
        var deny = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } };
        Assert.Equal(AgentSandboxEscapePolicy.Deny, RunSections.Security.Resolve(ask, deny).Sandbox.Escape);

        var agentDeny = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } };
        Assert.Equal(AgentSandboxEscapePolicy.Deny, RunSections.Security.Resolve(agentDeny, deny).Sandbox.Escape);
    }

    [Fact]
    public void SandboxEscape_AResetCannotLiftDeny()
    {
        var agent = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } };
        var reset = new AgentRunConfig { Resets = R("/security/sandbox/escape") };
        Assert.Equal(AgentSandboxEscapePolicy.Deny, RunSections.Security.Resolve(agent, reset).Sandbox.Escape);

        var deny = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } };
        Assert.Equal("override_narrow_violation", Fails(() => AgentRunConfig.Layer(deny, reset)).Code);
    }

    [Fact]
    public void SandboxEscape_LayeredRunsCannotLiftEither()
    {
        var deny = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } };
        var ask = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Ask } } };
        Fails(() => AgentRunConfig.Layer(deny, ask));
    }

    // ── goals ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void GoalToolAccess_ARunCannotWidenWhatTheAgentNarrowed()
    {
        var agent = new GoalSettings { ToolAccess = GoalToolAccess.Hidden };
        var wider = new AgentRunConfig { Goals = new GoalSettings { ToolAccess = GoalToolAccess.ReadOnly } };
        var error = Fails(() => RunSections.Goals.Resolve(agent, wider));
        Assert.Equal("override_narrow_violation", error.Code);
        // A reset returns to the agent's value; it never widens past it, and cannot undo a lower run layer's narrowing.
        var reset = new AgentRunConfig { Resets = R("/goals/toolAccess") };
        Assert.Equal(GoalToolAccess.Hidden, RunSections.Goals.Resolve(agent, reset).ToolAccess);
        var hidden = new AgentRunConfig { Goals = new GoalSettings { ToolAccess = GoalToolAccess.Hidden } };
        Fails(() => AgentRunConfig.Layer(hidden, reset));
    }

    [Fact]
    public void GoalToolAccess_ARunMayNarrow()
    {
        var agent = new GoalSettings { ToolAccess = GoalToolAccess.ReadOnly };
        var run = new AgentRunConfig { Goals = new GoalSettings { ToolAccess = GoalToolAccess.Hidden } };
        Assert.Equal(GoalToolAccess.Hidden, RunSections.Goals.Resolve(agent, run).ToolAccess);
    }

    // ── tool graph ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void ToolGraphExcludedTools_ARunCannotDropAnExclusion_ButMayAddOne()
    {
        var agent = new ToolGraphSettings { ExcludedTools = ["Danger", "Risky"] };
        var drop = new AgentRunConfig { ToolGraph = new ToolGraphSettings { ExcludedTools = ["Danger"] } };
        Assert.Equal("override_narrow_violation", Fails(() => RunSections.ToolGraph.Resolve(agent, drop)).Code);
        Fails(() => RunSections.ToolGraph.Resolve(agent, new AgentRunConfig { ToolGraph = new ToolGraphSettings { ExcludedTools = [] } }));
        var reset = new AgentRunConfig { Resets = R("/toolGraph/excludedTools") };
        Assert.Equal(["Danger", "Risky"], RunSections.ToolGraph.Resolve(agent, reset).ExcludedTools.ToArray());
        Fails(() => AgentRunConfig.Layer(new AgentRunConfig { ToolGraph = new ToolGraphSettings { ExcludedTools = ["Danger", "Risky", "More"] } }, reset));

        var add = new AgentRunConfig { ToolGraph = new ToolGraphSettings { ExcludedTools = ["Danger", "Risky", "More"] } };
        Assert.Equal(["Danger", "Risky", "More"], RunSections.ToolGraph.Resolve(agent, add).ExcludedTools.ToArray());
    }

    // ── approval (Replace; policed by the host authorizer) ───────────────────────────────

    [Fact]
    public void Approval_IsReplaced_AndTheHostAuthorizerStillSeesTheLoosening()
    {
        var agent = new AgentSecuritySettings();
        var run = new AgentRunConfig { Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove } };
        Assert.Equal(AgentApprovalPolicy.AutoApprove, RunSections.Security.Resolve(agent, run).Approval);

        var loosenings = RunSecurityLoosenings.Find(run);
        Assert.Contains(loosenings, static l => l.Path.Contains("approval", StringComparison.OrdinalIgnoreCase));

        var tighter = new AgentRunConfig { Security = new AgentSecuritySettings { Sandbox = new AgentSandboxSettings { Escape = AgentSandboxEscapePolicy.Deny } } };
        Assert.Empty(RunSecurityLoosenings.Find(tighter));
    }

    // ── wire ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Wire_RunSectionsRoundTrip_AndDefinitionOnlyMembersAreRefusedInARun()
    {
        var json = """{ "security": { "approval": "AutoApprove", "sandbox": { "escape": "Deny" }, "permissionOverrides": [ { "selector": { "functionName": "Delete" }, "requiresPermission": true } ] }, "goals": { "toolAccess": "ReadOnly" }, "streaming": { "coalesceDeltas": true }, "systemInstructions": { "text": "Hi", "append": "There" } }""";
        var run = JsonSerializer.Deserialize(json, HPDJsonContext.Default.AgentRunConfig)!;
        Assert.Equal(AgentSandboxEscapePolicy.Deny, run.Security!.Sandbox.Escape);
        Assert.True(run.Streaming!.CoalesceDeltas);
        Assert.Equal("There", run.SystemInstructions!.Append);
        var again = JsonSerializer.Deserialize(JsonSerializer.Serialize(run, HPDJsonContext.Default.AgentRunConfig), HPDJsonContext.Default.AgentRunConfig)!;
        Assert.Equal(run.Security, again.Security);

        var definitionOnly = Assert.ThrowsAny<Exception>(() => JsonSerializer.Deserialize("""{ "goals": { "enabled": true } }""", HPDJsonContext.Default.AgentRunConfig));
        Assert.Contains("goals", definitionOnly.ToString());
        Assert.ThrowsAny<Exception>(() => JsonSerializer.Deserialize("""{ "tools": { "toolMode": "Auto" } }""", HPDJsonContext.Default.AgentRunConfig));
        Assert.ThrowsAny<Exception>(() => JsonSerializer.Deserialize("""{ "security": { "approval": "AutoApprove", "bogus": 1 } }""", HPDJsonContext.Default.AgentRunConfig));
    }

    // ── systemInstructions / streaming / context layering ─────────────────────────────────

    [Fact]
    public void SystemInstructions_LayerPerMember_AndAppendIsReplace()
    {
        var agent = new SystemInstructionsSettings { Text = "base", Append = "one" };
        var run = new AgentRunConfig { SystemInstructions = new SystemInstructionsSettings { Append = "two" } };
        var effective = RunSections.SystemInstructions.Resolve(agent, run);
        Assert.Equal("base", effective.Text);
        Assert.Equal("two", effective.Append);
        Assert.Equal("base\n\ntwo", effective.Combined());

        // A reset returns the member to the layer below (here the agent's "one").
        var layered = AgentRunConfig.Layer(run, new AgentRunConfig { Resets = R("/systemInstructions/append") });
        Assert.Equal("base\n\none", RunSections.SystemInstructions.Resolve(agent, layered).Combined());
    }

    [Fact]
    public void Streaming_RunReplacesCoalesceDeltas()
    {
        var agent = new StreamingSettings { CoalesceDeltas = true };
        Assert.False(RunSections.Streaming.Resolve(agent, new AgentRunConfig { Streaming = new StreamingSettings { CoalesceDeltas = false } }).CoalesceDeltas);
        Assert.True(RunSections.Streaming.Resolve(agent, new AgentRunConfig()).CoalesceDeltas);
    }

    [Fact]
    public void Context_RunPropertiesReplace_AndAreRunOnly()
    {
        var run = new AgentRunConfig { Context = new AgentContextSettings { Properties = ImmutableDictionary<string, object>.Empty.Add("k", "v") } };
        var effective = RunSections.Context.Resolve(null, run);
        Assert.Equal("v", effective.Properties!["k"]);
        Assert.Null(RunSections.Context.Resolve(null, new AgentRunConfig()).Properties);
    }
}
