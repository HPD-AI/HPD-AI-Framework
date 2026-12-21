using System.Collections.Immutable;
using System.ComponentModel;
using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.Serialization;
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

    /// <summary>The budget of one Observe call.</summary>
    public partial TimeSpan ObserveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Elements a tree read returns when the call does not say (at most 2000).</summary>
    public partial int TreeMaxNodes { get; init; } = 400;

    /// <summary>The character budget of a tree's outline; past it the outline is cut on a line boundary and says so.</summary>
    public partial int OutlineMaxChars { get; init; } = 24_000;

    /// <summary>
    /// The apps the agent may open on the desktop, by name (Act's open). Only these start; the model names one and
    /// never supplies a command. Empty: open is refused (app_not_declared).
    /// </summary>
    public partial ImmutableArray<DesktopApp> Apps { get; init; } = [];

    /// <summary>The binding options these settings describe.</summary>
    public ComputerBindingOptions ToBindingOptions() => new(HelperPath, StartTimeout);

    internal ObserveOptions ToObserveOptions() => new(ObserveTimeout, TreeMaxNodes, OutlineMaxChars);
}

/// <summary>
/// The computer harness: the agent sees and drives the apps on its sandbox's desktop. Registering it is the whole
/// setup on the agent side (<c>config.WithToolHarness&lt;ComputerToolHarness&gt;()</c>); the desktop is part of the
/// sandbox request (<c>WithSandbox(...)</c> with <see cref="HPD.Agent.Sandbox.Desktop.SandboxDesktop"/>), the way the
/// coding harness's workspace is.
/// </summary>
/// <remarks>
/// The harness brings its own plumbing: <see cref="ComputerDesktops"/>, the agent resource that starts the helper in the
/// sandbox on first use and stops it with the agent. Its functions are building blocks for plans as much as for the
/// model: one result shape each, refs that last for the session, and evidence kept on every value.
/// </remarks>
[ToolHarnessAgentResource(typeof(ComputerDesktops))]
[Collapse("Contains tools for seeing and driving the apps on the sandbox's desktop.")]
public partial class ComputerToolHarness
{
    private readonly IConfig<ComputerHarnessConfig> _config;


    /// <summary>Creates the harness with its bound settings.</summary>
    public ComputerToolHarness(IConfig<ComputerHarnessConfig> config) =>
        _config = config ?? throw new ArgumentNullException(nameof(config));

    /// <summary>Reads the desktop: windows, a window's tree, matching elements, an element's properties, text or table cells.</summary>
    // Synchronous only, every action: a read is bounded by ObserveTimeout and its result is what the next step needs.
    // Background would make it an operation whose answer arrives as a notification; model choice would wrap every call's
    // arguments in an invocation envelope. Neither buys anything for a read that returns in milliseconds to seconds.
    [AIFunction(ReadOnly = true, Replay = ReplayPolicy.Idempotent, InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly)]
    [Description(
        "Reads the apps on the desktop through accessibility; changes nothing. windows lists window refs (w1). To find a " +
        "control, prefer find (role, name, text, state) or a narrowed tree: query, interactive, root (an element ref or " +
        "\"focused\") and maxDepth keep the answer small; widen only when the target is missing. After the desktop " +
        "changes, tree with changes: true returns only what was added, changed or removed. read, text and table read one " +
        "element live. Refs (e12) last for the session; an element that is gone, or a ref that has aged out, is reported " +
        "stale. A value that could not be read is listed under unknown, never shown as empty.")]
    public async Task<ObserveResult> Observe(
        [Description("What to read, chosen by its action.")] ObserveRequest request,
        FunctionExecutionContext context = null!,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var settings = _config.For(context);
        var (session, error) = await SessionAsync(context, settings, cancellationToken).ConfigureAwait(false);
        if (session is null) return new ObserveResult { Ok = false, Error = error };
        return await ComputerObserver.RunAsync(session.Desktop.Accessibility, session.Observed, request, settings.ToObserveOptions(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The run's computer session, or why there is none (no sandbox, no harness resource, the helper did not start).</summary>
    private static async Task<(ComputerSession? Session, ComputerError? Error)> SessionAsync(FunctionExecutionContext context, ComputerHarnessConfig settings, CancellationToken ct)
    {
        if (context.GetAgentResource<ComputerDesktops>() is not { } desktops)
            return (null, new ComputerError("not_configured", "The computer harness's desktop resource is not registered for this agent."));
        if (!context.RuntimeCapabilities.TryGet<ISandboxSession>(out var sandbox))
            return (null, new ComputerError("no_sandbox", "This run has no sandbox, so it has no desktop.",
                "The host configures one with WithSandbox(...) and a desktop request (SandboxDesktop.WithLinuxDesktop or WithHostDesktop)."));
        try
        {
            return (await desktops.GetSessionAsync(sandbox, settings.ToBindingOptions(), ct).ConfigureAwait(false), null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (null, new ComputerError("helper_unavailable", $"The desktop's helper did not start: {e.Message}",
                "The next call tries again; if it keeps failing, the sandbox's desktop is not ready."));
        }
    }
}

/// <summary>
/// Registers the harness's JSON contracts when the assembly loads: tool results, and its settings records
/// (<see cref="DesktopApp"/>), which a configuration can read before any harness type is touched.
/// </summary>
internal static class ComputerHarnessModule
{
#pragma warning disable CA2255 // a library registering its own source-generated JSON contracts on load is the intended use
    [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register() => HpdAgentJsonUtilities.RegisterTypeInfoResolver(ComputerToolHarnessJsonContext.Default);
}
