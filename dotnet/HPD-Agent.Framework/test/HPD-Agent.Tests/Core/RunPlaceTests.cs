using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Environment.Contracts;

namespace HPD.Agent.Tests.Core;

/// <summary>Where a run works, when its agent and the run that caused it may each say so.</summary>
public sealed class RunPlaceTests
{
    [Fact]
    public void TheAgentsOwnPlaceComesFirst_ThenItsCallers_ThenTheDefault()
    {
        var caller = RunPlace.OfAgent(new() { Name = "gpu", Sandbox = "train" }, null);

        Assert.Equal(new("docs"), RunPlace.OfAgent(new() { Name = "docs" }, caller));
        Assert.Equal(new("default", "closed"), RunPlace.OfAgent(new() { Sandbox = "closed" }, caller));
        Assert.Equal(new("gpu", "train"), RunPlace.OfAgent(null, caller));
        Assert.Equal(new("default"), RunPlace.OfAgent(null, null));
        // A run without files is limited, not placed.
        Assert.Equal(new("gpu", "train"), RunPlace.OfAgent(new() { Files = AgentFileAccess.None }, caller));
    }

    [Fact]
    public void WhatTheRunSays_ComesBeforeTheAgentsOwnPlace()
    {
        var definition = new EnvironmentSettings { Name = "docs", Sandbox = "closed" };
        var run = new AgentRunConfig { Environment = new() { Name = "gpu" }, Place = new("caller", "x") };

        // The sandbox belongs to the environment it was named with, so the one of the definition is not looked for in "gpu".
        run.Place = RunPlace.Of(run, definition);
        Assert.Equal(new("gpu"), run.Place);
        Assert.Null(EnvironmentSettings.ForRun(definition, run).Sandbox);
        run.Place = null;
        Assert.Null(EnvironmentSettings.ForRun(definition, run).Sandbox);

        // Only a sandbox: another one where the run would work anyway.
        var sandbox = new AgentRunConfig { Environment = new() { Sandbox = "train" }, Place = new("gpu", "x") };
        Assert.Equal(new("docs", "train"), RunPlace.Of(sandbox, definition));
        sandbox.Place = RunPlace.Of(sandbox, null);
        Assert.Equal(new("gpu", "train"), sandbox.Place);
        Assert.Equal(sandbox.Place, RunPlace.Of(sandbox, null));
    }

    [Fact]
    public void ASubAgentsConfigForOne_WinsOverTheOneForAll()
    {
        var merged = SubAgentRunConfigurations.Merge(
            new() { Environment = new() { Name = "docs", Sandbox = "closed", Commands = false } },
            new() { Environment = new() { Name = "gpu" } }, null);

        Assert.Equal(new("gpu"), RunPlace.Of(merged, new() { Name = "own" }));
        Assert.False(merged.Environment!.Commands);
    }

    [Fact]
    public void ARunItCauses_GetsItAsItsCallersPlace_NotAsItsOwnChoice()
    {
        var parent = new AgentRunConfig { Environment = new() { Name = "gpu", Files = AgentFileAccess.ReadOnly } };
        parent.Place = RunPlace.Of(parent, null);
        var child = new AgentRunConfig();
        SubAgentRuntime.InheritControllerBoundary(child, parent);
        RunLimits.Of(parent)!.ApplyTo(child, null);

        Assert.Equal(AgentFileAccess.ReadOnly, child.Environment!.Files);
        Assert.Equal(new("own"), RunPlace.Of(child, new() { Name = "own" }));
        Assert.Equal(new("gpu"), RunPlace.Of(child, null));

        // Unless it carries on for the same agent on the same thread.
        RunLimits.Of(parent)!.ToContinue().ApplyTo(child, null);
        Assert.Equal(new("gpu"), RunPlace.Of(AgentRunConfigSnapshot.Capture(child, null)!, new() { Name = "own" }));
    }

    [Fact]
    public void OnlyCodeCanChoose_ADocumentIsRefused()
    {
        foreach (var member in new[] { "name", "sandbox" })
        {
            var document = $$"""{ "environment": { "{{member}}": "gpu" } }""";
            Refused("override_not_overridable", () => HpdAgentConfigSerializer.DeserializeRunConfig(document));
            Refused("override_not_overridable", () => HpdAgentConfigSerializer.DeserializeSubAgentRunConfig(document));
            Assert.False(Settings.JsonSchema<EnvironmentSettings>()["properties"]![member]!["x-runSettable"]!.GetValue<bool>());
        }

        // Nor is one written that could not be read again.
        var place = new EnvironmentSettings { Name = "gpu" };
        Refused("override_not_portable", () => HpdAgentConfigSerializer.Serialize(new AgentRunConfig { Environment = place }));
        Refused("override_not_portable", () => RunSections.ValidateDefaults(new SubAgentRunDefaults { Environment = place }));
        Assert.ThrowsAny<Exception>(() => new AgentInputCodec(ProviderComposition.Create([])).Serialize(
            new UserMessagesInputEvent { Messages = [], RunConfig = new() { Environment = place } }));

        void Refused(string code, Action act)
        {
            var error = Assert.Throws<AgentRunConfigurationException>(act);
            Assert.Equal(code, error.Code);
            Assert.Contains("environment", error.Message, StringComparison.Ordinal);
        }
    }
}
