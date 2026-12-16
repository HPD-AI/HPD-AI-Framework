using System.Text.Json.Serialization;

namespace HPD.Agent.Goals;

/// <summary>Installs persistent Goals and defines agent-wide defaults.</summary>
public sealed record GoalConfig
{
    /// <summary>Enables the Goal capability. Does not start the continuous runtime.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Allows explicitly requested conversational Goal creation.</summary>
    public bool AllowModelCreatedGoals { get; init; } = true;
    /// <summary>Limits the complete objective's character count.</summary>
    public int MaximumObjectiveLength { get; init; } = 4_000;
    /// <summary>Requires matching blocker reports across this many distinct consecutive executions.</summary>
    public int RequiredConsecutiveBlockerExecutions { get; init; } = 3;
    /// <summary>Optionally suspends continuation after this many executions without progress.</summary>
    public int? MaximumConsecutiveNoProgressExecutions { get; init; }
    /// <summary>Selects registered runtime policies by stable key.</summary>
    public GoalPolicySelectionConfig Policies { get; init; } = new();

    internal GoalConfig Snapshot() => new()
    {
        Enabled = Enabled,
        AllowModelCreatedGoals = AllowModelCreatedGoals,
        MaximumObjectiveLength = MaximumObjectiveLength,
        RequiredConsecutiveBlockerExecutions = RequiredConsecutiveBlockerExecutions,
        MaximumConsecutiveNoProgressExecutions = MaximumConsecutiveNoProgressExecutions,
        Policies = Policies is null ? null! : new()
        {
            Completion = Policies.Completion, Blocker = Policies.Blocker,
            Continuation = Policies.Continuation, Accounting = Policies.Accounting, Fork = Policies.Fork
        }
    };

    internal IEnumerable<string> Validate()
    {
        if (MaximumObjectiveLength <= 0) yield return "Goals.MaximumObjectiveLength must be positive.";
        if (RequiredConsecutiveBlockerExecutions <= 0) yield return "Goals.RequiredConsecutiveBlockerExecutions must be positive.";
        if (MaximumConsecutiveNoProgressExecutions is <= 0) yield return "Goals.MaximumConsecutiveNoProgressExecutions must be positive when supplied.";
        if (Policies is null) { yield return "Goals.Policies is required."; yield break; }
        foreach (var (name, value) in Policies.Entries())
            if (string.IsNullOrWhiteSpace(value)) yield return $"Goals.Policies.{name} must be a non-empty registered key.";
    }
}

/// <summary>Serializable names of runtime-owned Goal policy implementations.</summary>
public sealed record GoalPolicySelectionConfig
{
    /// <summary>Selects completion verification.</summary>
    public string Completion { get; init; } = "default";
    /// <summary>Selects impasse verification.</summary>
    public string Blocker { get; init; } = "default";
    /// <summary>Selects automatic continuation decisions.</summary>
    public string Continuation { get; init; } = "default";
    /// <summary>Selects compatible provider-usage attribution.</summary>
    public string Accounting { get; init; } = "default";
    /// <summary>Selects thread-fork Goal inheritance.</summary>
    public string Fork { get; init; } = "default";

    internal IEnumerable<(string Name, string Value)> Entries()
    {
        yield return (nameof(Completion), Completion);
        yield return (nameof(Blocker), Blocker);
        yield return (nameof(Continuation), Continuation);
        yield return (nameof(Accounting), Accounting);
        yield return (nameof(Fork), Fork);
    }
}

/// <summary>Restricts Goal actions or overrides policy selection for one captured execution.</summary>
/// <remarks>A run-only concern: a run holds it as the generated <see cref="GoalRunSettingsOverrides"/>.</remarks>
public sealed record GoalRunSettings
{
    /// <summary>Restricts the model's actions without changing the persistent Goal or its context.</summary>
    [RunOverridable]
    public GoalToolAccess? ToolAccess { get; init; }

    /// <summary>Overrides selected policy keys; omitted members independently inherit agent defaults.</summary>
    [RunOverridable]
    public GoalPolicyRunSettings? Policies { get; init; }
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

/// <summary>Nullable per-execution policy keys. Fork policy belongs to agent configuration.</summary>
public sealed record GoalPolicyRunSettings
{
    /// <summary>Overrides completion verification.</summary>
    [RunOverridable]
    public string? Completion { get; init; }
    /// <summary>Overrides blocker verification.</summary>
    [RunOverridable]
    public string? Blocker { get; init; }
    /// <summary>Overrides continuation decisions.</summary>
    [RunOverridable]
    public string? Continuation { get; init; }
    /// <summary>Overrides compatible usage attribution.</summary>
    [RunOverridable]
    public string? Accounting { get; init; }
}

/// <summary>The run's Goal settings; this declaration exists only so the source-generated JSON contexts of this assembly can see the type.</summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<GoalRunSettingsOverrides>))]
public sealed partial record GoalRunSettingsOverrides;

/// <summary>Methods that write an agent definition's persistent Goals (<see cref="AgentConfig.Goals"/>).</summary>
public static class GoalAgentConfigExtensions
{
    /// <summary>
    /// Enables Goals. When the agent is built, its Goal harness and Goal middleware are derived from the definition;
    /// no runtime is started.
    /// </summary>
    /// <param name="config">The definition.</param>
    /// <param name="configure">Optional update of the single authoritative Goal configuration, such as <c>g =&gt; g with { ... }</c>.</param>
    /// <returns>A new definition with Goals enabled.</returns>
    public static AgentConfig WithGoals(this AgentConfig config, Func<GoalConfig, GoalConfig>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var goals = (config.Goals ?? new GoalConfig()) with { Enabled = true };
        if (configure is not null)
            goals = configure(goals) ?? throw new InvalidOperationException(
                "The WithGoals callback returned null. Return the settings to use, such as g => g with { ... }.");
        return config with { Goals = goals };
    }
}
