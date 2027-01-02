using System.Text;
using System.Collections.Frozen;
using System.Collections.Immutable;
using HPD.Environment.Contracts;
using HPD.Agent.Middleware;
using HPD.Agent.Security;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

public enum DebugAdapterToolSearchScope
{
    WorkspaceLocal,
    PackageManaged,
    ManagedAssembly,
    GlobalCommand
}

public sealed record DebugAdapterToolResolution(
    bool Available,
    string? Command = null,
    string? Version = null,
    string? SafeReasonCode = null,
    DebugAdapterToolSearchScope? SearchScope = null,
    string? ProcessProviderId = null,
    string? LocationIdentity = null,
    string? PackageId = null,
    string? PackageVersion = null,
    string? ContentDigest = null,
    IReadOnlyList<string>? LaunchArguments = null);

public sealed record DebugAdapterToolCandidate
{
    public required string Command { get; init; }
    public required IReadOnlyList<string> ProbeArguments { get; init; }
    public required DebugAdapterToolSearchScope SearchScope { get; init; }
    public required string LocationIdentity { get; init; }
    public string? PackageId { get; init; }
    public string? PackageVersion { get; init; }
    public string? ContentDigest { get; init; }
    public IReadOnlyList<string> LaunchArguments { get; init; } = [];
}

public interface IDebugAdapterToolSearchPolicy
{
    /// <summary>The programs to try, the preferred one first.</summary>
    ValueTask<IReadOnlyList<DebugAdapterToolCandidate>> GetApprovedCandidatesAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>Tries the project's own program first, since a project depends on its version, then the one on the environment's <c>PATH</c>.</summary>
public sealed class CatalogCommandDebugAdapterToolSearchPolicy : IDebugAdapterToolSearchPolicy
{
    public async ValueTask<IReadOnlyList<DebugAdapterToolCandidate>> GetApprovedCandidatesAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        var commands = descriptor.CommandHints.Where(command => !string.IsNullOrWhiteSpace(command)).ToArray();
        IReadOnlyList<string> own = context is { ProcessExecution: { } processes, Workspace: { } workspace } && commands.Length > 0
            ? await EnvironmentPrograms.FindAsync(processes, workspace, commands, context.ProjectDirectory ?? context.WorkspaceRoot, onPath: false, cancellationToken)
                .ConfigureAwait(false)
            : [];
        IReadOnlyList<string> shared = commands;
        // Windows starts a program by its bare name only when it is an .exe, and many are a .cmd or .bat.
        if (context is { ProcessExecution: { } windows, Workspace: { } folders } && commands.Length > 0 && EnvironmentPrograms.OnWindows(windows))
            shared = (await EnvironmentPrograms.FindAsync(
                    windows, folders, commands, context.ProjectDirectory ?? context.WorkspaceRoot, onPath: true, cancellationToken).ConfigureAwait(false))
                .Except(own, StringComparer.OrdinalIgnoreCase).ToArray();
        return own.Select(command => (command, DebugAdapterToolSearchScope.WorkspaceLocal))
            .Concat(shared.Select(command => (command, DebugAdapterToolSearchScope.GlobalCommand)))
            .Select(tool => new DebugAdapterToolCandidate
            {
                Command = tool.command,
                ProbeArguments = descriptor.ProbeArguments,
                SearchScope = tool.Item2,
                LocationIdentity = tool.command,
                PackageId = descriptor.Provenance.PackageId,
                PackageVersion = descriptor.Provenance.PackageVersion,
                LaunchArguments = descriptor.ArgumentHints.ToImmutableArray()
            })
            .ToImmutableArray();
    }
}

public sealed record ConfiguredDebugAdapterToolLocation
{
    public required string AdapterId { get; init; }
    public required string Command { get; init; }
    public required IReadOnlyList<string> ProbeArguments { get; init; }
    public required DebugAdapterToolSearchScope SearchScope { get; init; }
    public required string LocationIdentity { get; init; }
    public string? PackageId { get; init; }
    public string? PackageVersion { get; init; }
    public string? ContentDigest { get; init; }
    public IReadOnlyList<string> LaunchArguments { get; init; } = [];
}

