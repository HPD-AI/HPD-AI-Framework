using System.ComponentModel;
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;

using HPD.Agent.ToolHarness.Computer.Sandbox;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>Settings of the computer harness.</summary>
[AgentConfig(Section = "computer")]
public sealed partial record ComputerHarnessConfig
{
    /// <summary>hpd-computer-helper as the sandbox's processes see it; null to find it (<see cref="HelperLocator"/>).</summary>
    public partial string? HelperPath { get; init; }

    /// <summary>How long the helper may take to answer when it starts.</summary>
    public partial TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The binding options these settings describe.</summary>
    public ComputerBindingOptions ToBindingOptions() => new(HelperPath, StartTimeout);
}

/// <summary>
/// The computer harness: the agent sees and drives the apps on its sandbox's desktop. Registering it is the whole
/// setup on the agent side (<c>config.WithToolHarness&lt;ComputerToolHarness&gt;()</c>); the desktop is part of the
/// sandbox request (<c>WithSandbox(...)</c> with <see cref="HPD.Agent.Sandbox.Desktop.SandboxDesktop"/>), the way the
/// coding harness's workspace is.
/// </summary>
/// <remarks>
/// The harness brings its own plumbing: <see cref="ComputerDesktops"/>, the agent resource that starts the helper in the
/// sandbox on first use and stops it with the agent. Its one tool is a stub (<see cref="ComputerStatus"/>) until
/// the real ones are designed.
/// </remarks>
[ToolHarnessAgentResource(typeof(ComputerDesktops))]
[Collapse("Contains tools for seeing and driving the apps on the sandbox's desktop.")]
public partial class ComputerToolHarness
{
    private readonly IConfig<ComputerHarnessConfig> _config;

    /// <summary>Creates the harness with its bound settings.</summary>
    public ComputerToolHarness(IConfig<ComputerHarnessConfig> config) =>
        _config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>
    /// Stub: says whether the run has a sandbox (and so a desktop) and whether the desktop's helper is running. Starts
    /// nothing. It stands in for the harness's tools so the harness can be registered and expanded end to end.
    /// </summary>
    [AIFunction]
    [Description("Reports whether this run has a sandbox desktop and whether the computer helper is connected to it. Starts nothing.")]
    public Task<string> ComputerStatus(FunctionExecutionContext context = null!, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var desktops = context.GetAgentResource<ComputerDesktops>();
        if (desktops is null)
            return Task.FromResult("The computer harness's desktop resource is not registered.");
        if (!context.RuntimeCapabilities.TryGet<ISandboxSession>(out var session))
            return Task.FromResult("This run has no sandbox, so it has no desktop. The host configures one with WithSandbox(...) and a desktop request.");
        var helper = _config.For(context).HelperPath ?? "found where the sandbox can reach it";
        return Task.FromResult(desktops.IsStarted(session)
            ? $"This run has a sandbox desktop and the computer helper is connected to it (helper: {helper})."
            : $"This run has a sandbox desktop; the computer helper is not started yet and starts on first use (helper: {helper}).");
    }
}
