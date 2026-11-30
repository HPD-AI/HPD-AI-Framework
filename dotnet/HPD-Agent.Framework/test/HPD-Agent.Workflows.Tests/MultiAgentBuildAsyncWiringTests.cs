using System.Reflection;
using HPD.Agent;
using HPD.Agent.Workflows;
using HPD.Agent.Workflows.Config;
using HPD.Graph.Abstractions;
using HPD.Graph.Abstractions.Checkpointing;
using HPD.Graph.Abstractions.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Workflows.Tests;

/// <summary>
/// Area 4 — MultiAgent.BuildAsync() wiring of IterationOptions, StreamingMode,
/// EnableCheckpointing, and predicate-edge forwarding.
/// All assertions operate through the public API or via reflection on
/// the (internal) settings fields where necessary.
/// </summary>
public class MultiAgentBuildAsyncWiringTests
{
    private static AgentConfig Cfg() => new() { Name = "T", SystemInstructions = "T" };

    // Reflection helpers — WorkflowSettingsConfig is public so we can read it from the instance
    private static WorkflowSettingsConfig GetSettings(AgentWorkflowInstance instance)
    {
        var field = typeof(AgentWorkflowInstance)
            .GetField("_settings", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("_settings must exist on AgentWorkflowInstance");
        return (WorkflowSettingsConfig)field!.GetValue(instance)!;
    }

    private static IServiceProvider GetServiceProvider(AgentWorkflowInstance instance)
    {
        var field = typeof(AgentWorkflowInstance)
            .GetField("_serviceProvider", BindingFlags.NonPublic | BindingFlags.Instance);
        field.Should().NotBeNull("_serviceProvider must exist on AgentWorkflowInstance");
        return (IServiceProvider)field!.GetValue(instance)!;
    }

    // ── 4.1  IterationOptions forwarded when set ──────────────────────────────

    [Fact]
    public async Task BuildAsync_WithIterationOptions_ForwardsToGraph()
    {
        // Arrange via config (public API)
        var config = new MultiAgentWorkflowConfig
        {
            Name = "W",
            Agents = new Dictionary<string, AgentNodeConfig>
            {
                ["a"] = new() { Agent = Cfg() }
            },
            Edges = [],
            Settings = new WorkflowSettingsConfig
            {
                IterationOptions = new IterationOptionsConfig
                {
                    MaxIterations = 5
                }
            }
        };

        var instance = await new MultiAgentFactory().BuildAsync(config);
        var settings = GetSettings(instance);

        settings.IterationOptions.Should().NotBeNull();
        settings.IterationOptions!.MaxIterations.Should().Be(5);
    }

    // ── 4.2  No IterationOptions → build succeeds cleanly ────────────────────

    [Fact]
    public async Task BuildAsync_NoIterationOptions_BuildSucceeds()
    {
        var act = async () => await AgentWorkflow.Create()
            .AddAgent("a", Cfg())
            .BuildAsync();

        await act.Should().NotThrowAsync();
    }

    // ── 4.3  EnableCheckpointing=false → build succeeds without DI store ─────


    // ── 4.4  EnableCheckpointing=true with no store registered → graceful ─────


    // ── 4.5  Predicate edge forwarded to graph ────────────────────────────────

    [Fact]
    public async Task BuildAsync_PassesPredicateEdgeToGraph()
    {
        var workflow = AgentWorkflow.Create()
            .AddAgent("a", Cfg())
            .AddAgent("b", Cfg());

        workflow.From("a").To("b").When(_ => true);

        var instance = await workflow.BuildAsync();
        var edge = instance.Graph.Edges.Single(edge => edge.From == "a" && edge.To == "b");

        edge.Predicate.Should().NotBeNull();
    }

    // ── 4.6  Settings object forwarded to instance ────────────────────────────

    [Fact]
    public async Task BuildAsync_PassesSettingsToInstance()
    {
        var timeout = TimeSpan.FromSeconds(12);
        var config = new MultiAgentWorkflowConfig
        {
            Name = "W",
            Agents = new Dictionary<string, AgentNodeConfig>
            {
                ["a"] = new() { Agent = Cfg() }
            },
            Edges = [],
            Settings = new WorkflowSettingsConfig
            {
                MaxIterations = 42,
                DefaultTimeout = timeout,
                EnableMetrics = false,
                StreamingMode = StreamingMode.PerLayer
            }
        };

        var instance = await new MultiAgentFactory().BuildAsync(config);
        var settings = GetSettings(instance);

        settings.MaxIterations.Should().Be(42);
        settings.DefaultTimeout.Should().Be(timeout);
        settings.EnableMetrics.Should().BeFalse();
        settings.StreamingMode.Should().Be(StreamingMode.PerLayer);
        instance.Graph.MaxIterations.Should().Be(42);
        instance.Graph.ExecutionTimeout.Should().Be(timeout);
        instance.Metrics.Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_EnableMetrics_CreatesCollector()
    {
        var config = new MultiAgentWorkflowConfig
        {
            Name = "W",
            Agents = new Dictionary<string, AgentNodeConfig>
            {
                ["a"] = new() { Agent = Cfg() }
            },
            Edges = [],
            Settings = new WorkflowSettingsConfig
            {
                EnableMetrics = true
            }
        };

        var instance = await new MultiAgentFactory().BuildAsync(config);

        instance.Metrics.Should().NotBeNull();
    }
}