/// <summary>
/// Materializes only locations explicitly approved by the host. It performs no host-filesystem or
/// process-global PATH discovery; the selected HPD Environment remains authoritative during probing.
/// </summary>
public sealed class ConfiguredDebugAdapterToolSearchPolicy : IDebugAdapterToolSearchPolicy
{
    private readonly IReadOnlyDictionary<string, ImmutableArray<DebugAdapterToolCandidate>> _candidates;

    public ConfiguredDebugAdapterToolSearchPolicy(IEnumerable<ConfiguredDebugAdapterToolLocation> locations)
    {
        ArgumentNullException.ThrowIfNull(locations);
        _candidates = locations
            .Select(Validate)
            .GroupBy(location => location.AdapterId, StringComparer.Ordinal)
            .ToFrozenDictionary(
                group => group.Key,
                group => group.Select(location => new DebugAdapterToolCandidate
                {
                    Command = location.Command,
                    ProbeArguments = location.ProbeArguments.ToImmutableArray(),
                    SearchScope = location.SearchScope,
                    LocationIdentity = location.LocationIdentity,
                    PackageId = location.PackageId,
                    PackageVersion = location.PackageVersion,
                    ContentDigest = location.ContentDigest,
                    LaunchArguments = location.LaunchArguments.ToImmutableArray()
                }).ToImmutableArray(),
                StringComparer.Ordinal);
    }

    public ValueTask<IReadOnlyList<DebugAdapterToolCandidate>> GetApprovedCandidatesAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
        => new(_candidates.TryGetValue(descriptor.Id, out var candidates) ? candidates : []);

    private static ConfiguredDebugAdapterToolLocation Validate(ConfiguredDebugAdapterToolLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        if (string.IsNullOrWhiteSpace(location.AdapterId) || string.IsNullOrWhiteSpace(location.Command) ||
            string.IsNullOrWhiteSpace(location.LocationIdentity) || location.Command.Contains('\0') ||
            location.LocationIdentity.Contains('\0') || location.ProbeArguments.Any(argument => argument.Contains('\0')))
            throw new ArgumentException("Configured debug adapter locations must contain bounded nonblank identities without NUL characters.", nameof(location));
        if (location.LocationIdentity.Length > 1024 || location.Command.Length > 1024 || location.ProbeArguments.Count > 32)
            throw new ArgumentException("Configured debug adapter location exceeds the supported bounds.", nameof(location));
        if (location.LaunchArguments.Count > 64 || location.LaunchArguments.Any(argument => argument.Contains('\0')))
            throw new ArgumentException("Configured debug adapter launch arguments exceed the supported bounds.", nameof(location));
        return location with
        {
            ProbeArguments = location.ProbeArguments.ToArray(),
            LaunchArguments = location.LaunchArguments.ToArray()
        };
    }
}

public interface IDebugAdapterToolResolver
{
    ValueTask<DebugAdapterToolResolution> ResolveAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default);
}

public sealed class EnvironmentDebugAdapterToolResolver : IDebugAdapterToolResolver
{
    private const int MaxVersionBytes = 4096;

