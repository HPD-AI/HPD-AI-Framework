namespace HPD.Agent;

/// <summary>
/// How an agent runs ToolGraph plans: the limits of one plan. Set it with
/// <see cref="AgentConfigToolGraphExtensions.WithToolGraph"/>; override it per run with <see cref="AgentRunConfig.ToolGraph"/>.
/// </summary>
/// <remarks>
/// Plain serializable data: the <c>toolGraph</c> section of an agent definition.
/// </remarks>
public sealed record ToolGraphConfig
{
    /// <summary>The most tool calls one plan may make. Default: 64.</summary>
    public int MaxSteps { get; init; } = 64;

    /// <summary>The most tool calls of one plan that run at once. Default: 4.</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>The default of <see cref="Timeout"/>: 30 minutes. A plan that sets no <c>timeout</c> asks for 5 minutes and is held to this ceiling.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(30);

    /// <summary>The ceiling of how long one plan may run. Default: <see cref="DefaultTimeout"/>.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>
    /// Whether the time a plan's calls spend waiting for an approval counts against the plan's deadline. Default: false, the
    /// deadline is paused while any call of the plan waits for an approval (048 9.10), so a person answering slowly does not time
    /// the plan out. The calls' own per-call timeouts are not affected either way.
    /// </summary>
    public bool CountApprovalWaits { get; init; }

    /// <summary>
    /// Whether the model may run a plan in the background. Default: true. When false, <c>execute_tool_graph</c> is synchronous only and
    /// its input is the plan itself: no <c>invocation</c> field and no <c>arguments</c> envelope. Part of the tool's definition, so a
    /// run cannot change it.
    /// </summary>
    public bool AllowBackground { get; init; } = true;

    /// <summary>
    /// Whether the model sees the complete plan schema (step kinds, every operator and host function) instead of the plan as
    /// plain JSON. More accuracy for more tokens. Default: false.
    /// </summary>
    public bool FullSchema { get; init; }

    /// <summary>
    /// Whether a plan may use the math operators (powers, trigonometry, bit and integer operations), which cost schema size
    /// and instructions. Default: false.
    /// </summary>
    public bool IncludeMathOperators { get; init; }

    /// <summary>Tool names a plan may not call, besides <c>execute_tool_graph</c> and <c>Parent</c>. Default: none.</summary>
    public IReadOnlyList<string>? ExcludedTools { get; init; }

    /// <summary>The problems with these settings, each naming its member under <paramref name="path"/>.</summary>
    internal IEnumerable<string> Validate(string path)
    {
        if (ExcludedTools is { } excluded && excluded.Any(string.IsNullOrWhiteSpace))
            yield return $"{path}.ExcludedTools must not contain empty names.";
        if (MaxSteps <= 0)
            yield return $"{path}.MaxSteps must be positive.";
        if (MaxConcurrency <= 0)
            yield return $"{path}.MaxConcurrency must be positive.";
        if (Timeout <= TimeSpan.Zero)
            yield return $"{path}.Timeout must be positive.";
    }
}

/// <summary>
/// One run's overrides of the agent's <see cref="ToolGraphConfig"/>. A null member keeps the agent's value. A run of
/// an agent that does not use ToolGraph cannot set it.
/// </summary>
public sealed record ToolGraphRunPolicy
{
    /// <summary>Overrides <see cref="ToolGraphConfig.MaxSteps"/>.</summary>
    public int? MaxSteps { get; init; }

    /// <summary>Overrides <see cref="ToolGraphConfig.MaxConcurrency"/>.</summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>Overrides <see cref="ToolGraphConfig.Timeout"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    internal ToolGraphConfig Resolve(ToolGraphConfig defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);
        return defaults with
        {
            MaxSteps = MaxSteps ?? defaults.MaxSteps,
            MaxConcurrency = MaxConcurrency ?? defaults.MaxConcurrency,
            Timeout = Timeout ?? defaults.Timeout
        };
    }

    /// <summary>The problems with these overrides, each naming its member under <paramref name="path"/>.</summary>
    internal IEnumerable<string> Validate(string path)
    {
        if (MaxSteps is <= 0)
            yield return $"{path}.MaxSteps must be positive.";
        if (MaxConcurrency is <= 0)
            yield return $"{path}.MaxConcurrency must be positive.";
        if (Timeout is { } timeout && timeout <= TimeSpan.Zero)
            yield return $"{path}.Timeout must be positive.";
    }
}
