namespace HPD.Agent;

/// <summary>
/// How an agent runs ToolGraph plans: the limits of one plan. Set it with
/// <see cref="AgentConfigToolGraphExtensions.WithToolGraph"/>; override it per run with <see cref="AgentRunConfig.ToolGraph"/>.
/// </summary>
/// <remarks>
/// Plain serializable data: the <c>toolGraph</c> section of an agent definition. Running plans needs the HPD-ToolGraph
/// package added to the runtime (<see cref="IToolGraphFeature"/>).
/// </remarks>
public sealed record ToolGraphConfig
{
    /// <summary>The most tool calls one plan may make. Default: 64.</summary>
    public int MaxSteps { get; init; } = 64;

    /// <summary>The most tool calls of one plan that run at once. Default: 4.</summary>
    public int MaxConcurrency { get; init; } = 4;

    /// <summary>How long one plan may run. Default: 2 minutes.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The problems with these settings, each naming its member under <paramref name="path"/>.</summary>
    internal IEnumerable<string> Validate(string path)
    {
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
        return new ToolGraphConfig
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
