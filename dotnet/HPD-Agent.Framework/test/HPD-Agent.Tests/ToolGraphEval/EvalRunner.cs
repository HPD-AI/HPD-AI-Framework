using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraphEval;

/// <summary>
/// One configuration of the evaluation: with the graph tool (the instructions diagram is the tool description, the schema differs)
/// or the baseline without it (ToolGraph is not configured at all: no <c>execute_tool_graph</c>, no diagram instructions).
/// </summary>
/// <param name="Graph">Whether ToolGraph is configured.</param>
internal sealed record EvalConfig(string Name, bool FullSchema, bool Graph = true)
{
    public static EvalConfig DiagramAndMinimalSchema { get; } = new("diagram + minimal schema", false);

    public static EvalConfig DiagramAndFullSchema { get; } = new("diagram + full schema", true);

    /// <summary>The same tasks, world, tools, system prompt and model, with ToolGraph not configured: the model calls the tools itself.</summary>
    public static EvalConfig Baseline { get; } = new("baseline (no graph)", false, false);

    /// <summary>The two graph configurations.</summary>
    public static IReadOnlyList<EvalConfig> Both { get; } = [DiagramAndMinimalSchema, DiagramAndFullSchema];

    /// <summary>The graph configurations and the baseline.</summary>
    public static IReadOnlyList<EvalConfig> All { get; } = [DiagramAndMinimalSchema, DiagramAndFullSchema, Baseline];
}

/// <summary>How long the calls of one invocation group (a plan layer or an <c>each</c>) waited for the slowest of them.</summary>
/// <param name="Calls">Calls in the group.</param>
/// <param name="SlowestMs">How long the slowest call's body ran.</param>
/// <param name="TotalWaitMs">Sum over the calls of: when the slowest ended minus when this one ended.</param>
/// <param name="MaxWaitMs">The longest one call waited.</param>
internal sealed record LayerWait(int Calls, double SlowestMs, double TotalWaitMs, double MaxWaitMs);

/// <summary>A plan the checker rejected: the error and the plan the model sent (cut short).</summary>
internal sealed record PlanRejection(string Code, string? Path, string Message, string Plan);

/// <summary>How a task ended: a plan failure (the model did not get the job done) is not a provider failure (the provider could not answer).</summary>
internal enum EvalStatus { Passed, PlanFailure, ProviderFailure }

/// <summary>What a run is labelled with: the model under test (the report and the recorded file carry it).</summary>
internal sealed record EvalRunOptions(string Model = "scripted")
{
    /// <inheritdoc cref="EvalWorld.BeforeDelay"/>
    public Func<EvalWorld, string, CancellationToken, Task>? BeforeDelay { get; init; }
}

