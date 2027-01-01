using System.Text.Json;
using System.Collections.Immutable;
using HPD.Agent.Middleware;
using HPD.Agent.Security;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

public enum DebugAdapterAvailabilityKind { Available, Unavailable }

public sealed record DebugAdapterAvailability(
    DebugAdapterAvailabilityKind Kind,
    string? Version = null,
    string? SafeReasonCode = null);

public sealed record DebugAdapterResolutionContext
{
    public required string WorkspaceRoot { get; init; }
    public required string EnvironmentId { get; init; }
    public required long EnvironmentRevision { get; init; }
    public required string TargetPlatform { get; init; }
    public required long PolicyRevision { get; init; }
    public string AuthorizationScope { get; init; } = "debug.adapter.launch";
    public IReadOnlyDictionary<string, string?> FilteredEnvironment { get; init; }
        = ImmutableDictionary<string, string?>.Empty;
    public RuntimeProcessExecutionBinding? ProcessExecution { get; init; }
    /// <summary>The agent's folders, to look for the project's own adapter.</summary>
    public RuntimeWorkspaceBinding? Workspace { get; init; }
    /// <summary>The directory of what is debugged; the project's own adapter is looked for from there up. The workspace root when null.</summary>
    public string? ProjectDirectory { get; init; }
    public ProcessIsolationPolicy ProcessSandbox { get; init; } = ProcessIsolationPolicy.Default;
    public required DebugAdapterTrustDecision TrustDecision { get; init; }
}

/// <summary>The program that is started; the debug protocol goes over its input and output.</summary>
public sealed record DebugAdapterTransportPlan
{
    public required string Command { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
}

public sealed record DebugAdapterToolProvenance
{
    public required DebugAdapterToolSearchScope SearchScope { get; init; }
    public required string ProcessProviderId { get; init; }
    public required string LocationIdentity { get; init; }
    public string? PackageId { get; init; }
    public string? PackageVersion { get; init; }
    public string? ContentDigest { get; init; }
}

/// <summary>Trusted inputs used to create one adapter launch plan.</summary>
public sealed record DebugLaunchContext
{
    public required DebugAdapterResolutionContext Resolution { get; init; }
    public required string Target { get; init; }
    /// <summary>Gets the canonical directory in which the adapter process runs.</summary>
    public required string WorkingDirectory { get; init; }
    public required JsonElement Configuration { get; init; }
}

/// <summary>Trusted inputs used to create one adapter attach plan.</summary>
public sealed record DebugAttachContext
{
    public required DebugAdapterResolutionContext Resolution { get; init; }
    public string? ProcessId { get; init; }
    /// <summary>Gets the canonical directory in which the adapter process runs.</summary>
    public required string WorkingDirectory { get; init; }
    public required JsonElement Configuration { get; init; }
}

/// <summary>Describes the user-approved semantic reason a debug tree was started.</summary>
public enum DebugSemanticStartKind
{
    /// <summary>The adapter launches the requested program directly.</summary>
    DirectLaunch,

    /// <summary>The user explicitly requested attachment to an existing target.</summary>
    ExplicitAttach,

    /// <summary>A semantic launch owns a host process and internally attaches to its debuggee.</summary>
    HostedLaunchAttach
}

/// <summary>Describes the DAP request used to start one protocol session.</summary>
public enum DebugAdapterStartMethod
{
    /// <summary>The adapter receives a DAP <c>launch</c> request.</summary>
    Launch,

    /// <summary>The adapter receives a DAP <c>attach</c> request.</summary>
    Attach
}

/// <summary>Trusted, fully resolved input for starting one debug-adapter protocol session.</summary>
public sealed record DebugAdapterStartPlan
{
    /// <summary>Gets the DAP start request represented by this plan.</summary>
    public required DebugAdapterStartMethod Method { get; init; }

    /// <summary>Whether the program is started with a DAP <c>attach</c> request, because the adapter has already loaded it.</summary>
    public bool AttachesToStart { get; init; }

    /// <summary>The function at which the program stops at its start, for an adapter that itself stops before there is anything to look at.</summary>
    public string? EntryFunction { get; init; }

