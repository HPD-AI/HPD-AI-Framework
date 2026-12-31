namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What the application says about the helper that reads and drives a desktop's apps, for every agent of the runtime. It is a service of the
/// application (<see cref="AgentRuntimeBuilder.WithServiceProvider"/>) and not a setting of the harness: the helper can run outside the
/// desktop's limits, so an agent definition cannot name it.
/// </summary>
public sealed record ComputerHostOptions
{
    /// <summary>
    /// hpd-computer-helper as the desktop's processes see it. Null finds it: a desktop image has it, an agent account has the installed one,
    /// and on this machine it is next to the app. Only a virtual machine has no known place for it.
    /// </summary>
    public string? HelperPath { get; init; }

    /// <summary>How long the helper may take to answer when it starts.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets what the helper writes about itself.</summary>
    public Action<string>? Diagnostics { get; init; }
}