/// <summary>The metrics of one task under one configuration.</summary>
internal sealed record EvalTaskResult(
    string TaskId, string Config, bool Passed, string? Failure, bool UsedGraph, int GraphCalls, int DirectCalls, int StepCalls,
    bool? FirstTryValid, bool ValidAfterCorrection, IReadOnlyList<string> RejectionCodes, int ModelRequests,
    int GraphToolTokens, int AllToolTokens, long InputTokens, long OutputTokens, IReadOnlyList<LayerWait> LayerWaits,
    IReadOnlyList<ScriptTurn> Turns)
{
    /// <summary>The model the run measured.</summary>
    public string Model { get; init; } = "scripted";

    /// <summary>Set when the provider could not answer (after retries, or a safety block); the task is not a plan failure then.</summary>
    public ProviderFailure? ProviderFailure { get; init; }

    /// <summary>How often the provider guard retried a request.</summary>
    public int ProviderRetries { get; init; }

    /// <summary>Whether the token counts are partly an estimate (the provider reported no usage for some request).</summary>
    public bool TokensEstimated { get; init; }

    /// <summary>How long the model run took (wall clock, model requests and tool calls; in a live run it includes the provider's waits and retries).</summary>
    public double WallMs { get; init; }

    /// <summary>The characters of each tool's results that reached the model, by tool name (same measure in every configuration).</summary>
    public IReadOnlyDictionary<string, long> ToolResultChars { get; init; } = new Dictionary<string, long>();

    /// <summary>The task's graph-only check: null when the task has none, "pass" or "FAIL" where a plan was available, "n/a (graph-only)" in the baseline.</summary>
    public string? GraphOnly { get; init; }

    /// <summary>The rejected plans: code, where, message and the plan text.</summary>
    public IReadOnlyList<PlanRejection> Rejections { get; init; } = [];

    public EvalStatus Status => ProviderFailure is not null ? EvalStatus.ProviderFailure : Passed ? EvalStatus.Passed : EvalStatus.PlanFailure;
}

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
        CancellationToken cancellationToken = default, EvalRunOptions? options = null)
    {
        var results = new List<EvalTaskResult>();
        foreach (var config in configs)
            foreach (var task in tasks)
                results.Add(await RunTaskAsync(task, config, modelFor(task, config), cancellationToken, options).ConfigureAwait(false));
        return results;
    }

    /// <param name="model">The model; a <see cref="ProviderGuardChatClient"/> as the outermost client makes a provider that cannot answer a
    /// provider failure of the task (the run goes on) instead of an exception.</param>
    public static async Task<EvalTaskResult> RunTaskAsync(
        EvalTask task, EvalConfig config, IChatClient model, CancellationToken cancellationToken = default, EvalRunOptions? options = null)
    {
        var guard = model as ProviderGuardChatClient;
        var world = new EvalWorld { BeforeDelay = options?.BeforeDelay };
        var measured = new EvalChatClient(model);
        var probe = new CallProbe();
        var definition = new AgentConfig { Name = "eval", MaxAgenticIterations = MaxModelRequests, SystemInstructions = "You are a helpful assistant with tools." };
        if (config.Graph)
            definition = definition.WithToolGraph(graph => graph with { FullSchema = config.FullSchema });
        definition.Clients = definition.Clients with { Chat = new ChatClientSettings
        {
            Provider = new ProviderReference { Key = "test", Backend = "local", Authentication = new AnonymousProviderAuthentication() },
            ModelName = "eval-model",
            Override = ClientOverride<IChatClient>.Borrow(measured, "test", "local", "test.chat")
        } };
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
        AgentTurnResult? turn = null;
        string? runFailure = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            turn = await runtime.RunAsync(task.Prompt, cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (guard is not null && !cancellationToken.IsCancellationRequested)
        {
            // A live run goes on with the next task: the provider's failure or the task's own timeout ends this one only.
            runFailure = "the run failed: " + exception.Message;
        }

        var wallMs = clock.Elapsed.TotalMilliseconds;
        var graphResults = turn is null ? [] : GraphResults(turn);
        var outcome = new EvalOutcome(world, graphResults, turn?.Text ?? "");
        string? failure = runFailure;
        if (turn is not null)
        {
            try { failure = task.Check(outcome); }
            catch (Exception exception) { failure = "the check failed: " + exception.Message; }
        }
        string? graphOnly = null;
        if (task.GraphOnlyCheck is { } graphOnlyCheck)
        {
            if (!config.Graph)
                graphOnly = "n/a (graph-only)";
            else if (turn is not null)
            {
                string? graphOnlyFailure;
                try { graphOnlyFailure = graphOnlyCheck(outcome); }
                catch (Exception exception) { graphOnlyFailure = "the check failed: " + exception.Message; }
                graphOnly = graphOnlyFailure is null ? "pass" : "FAIL";
                failure ??= graphOnlyFailure;
            }
        }
        var providerFailure = guard?.Failure;
        if (providerFailure is not null)
            failure = $"provider failure ({providerFailure.Kind}, {providerFailure.Attempts} attempt(s)): {providerFailure.Message}";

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
            LayerWaits: LayerWaits(world), Turns: measured.Turns)
        {
            Model = options?.Model ?? "scripted",
            ProviderFailure = providerFailure,
            ProviderRetries = guard?.Retries ?? 0,
            TokensEstimated = measured.TokensEstimated,
            WallMs = wallMs,
            ToolResultChars = new Dictionary<string, long>(measured.ToolResultChars),
            GraphOnly = graphOnly,
            Rejections = Rejections(graphResults, measured.Turns)
        };
    }

    // The Nth rejected graph result belongs to the Nth execute_tool_graph call the model made.
    private static IReadOnlyList<PlanRejection> Rejections(IReadOnlyList<GraphCallResult> graphResults, IReadOnlyList<ScriptTurn> turns)
    {
        var plans = turns.SelectMany(static turn => turn.Calls).Where(static call => call.Name == ToolGraphTool.Name).Select(static call => call.ArgumentsJson).ToList();
        var rejections = new List<PlanRejection>();
        for (var index = 0; index < graphResults.Count; index++)
        {
            if (!graphResults[index].Rejected) continue;
            var plan = index < plans.Count ? plans[index] : "";
            if (plan.Length > 600) plan = plan[..600] + "...";
            foreach (var error in graphResults[index].Json.GetProperty("errors").EnumerateArray())
                rejections.Add(new PlanRejection(
                    error.GetProperty("code").GetString()!,
                    error.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null,
                    error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String ? message.GetString()! : "",
                    plan));
        }
        return rejections;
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