    public required string AdapterId { get; init; }
    public required string EnvironmentId { get; init; }
    public required long EnvironmentRevision { get; init; }
    public required long PolicyRevision { get; init; }
    public required DebugAdapterProvenance PackageProvenance { get; init; }
    public required DebugAdapterTrustDecision TrustDecision { get; init; }
    public RuntimeProcessExecutionBinding? ProcessExecution { get; init; }
    public ProcessIsolationPolicy ProcessSandbox { get; init; } = ProcessIsolationPolicy.Default;
    public TargetHandle<ExecutionUnit>? ExecutionTarget { get; init; }
    public required string CanonicalWorkingDirectory { get; init; }
    /// <summary>The directory the project's own adapter was looked for from.</summary>
    public string? ProjectDirectory { get; init; }
    public required string AuthorizationScope { get; init; }
    public required IReadOnlyDictionary<string, string?> FilteredEnvironment { get; init; }
    public required DebugAdapterTransportPlan Transport { get; init; }
    public string? ResolvedCommand { get; init; }
    public IReadOnlyList<string> CommandArguments { get; init; } = [];
    public DebugAdapterToolSearchScope? ToolSearchScope { get; init; }
    public string? ProcessProviderId { get; init; }
    public DebugAdapterToolProvenance? ToolProvenance { get; init; }
    public required JsonElement Arguments { get; init; }

    /// <summary>
    /// Whether the breakpoints must be set before the program is started, because the adapter runs it as soon as it is asked to instead of
    /// waiting until it is configured.
    /// </summary>
    public bool StartsAtOnce { get; init; }
}

public interface IDebugAdapterFactory
{
    ValueTask<DebugAdapterAvailability> ProbeAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default);

    ValueTask<DebugAdapterStartPlan> CreateLaunchPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugLaunchContext context,
        CancellationToken cancellationToken = default);

    ValueTask<DebugAdapterStartPlan> CreateAttachPlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugAttachContext context,
        CancellationToken cancellationToken = default);
}

public sealed class StandardDebugAdapterFactory : IDebugAdapterFactory
{
    private readonly IDebugAdapterToolResolver _toolResolver;
    private readonly IDebugWorkspaceCanonicalizer _workspaceCanonicalizer;

    public StandardDebugAdapterFactory(
        IDebugAdapterToolResolver toolResolver,
        IDebugWorkspaceCanonicalizer? workspaceCanonicalizer = null)
    {
        _toolResolver = toolResolver;
        _workspaceCanonicalizer = workspaceCanonicalizer ?? new LexicalDebugWorkspaceCanonicalizer();
    }

    public async ValueTask<DebugAdapterAvailability> ProbeAsync(DebugAdapterDescriptor descriptor, DebugAdapterResolutionContext context, CancellationToken cancellationToken = default)
    {
        var resolution = await _toolResolver.ResolveAsync(descriptor, context, cancellationToken).ConfigureAwait(false);
        if (!resolution.Available)
            return new(DebugAdapterAvailabilityKind.Unavailable, resolution.Version, resolution.SafeReasonCode);
        return await FindMissingAsync(descriptor, context, cancellationToken).ConfigureAwait(false) is { } missing
            ? new(DebugAdapterAvailabilityKind.Unavailable, SafeReasonCode: missing)
            : new(DebugAdapterAvailabilityKind.Available, resolution.Version, resolution.SafeReasonCode);
    }

    /// <summary>The adapter listens on a port, and other programs of the machine could connect to it and run code as the agent.</summary>
    internal const string OpenToOthers = "ADAPTER_PORT_OPEN_TO_OTHERS";

    /// <summary>The adapter reads its program through <c>/proc</c>, which has other process numbers here.</summary>
    internal const string CannotSeeProcesses = "ADAPTER_CANNOT_SEE_PROCESSES";

    /// <summary>Programs may not use Unix sockets among each other here.</summary>
    internal const string CannotUseSockets = "ADAPTER_CANNOT_USE_SOCKETS";

    /// <summary>Programs may not open a port here, not even one for themselves.</summary>
    internal const string CannotOpenPorts = "ADAPTER_CANNOT_OPEN_PORTS";

    private static async ValueTask<string?> FindMissingAsync(
        DebugAdapterDescriptor descriptor, DebugAdapterResolutionContext context, CancellationToken cancellationToken)
    {
        if (IsOpenToOthers(descriptor, context))
            return OpenToOthers;
        if (context.ProcessExecution is null)
            return null;
        var processes = context.ProcessExecution with { Isolation = context.ProcessSandbox };
        if (descriptor.Needs.HasFlag(DebugAdapterNeeds.ProcessNumbers) &&
            !await EnvironmentPrograms.CanSeeProcessesAsync(processes, context.WorkspaceRoot, cancellationToken).ConfigureAwait(false))
            return CannotSeeProcesses;
        if (descriptor.Needs.HasFlag(DebugAdapterNeeds.LocalPorts) &&
            await EnvironmentPrograms.ArePortsForbiddenAsync(processes, context.WorkspaceRoot, cancellationToken).ConfigureAwait(false))
            return CannotOpenPorts;
        return descriptor.Needs.HasFlag(DebugAdapterNeeds.UnixSockets) &&
            await EnvironmentPrograms.AreUnixSocketsForbiddenAsync(processes, context.WorkspaceRoot, place: null, cancellationToken).ConfigureAwait(false)
                ? CannotUseSockets
                : null;
    }

