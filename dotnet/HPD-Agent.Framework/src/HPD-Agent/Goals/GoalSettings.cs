using System.Text.Json.Serialization;

namespace HPD.Agent.Goals;

/// <summary>
/// Installs persistent Goals, defines agent-wide defaults, and restricts Goal actions for one run. One type serves the agent definition
/// (<see cref="AgentConfig.Goals"/>) and a run (<see cref="AgentRunConfig.Goals"/>): a run can change only <see cref="ToolAccess"/> and the
/// <see cref="Policies"/> that carry <see cref="RunConfigAttribute"/>; the rest is definition-only.
/// </summary>
[AgentConfig(Section = "goals")]
[JsonConverter(typeof(SettingsJsonConverter<GoalSettings>))]
public sealed partial record GoalSettings
{
    /// <summary>Enables the Goal capability. Does not start the continuous runtime.</summary>
    public partial bool Enabled { get; init; } = true;
    /// <summary>Allows explicitly requested conversational Goal creation.</summary>
    public partial bool AllowModelCreatedGoals { get; init; } = true;
    /// <summary>Limits the complete objective's character count.</summary>
    public partial int MaximumObjectiveLength { get; init; } = 4_000;
    /// <summary>Requires matching blocker reports across this many distinct consecutive executions.</summary>
    public partial int RequiredConsecutiveBlockerExecutions { get; init; } = 3;
    /// <summary>Optionally suspends continuation after this many executions without progress.</summary>
    public partial int? MaximumConsecutiveNoProgressExecutions { get; init; }
    /// <summary>Selects registered runtime policies by stable key. A run's keys override the agent's one by one.</summary>
    public partial GoalPolicySettings Policies { get; init; } = new();
    /// <summary>
    /// Restricts the model's actions without changing the persistent Goal or its context. Declared from loosest to strictest, so a run or a
    /// sub-agent can narrow the access (<c>readOnly</c>, <c>hidden</c>) and can never widen what a lower layer narrowed.
    /// </summary>
    [RunConfig(Combine.Narrow)] public partial GoalToolAccess ToolAccess { get; init; } = GoalToolAccess.All;

    internal IEnumerable<string> Validate()
    {
        if (MaximumObjectiveLength <= 0) yield return "Goals.MaximumObjectiveLength must be positive.";
        if (RequiredConsecutiveBlockerExecutions <= 0) yield return "Goals.RequiredConsecutiveBlockerExecutions must be positive.";
        if (MaximumConsecutiveNoProgressExecutions is <= 0) yield return "Goals.MaximumConsecutiveNoProgressExecutions must be positive when supplied.";
        foreach (var (name, value) in Policies.Entries())
            if (string.IsNullOrWhiteSpace(value)) yield return $"Goals.Policies.{name} must be a non-empty registered key.";
    }
}

/// <summary>Serializable names of runtime-owned Goal policy implementations. A run overrides the completion, blocker, continuation and accounting keys; the fork policy belongs to the agent.</summary>
[AgentConfig]
public sealed partial record GoalPolicySettings
{
    /// <summary>Selects completion verification.</summary>
    [RunConfig(Combine.Replace)] public partial string Completion { get; init; } = "default";
    /// <summary>Selects impasse verification.</summary>
    [RunConfig(Combine.Replace)] public partial string Blocker { get; init; } = "default";
    /// <summary>Selects automatic continuation decisions.</summary>
    [RunConfig(Combine.Replace)] public partial string Continuation { get; init; } = "default";
    /// <summary>Selects compatible provider-usage attribution.</summary>
    [RunConfig(Combine.Replace)] public partial string Accounting { get; init; } = "default";
    /// <summary>Selects thread-fork Goal inheritance.</summary>
    public partial string Fork { get; init; } = "default";

    internal IEnumerable<(string Name, string Value)> Entries()
    {
        yield return (nameof(Completion), Completion);
        yield return (nameof(Blocker), Blocker);
        yield return (nameof(Continuation), Continuation);
        yield return (nameof(Accounting), Accounting);
        yield return (nameof(Fork), Fork);
    }
}

/// <summary>Permitted model-facing access to the unified Goal function.</summary>
[JsonConverter(typeof(GoalToolAccessJsonConverter))]
public enum GoalToolAccess
{
    /// <summary>All otherwise authorized actions.</summary>
    All,
    /// <summary>Only the get action; mutation is rejected.</summary>
    ReadOnly,
    /// <summary>No Goal function is exposed or admitted.</summary>
    Hidden
}

/// <summary>Methods that write an agent definition's persistent Goals (<see cref="AgentConfig.Goals"/>).</summary>
public static class GoalAgentConfigExtensions
{
    /// <summary>
    /// Enables Goals. When the agent is built, its Goal harness and Goal middleware are derived from the definition;
    /// no runtime is started.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Optional update of the single authoritative Goal configuration, such as <c>g =&gt; g with { ... }</c>.</param>
    /// <returns>The same definition.</returns>
    public static AgentConfig WithGoals(this AgentConfig config, Func<GoalSettings, GoalSettings>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var goals = (config.Goals ?? new GoalSettings()) with { Enabled = true };
        if (configure is not null)
            goals = configure(goals) ?? throw new InvalidOperationException(
                "The WithGoals callback returned null. Return the settings to use, such as g => g with { ... }.");
        config.Goals = goals;
        return config;
    }
}
