using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>One configuration of the evaluation: the instructions diagram is always the tool description; the schema differs.</summary>
internal sealed record EvalConfig(string Name, bool FullSchema)
{
    public static EvalConfig DiagramAndMinimalSchema { get; } = new("diagram + minimal schema", false);

    public static EvalConfig DiagramAndFullSchema { get; } = new("diagram + full schema", true);

    public static IReadOnlyList<EvalConfig> Both { get; } = [DiagramAndMinimalSchema, DiagramAndFullSchema];
}

/// <summary>How long the calls of one invocation group (a plan layer or an <c>each</c>) waited for the slowest of them.</summary>
/// <param name="Calls">Calls in the group.</param>
/// <param name="SlowestMs">How long the slowest call's body ran.</param>
/// <param name="TotalWaitMs">Sum over the calls of: when the slowest ended minus when this one ended.</param>
/// <param name="MaxWaitMs">The longest one call waited.</param>
internal sealed record LayerWait(int Calls, double SlowestMs, double TotalWaitMs, double MaxWaitMs);

/// <summary>The metrics of one task under one configuration.</summary>
internal sealed record EvalTaskResult(
    string TaskId, string Config, bool Passed, string? Failure, bool UsedGraph, int GraphCalls, int DirectCalls, int StepCalls,
    bool? FirstTryValid, bool ValidAfterCorrection, IReadOnlyList<string> RejectionCodes, int ModelRequests,
    int GraphToolTokens, int AllToolTokens, long InputTokens, long OutputTokens, IReadOnlyList<LayerWait> LayerWaits,
    IReadOnlyList<ScriptTurn> Turns);

/// <summary>
/// Runs the evaluation tasks through the real agent pipeline: an agent with ToolGraph on, the fake world's tools and a model
/// the caller supplies (<see cref="IChatClient"/>: scripted, replayed or live). The model's plans are validated, repaired and run
/// by the product; the rejection a model gets (<c>invalid_plan</c> with <c>corrected</c>) goes back to it as it would in
/// production, so "valid after one corrected round" is the model's own second attempt.
/// </summary>
internal static class ToolGraphEvalRunner
{
    /// <summary>The model turns a task may take before the run is cut off.</summary>
    public const int MaxModelRequests = 6;

    public static async Task<IReadOnlyList<EvalTaskResult>> RunAsync(
        IReadOnlyList<EvalTask> tasks, IReadOnlyList<EvalConfig> configs, Func<EvalTask, EvalConfig, IChatClient> modelFor,
        CancellationToken cancellationToken = default)
    {
        var results = new List<EvalTaskResult>();
        foreach (var config in configs)
            foreach (var task in tasks)
                results.Add(await RunTaskAsync(task, config, modelFor(task, config), cancellationToken).ConfigureAwait(false));
        return results;
    }

    public static async Task<EvalTaskResult> RunTaskAsync(EvalTask task, EvalConfig config, IChatClient model, CancellationToken cancellationToken = default)
    {
        var world = new EvalWorld();
        var measured = new EvalChatClient(model);
        var probe = new CallProbe();
        var definition = new AgentConfig { Name = "eval", MaxAgenticIterations = MaxModelRequests, SystemInstructions = "You are a helpful assistant with tools." }
            .WithToolGraph(graph => graph with { FullSchema = config.FullSchema });
        definition.Clients.Chat = new ChatClientConfig
        {
            Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
            ModelName = "eval-model",
            Override = ClientOverride<IChatClient>.Borrow(measured, "test", "local", "test.chat")
        };
        foreach (var tool in world.Tools())
            definition.Functions.Add((AIFunction)tool);

        await using var runtime = await new AgentRuntimeBuilder()
            .WithProviderRegistry(new TestProviderRegistry(measured))
            .WithEventComposition(HPD.Agent.Tests.TestEventApplication.Composition)
            .WithMiddleware(probe)
            .AddAgent(definition.Name, definition)
            .BuildAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var turn = await runtime.RunAsync(task.Prompt, cancellationToken: timeout.Token).ConfigureAwait(false);

        var graphResults = GraphResults(turn);
        var outcome = new EvalOutcome(world, graphResults, turn.Text);
        string? failure;
        try { failure = task.Check(outcome); }
        catch (Exception exception) { failure = "the check failed: " + exception.Message; }

        var firstGraph = graphResults.FirstOrDefault();
        var rejected = graphResults.Where(static r => r.Rejected).ToList();
        return new EvalTaskResult(
            task.Id, config.Name, failure is null, failure,
            UsedGraph: graphResults.Count != 0, GraphCalls: graphResults.Count, DirectCalls: probe.Direct, StepCalls: probe.Steps,
            FirstTryValid: firstGraph is null ? null : !firstGraph.Rejected,
            ValidAfterCorrection: firstGraph is { Rejected: true } && graphResults.Any(static r => !r.Rejected),
            RejectionCodes: [.. rejected.SelectMany(static r => r.ErrorCodes)],
            ModelRequests: measured.Requests, GraphToolTokens: measured.GraphToolTokens, AllToolTokens: measured.AllToolTokens,
            InputTokens: measured.InputTokens, OutputTokens: measured.OutputTokens,
            LayerWaits: LayerWaits(world), Turns: measured.Turns);
    }

    private static IReadOnlyList<GraphCallResult> GraphResults(AgentTurnResult turn)
    {
        var graphCalls = turn.Events.OfType<ToolCallStartEvent>().Where(static e => e.Name == ToolGraphTool.Name).Select(static e => e.CallId).ToHashSet(StringComparer.Ordinal);
        return [.. turn.Events.OfType<ToolCallResultEvent>().Where(e => graphCalls.Contains(e.CallId)).Select(static e => new GraphCallResult(e.Result.Text ?? "{}"))];
    }

    /// <summary>The time the calls of each multi-call group waited for the slowest of them, from the tools' own clocks.</summary>
    private static IReadOnlyList<LayerWait> LayerWaits(EvalWorld world) => [.. world.Calls
        .GroupBy(static call => call.GroupId)
        .Where(static group => group.Count() > 1)
        .Select(static group =>
        {
            var end = group.Max(static call => call.EndMs);
            var waits = group.Select(call => end - call.EndMs).ToList();
            return new LayerWait(group.Count(), end - group.Min(static call => call.StartMs), waits.Sum(), waits.Max());
        })];

    private sealed class CallProbe : IAgentMiddleware
    {
        private int _direct;
        private int _steps;

        public int Direct => _direct;

        public int Steps => _steps;

        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            var current = context.Group.Current;
            if (current.Identity.Plan is not null)
                Interlocked.Increment(ref _steps);
            else if (current.FunctionName != ToolGraphTool.Name)
                Interlocked.Increment(ref _direct);
            return Task.CompletedTask;
        }
    }
}