    // The first start of a large program from a cold disk takes several seconds.
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);
    private readonly IDebugAdapterToolSearchPolicy _searchPolicy;

    public EnvironmentDebugAdapterToolResolver(IDebugAdapterToolSearchPolicy? searchPolicy = null)
        => _searchPolicy = searchPolicy ?? new CatalogCommandDebugAdapterToolSearchPolicy();

    public async ValueTask<DebugAdapterToolResolution> ResolveAsync(
        DebugAdapterDescriptor descriptor,
        DebugAdapterResolutionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(context);
        if (context.TrustDecision.TrustLevel != DebugAdapterTrustLevel.Trusted)
            return new(false, SafeReasonCode: "ADAPTER_PACKAGE_NOT_TRUSTED");
        if (context.ProcessExecution is null)
            return new(false, SafeReasonCode: "PROCESS_EXECUTION_BINDING_UNAVAILABLE");

        bool late = false, there = false;
        IReadOnlyDictionary<string, string> variables = EnvironmentPrograms.OnWindows(context.ProcessExecution)
            ? await EnvironmentPrograms.WindowsVariablesAsync(
                context.ProcessExecution with { Commands = context.ProcessExecution.Commands with { Isolation = context.ProcessSandbox } }, context.WorkspaceRoot, cancellationToken).ConfigureAwait(false)
            : new Dictionary<string, string>();
        foreach (var candidate in await _searchPolicy.GetApprovedCandidatesAsync(descriptor, context, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(candidate.Command))
                continue;
            there |= Path.IsPathRooted(candidate.Command);
            try
            {
                var result = await context.ProcessExecution.Commands.Processes.RunAsync(
                    CreateProbeSpec(
                        context.ProcessExecution.Commands.Target,
                        variables,
                        candidate,
                        context.WorkspaceRoot,
                        context.ProcessSandbox),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result.Violations.Count != 0)
                    return new(false, SafeReasonCode: "ADAPTER_PROBE_DENIED_BY_ENVIRONMENT_POLICY");
                late |= result.CompletionKind == ProcessCompletionKind.TimedOut;
                if (result.ExitCode != 0 || result.CompletionKind is ProcessCompletionKind.FailedToStart or ProcessCompletionKind.TimedOut or ProcessCompletionKind.Faulted)
                    continue;
                return new(
                    true,
                    candidate.Command,
                    ReadSafeVersion(result.Output),
                    SearchScope: candidate.SearchScope,
                    ProcessProviderId: context.ProcessExecution.Commands.Processes.ProviderId.Value,
                    LocationIdentity: candidate.LocationIdentity,
                    PackageId: candidate.PackageId,
                    PackageVersion: candidate.PackageVersion,
                    ContentDigest: candidate.ContentDigest,
                    LaunchArguments: candidate.LaunchArguments);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Missing and broken candidates are ordinary negative availability.
            }
        }
        return new(false, SafeReasonCode: late ? "ADAPTER_DID_NOT_ANSWER" : there ? "ADAPTER_DOES_NOT_START" : "ADAPTER_COMMAND_NOT_AVAILABLE");
    }

    private static ProcessInvocationSpec CreateProbeSpec(
        TargetHandle<ExecutionUnit> target,
        IReadOnlyDictionary<string, string> variables,
        DebugAdapterToolCandidate candidate,
        string workspaceRoot,
        ProcessIsolationPolicy processSandbox) => new()
    {
        Target = target,
        Command = new ProcessCommandSpec
        {
            FileName = candidate.Command,
            Arguments = candidate.ProbeArguments,
            WorkingDirectory = workspaceRoot,
            Environment = variables.ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value),
        },
        Io = new ProcessIoSpec
        {
            StandardOutput = new ProcessOutputSpec { Capture = true, Stream = false, MaxCapturedBytes = MaxVersionBytes },
            StandardError = new ProcessOutputSpec { Capture = true, Stream = false, MaxCapturedBytes = MaxVersionBytes }
        },
        Policy = ProcessInvocationPolicy.Default with { Timeout = ProbeTimeout, OutputDrainTimeout = TimeSpan.FromSeconds(1) },
        Isolation = processSandbox,
        ObservationRetention = ObservationRetentionPolicy.ResultAndDiagnostics
    };

    private static string? ReadSafeVersion(ProcessCapturedOutput output)
    {
        var bytes = output.Stdout.CapturedBytes.IsEmpty ? output.Stderr.CapturedBytes : output.Stdout.CapturedBytes;
        if (bytes.IsEmpty)
            return null;
        var firstLine = Encoding.UTF8.GetString(bytes.Span).Trim()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return firstLine is null ? null : firstLine[..Math.Min(firstLine.Length, 256)];
    }
}
