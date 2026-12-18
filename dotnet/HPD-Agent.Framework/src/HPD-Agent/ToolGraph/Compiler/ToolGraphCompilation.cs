using HPD.Graph.Abstractions.Config;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>Node kinds (handler names) and fixed ids of a compiled plan: the contract between the compiler and the runtime that runs it.</summary>
internal static class ToolGraphKinds
{
    /// <summary>A tool step: the handler submits the call to the invocation coordinator.</summary>
    public const string Call = "toolgraph.call";

    /// <summary>A data step: the ToolGraph runtime reshapes earlier results.</summary>
    public const string Data = "toolgraph.data";

    /// <summary>A value step: the ToolGraph runtime evaluates the expression.</summary>
    public const string Value = "toolgraph.value";

    /// <summary>A <c>choose</c> step: routes to one branch node.</summary>
    public const string Choose = "toolgraph.choose";

    /// <summary>One branch of a <c>choose</c> step: runs when its branch is taken, so the steps in the branch run.</summary>
    public const string Branch = "toolgraph.branch";

    /// <summary>The end of a <c>choose</c> step: runs once the taken branch is over (or none was taken).</summary>
    public const string Join = "toolgraph.join";

    /// <summary>The recovery-only node of an <c>onError</c> fallback; its <c>SubGraph</c> holds the fallback steps.</summary>
    public const string Fallback = "toolgraph.fallback";

    /// <summary>A group: its steps run as a graph of their own inside the handler, which fails when a step in it failed.</summary>
    public const string Group = "toolgraph.group";

    /// <summary>The graph a repeated step loops in: runs it and fails when the step inside failed (the step's own record is the inner node's).</summary>
    public const string Wrap = "toolgraph.wrap";

    /// <summary>The key a repeated step writes its verdict under: whether <c>until</c> holds (or the run failed), so the loop stops.</summary>
    public const string DoneKey = "done";

    /// <summary>The key a step node's result is under in its outputs.</summary>
    public const string OutputKey = "output";

    /// <summary>The key of a Map node's per-item results (HPD Graph's <c>GraphOrchestrator.MapResultsKey</c>).</summary>
    public const string ResultsKey = "results";

    /// <summary>The entry node of every compiled graph. Not a possible step id.</summary>
    public const string EntryNodeId = "$start";

    /// <summary>The exit node of every compiled graph. Not a possible step id.</summary>
    public const string ExitNodeId = "$end";

    /// <summary>The case group of the edges a <c>choose</c> step routes by.</summary>
    public const string ChooseCaseGroup = "choose";
}

/// <summary>What the compiler needs besides the plan and the catalog.</summary>
internal sealed record ToolGraphCompileOptions
{
    /// <summary>How long a plan may run when it sets no <c>timeout</c> (048 9.10): 5 minutes, capped by the host's <see cref="ToolGraphSettings.Timeout"/>.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    /// <summary>The host limits: concurrency and the time cap are ceilings the plan's own values are clamped to.</summary>
    public ToolGraphSettings Config { get; init; } = new();

    /// <summary>The <c>GraphId</c> of the compiled root graph.</summary>
    public string GraphId { get; init; } = "toolgraph";

    /// <summary>The expression registry whose operators the plan uses (host functions); null is the built-in operators.</summary>
    public ExpressionRegistry? Registry { get; init; }
}

/// <summary>The fields a step's <c>show</c> selects: the whole result, or the listed paths of it.</summary>
/// <param name="All"><see langword="true"/> for <c>show: true</c>.</param>
/// <param name="Paths">The paths of the result, relative to it; on a list result they select fields of each item.</param>
internal sealed record ToolGraphShow(bool All, IReadOnlyList<string> Paths);

/// <summary>One step in a wave of the schedule.</summary>
/// <param name="Step">The step as a result reports it: its id, else its path.</param>
/// <param name="Waits">The steps it waits for (the nearest steps before it).</param>
internal sealed record ToolGraphScheduledStep(string Step, IReadOnlyList<string> Waits);

/// <summary>The steps that can start together once the steps of the waves before them are done.</summary>
internal sealed record ToolGraphWave(int Index, IReadOnlyList<ToolGraphScheduledStep> Steps);

/// <summary>
/// The structure of a compiled plan for the model (048 section 5): parallel waves and what each step waits for, computed
/// from the compiled graph. A step that is skipped or fails still occupies its place.
/// </summary>
/// <param name="Waves">The waves of the plan's own graph; steps in branches are in them, gated by their branch.</param>
/// <param name="Nested">The waves inside each group, by the group's step as a result reports it.</param>
internal sealed record ToolGraphSchedule(IReadOnlyList<ToolGraphWave> Waves, IReadOnlyDictionary<string, ToolGraphSchedule> Nested);

/// <summary>A compiled plan: the Graph configuration, the step map, the schedule and what the runtime needs besides.</summary>
internal sealed record ToolGraphCompilation
{
    /// <summary>The graph. Every node has an explicit error policy (a recovery-only node has none by Graph's rule).</summary>
    public required GraphConfig Graph { get; init; }

    /// <summary>The steps of the plan and their nodes.</summary>
    public required ToolGraphStepMap Steps { get; init; }

    /// <summary>The compiled schedule.</summary>
    public required ToolGraphSchedule Schedule { get; init; }

    /// <summary>The <c>show</c> selection of each step that has one, by the step's node id.</summary>
    public required IReadOnlyDictionary<string, ToolGraphShow> Show { get; init; }
}
