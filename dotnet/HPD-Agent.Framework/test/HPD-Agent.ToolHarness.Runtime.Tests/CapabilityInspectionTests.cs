using System.Text.Json;

namespace HPD.Agent.Tests;

public sealed class CapabilityInspectionTests
{
    [Fact]
    public async Task Published_capability_epoch_exposes_action_schemas_and_resolved_policies()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .AddAgent("capability-inspection", new AgentConfig
        {
            Name = "capability-inspection"
        })
            .BuildAsync();

        AgentCapabilityInspectionSnapshot snapshot = await agent.InspectCapabilitiesAsync(agent.DefaultAgentId!);
        AgentCapabilityInspection content = Assert.Single(
            snapshot.Functions,
            function => function.Name == "Content");

        Assert.Equal(HPDCapabilityKind.Function, content.Kind);
        Assert.Equal("request", content.ActionArgumentName);
        Assert.Equal("action", content.ActionDiscriminator);
        Assert.Equal(JsonValueKind.Object, content.InputSchema.ValueKind);
        Assert.Contains(content.Actions, action => action.Name == "list");
        AgentFunctionActionInspection list = Assert.Single(
            content.Actions,
            action => action.Name == "list");
        Assert.Equal(JsonValueKind.Object, list.InputSchema.ValueKind);
        Assert.Equal("list", list.InputSchema.GetProperty("properties")
            .GetProperty("action").GetProperty("const").GetString());
        Assert.Equal(AgentInvocationModePolicy.SynchronousOnly, list.InvocationModePolicy);
        Assert.Equal(AgentInvocationModeHandling.Runtime, list.InvocationModeHandling);
        Assert.False(string.IsNullOrWhiteSpace(list.Permission.Authority));
    }

    [Fact]
    public async Task Snapshot_lists_the_harnesses_attached_to_this_agent()
    {
        await using var agent = await new AgentRuntimeBuilder()
            .AddAgent("capability-harnesses", new AgentConfig
        {
            Name = "capability-harnesses"
        }
                .WithToolHarness<CapabilityInspectionOrdersHarness>())
            .BuildAsync();

        AgentCapabilityInspectionSnapshot snapshot = await agent.InspectCapabilitiesAsync(agent.DefaultAgentId!);

        AgentToolHarnessInspection orders = Assert.Single(
            snapshot.Harnesses,
            harness => harness.Name == nameof(CapabilityInspectionOrdersHarness));
        Assert.True(orders.Collapsed);
        Assert.Equal("Looks up and refunds orders.", orders.Description);
        Assert.Contains(snapshot.Functions, function =>
            function.Name == nameof(CapabilityInspectionOrdersHarness.LookupOrder) &&
            function.OwnerHarnessIdentity == orders.Id);

        // Every function's owner is a harness the agent reports.
        Assert.All(
            snapshot.Functions.Where(function => function.OwnerHarnessIdentity is { Length: > 0 }),
            function => Assert.Contains(snapshot.Harnesses, harness => harness.Id == function.OwnerHarnessIdentity));

        // A harness compiled into the process but not attached to this agent is not listed.
        Assert.DoesNotContain(snapshot.Harnesses,
            harness => harness.Name == nameof(CapabilityInspectionUnattachedHarness));
        Assert.Equal(
            snapshot.Harnesses.Count,
            snapshot.Harnesses.Select(harness => harness.Id).Distinct(StringComparer.Ordinal).Count());
    }
}

[Collapse("Looks up and refunds orders.")]
public sealed partial class CapabilityInspectionOrdersHarness
{
    [AIFunction]
    public string LookupOrder(string orderId) => orderId;
}

[Collapse("Never attached in the capability tests.")]
public sealed partial class CapabilityInspectionUnattachedHarness
{
    [AIFunction]
    public string Unused() => "";
}