    // A container has a network of its own. On the application's own machine only a sandbox on Linux has, and only without all of the internet.
    internal static bool IsOpenToOthers(DebugAdapterDescriptor descriptor, DebugAdapterResolutionContext context) =>
        descriptor.Port is not null &&
        context.ProcessExecution?.ProcessProvider.ProviderId.Value == EnvironmentPrograms.HostProcesses &&
        (!OperatingSystem.IsLinux() || context.ProcessSandbox.Mode != ProcessIsolationMode.Isolated ||
            context.ProcessSandbox.Network.Mode == NetworkEgressMode.Unrestricted);

    public ValueTask<DebugAdapterStartPlan> CreateLaunchPlanAsync(DebugAdapterDescriptor descriptor, DebugLaunchContext context, CancellationToken cancellationToken = default)
        => CreatePlanAsync(
            descriptor, context.Resolution, context.WorkingDirectory,
            context.Configuration, DebugAdapterStartMethod.Launch, cancellationToken);

    public ValueTask<DebugAdapterStartPlan> CreateAttachPlanAsync(DebugAdapterDescriptor descriptor, DebugAttachContext context, CancellationToken cancellationToken = default)
        => CreatePlanAsync(
            descriptor, context.Resolution, context.WorkingDirectory,
            context.Configuration, DebugAdapterStartMethod.Attach, cancellationToken);

    private async ValueTask<DebugAdapterStartPlan> CreatePlanAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        string workingDirectory,
        JsonElement configuration,
        DebugAdapterStartMethod method,
        CancellationToken cancellationToken)
    {
        if (context.TrustDecision.TrustLevel != DebugAdapterTrustLevel.Trusted)
            throw new InvalidOperationException("A debug adapter start plan requires a trusted adapter package.");
        var resolution = await _toolResolver.ResolveAsync(descriptor, context, cancellationToken).ConfigureAwait(false);
        if (!resolution.Available || string.IsNullOrWhiteSpace(resolution.Command) || resolution.SearchScope is null || string.IsNullOrWhiteSpace(resolution.ProcessProviderId))
            throw new InvalidOperationException($"Debug adapter '{descriptor.Id}' is unavailable ({resolution.SafeReasonCode ?? "UNKNOWN"}).");
        var processExecution = context.ProcessExecution
            ?? throw new InvalidOperationException("A process-backed adapter requires the captured runtime process binding.");
        if (IsOpenToOthers(descriptor, context))
            throw new InvalidOperationException($"Debug adapter '{descriptor.Id}' is unavailable ({OpenToOthers}).");
        ImmutableArray<string> launchArguments = [.. resolution.LaunchArguments ?? descriptor.ArgumentHints, .. descriptor.Port?.Arguments ?? []];
        var transport = new DebugAdapterTransportPlan { Command = resolution.Command, Arguments = launchArguments };
        return new()
        {
            Method = method,
            AdapterId = descriptor.Id,
            EnvironmentId = context.EnvironmentId,
            EnvironmentRevision = context.EnvironmentRevision,
            PolicyRevision = context.PolicyRevision,
            PackageProvenance = descriptor.Provenance,
            TrustDecision = context.TrustDecision,
            ProcessExecution = processExecution,
            ProcessSandbox = context.ProcessSandbox,
            ExecutionTarget = processExecution.ExecutionTarget,
            ProjectDirectory = context.ProjectDirectory,
            CanonicalWorkingDirectory = _workspaceCanonicalizer.Canonicalize(
                workingDirectory,
                context.TargetPlatform),
            AuthorizationScope = context.AuthorizationScope,
            FilteredEnvironment = FreezeEnvironment(context),
            Transport = descriptor.Port is { } port ? Adapters.DebugPortRelays.Through(port.Relay, transport) : transport,
            ResolvedCommand = resolution.Command,
            CommandArguments = launchArguments,
            ToolSearchScope = resolution.SearchScope.Value,
            ProcessProviderId = resolution.ProcessProviderId,
            ToolProvenance = new()
            {
                SearchScope = resolution.SearchScope.Value,
                ProcessProviderId = resolution.ProcessProviderId,
                LocationIdentity = resolution.LocationIdentity ?? resolution.Command,
                PackageId = resolution.PackageId,
                PackageVersion = resolution.PackageVersion,
                ContentDigest = resolution.ContentDigest
            },
            Arguments = configuration.Clone()
        };
    }

    private static IReadOnlyDictionary<string, string?> FreezeEnvironment(DebugAdapterResolutionContext context)
        => context.FilteredEnvironment.ToImmutableDictionary(
            context.TargetPlatform.StartsWith("win", StringComparison.OrdinalIgnoreCase)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
}
