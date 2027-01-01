using System.Collections.Frozen;
using System.Collections.Immutable;

namespace HPD.Agent.ToolHarness.Coding.Debugging;

[Flags]
public enum DebugTargetKind
{
    None = 0,
    Executable = 1,
    SourceFile = 2,
    ProjectDirectory = 4,
    Module = 8,
    Process = 16
}

[Flags]
public enum DebugAdapterProgramKind
{
    None = 0,
    SourceFile = 1,
    ExecutableFile = 2,
    ProjectDirectory = 4
}

/// <summary>What a debugger needs from the place it runs in, beside its program. Where it is missing the debugger is not offered.</summary>
[Flags]
public enum DebugAdapterNeeds
{
    None = 0,

    /// <summary>It reads the program through <c>/proc</c>, and does not find it when that has other process numbers.</summary>
    ProcessNumbers = 1,

    /// <summary>Its parts talk to each other over Unix sockets, except on Windows, and wait for ever without them.</summary>
    UnixSockets = 2,

    /// <summary>Its parts talk to each other over a port on this machine, which a sandbox on macOS does not let them open.</summary>
    LocalPorts = 4,

    /// <summary>It makes named pipes for the program, which a sandbox on Windows does not let it.</summary>
    NamedPipes = 8
}

/// <summary>
/// What connects to a debugger that listens on a port. A port in a sandbox or container cannot be reached from outside, so it runs beside the
/// debugger, finds the port it chose, and speaks for it over input and output. Each is written in what its debugger needs anyway.
/// </summary>
public enum DebugPortRelay
{
    /// <summary>For a debugger that names <c>127.0.0.1:port</c> when it listens, and has the program's output in its own protocol.</summary>
    Shell,

    /// <summary>For Ruby's debugger, whose program writes to the debugger's own streams.</summary>
    Ruby,

    /// <summary>For the JavaScript debugger, which debugs the program over a second connection.</summary>
    JavaScript
}

/// <summary>A debugger that listens on a port instead of using input and output.</summary>
/// <param name="Relay">What connects to it.</param>
/// <param name="Arguments">The arguments that make it listen: only for this machine, on a free port that it chooses.</param>
public sealed record DebugAdapterPort(DebugPortRelay Relay, IReadOnlyList<string> Arguments);

public sealed record DebugAdapterProvenance
{
    public required string PackageId { get; init; }
    public required string PackageVersion { get; init; }
    public required string AssemblyName { get; init; }
    public string? ClaimedSignatureIdentity { get; init; }
}

public enum DebugAdapterTrustLevel
{
    Denied,
    Untrusted,
    Trusted
}

public sealed record DebugAdapterTrustDecision
{
    public required DebugAdapterTrustLevel TrustLevel { get; init; }
    public string? VerifiedSignatureIdentity { get; init; }
    public required string PolicyRevision { get; init; }
    public required string ReasonCode { get; init; }
}

public sealed record DebugAdapterDescriptor
{
    public required string Id { get; init; }
    public required IReadOnlyList<string> Languages { get; init; }
    public required IReadOnlyList<string> FileExtensions { get; init; }
    public required IReadOnlyList<string> RootMarkers { get; init; }
    public required DebugTargetKind TargetKinds { get; init; }
    public DebugAdapterProgramKind ProgramKinds { get; init; }
    public IReadOnlyList<string> CommandHints { get; init; } = [];
    public IReadOnlyList<string> ArgumentHints { get; init; } = [];

    /// <summary>The port it listens on; null when it speaks over its input and output.</summary>
    public DebugAdapterPort? Port { get; init; }

    public DebugAdapterNeeds Needs { get; init; }

    /// <summary>The arguments that show it is there and starts.</summary>
    public IReadOnlyList<string> ProbeArguments { get; init; } = ["--version"];
    public int Priority { get; init; }
    public bool EnabledByDefault { get; init; } = true;
    public bool Experimental { get; init; }
    public required DebugAdapterProvenance Provenance { get; init; }
}

public delegate IDebugAdapterFactory DebugAdapterFactoryResolver(IServiceProvider services);

public sealed record DebugAdapterCatalogEntry
{
    public required DebugAdapterDescriptor Descriptor { get; init; }
    public required DebugAdapterFactoryResolver FactoryResolver { get; init; }
}

public interface IDebugAdapterCatalogProvider
{
    IEnumerable<DebugAdapterCatalogEntry> GetEntries();
}

public enum DebugAdapterCatalogFailureAction
{
    FailStartup,
    DisableExternalEntry
}

public interface IDebugAdapterCatalogFailurePolicy
{
    DebugAdapterCatalogFailureAction OnFactoryResolutionFailure(
        DebugAdapterDescriptor descriptor,
        Exception exception);
}

public sealed class FailStartupDebugAdapterCatalogFailurePolicy : IDebugAdapterCatalogFailurePolicy
{
    public DebugAdapterCatalogFailureAction OnFactoryResolutionFailure(
        DebugAdapterDescriptor descriptor,
        Exception exception) => DebugAdapterCatalogFailureAction.FailStartup;
}

public sealed record DebugAdapterCatalogDiagnostic(
    string AdapterId,
    string PackageId,
    string ReasonCode);

public sealed class DebugAdapterCatalog
{
    private readonly IReadOnlyDictionary<string, DebugAdapterCatalogEntry> _entries;
    private readonly IReadOnlyDictionary<string, IDebugAdapterFactory> _factories;
    private readonly IReadOnlyList<DebugAdapterCatalogEntry> _all;

    private readonly IReadOnlyList<DebugAdapterCatalogDiagnostic> _diagnostics;

    public DebugAdapterCatalog(
        IEnumerable<IDebugAdapterCatalogProvider> providers,
        IServiceProvider services,
        IDebugAdapterCatalogFailurePolicy? failurePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(services);
        var entries = new Dictionary<string, DebugAdapterCatalogEntry>(StringComparer.Ordinal);
        var factories = new Dictionary<string, IDebugAdapterFactory>(StringComparer.Ordinal);
        var diagnostics = new List<DebugAdapterCatalogDiagnostic>();
        failurePolicy ??= new FailStartupDebugAdapterCatalogFailurePolicy();
        var builtInAssemblyName = typeof(DebugAdapterCatalog).Assembly.GetName().Name;
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            foreach (var entry in provider.GetEntries())
            {
                ArgumentNullException.ThrowIfNull(entry);
                var frozenEntry = DebugAdapterCatalogSnapshot.Freeze(entry);
                if (!entries.TryAdd(frozenEntry.Descriptor.Id, frozenEntry))
                {
                    var existing = entries[frozenEntry.Descriptor.Id].Descriptor.Provenance;
                    throw new InvalidOperationException(
                        $"Debug adapter id '{frozenEntry.Descriptor.Id}' is provided by both '{existing.PackageId}' and '{frozenEntry.Descriptor.Provenance.PackageId}'.");
                }

                try
                {
                    factories.Add(frozenEntry.Descriptor.Id, frozenEntry.FactoryResolver(services)
                        ?? throw new InvalidOperationException("The factory resolver returned null."));
                }
                catch (Exception exception)
                {
                    var isBuiltIn = string.Equals(
                        frozenEntry.Descriptor.Provenance.AssemblyName,
                        builtInAssemblyName,
                        StringComparison.Ordinal);
                    if (!isBuiltIn && failurePolicy.OnFactoryResolutionFailure(frozenEntry.Descriptor, exception) == DebugAdapterCatalogFailureAction.DisableExternalEntry)
                    {
                        entries.Remove(frozenEntry.Descriptor.Id);
                        diagnostics.Add(new(
                            frozenEntry.Descriptor.Id,
                            frozenEntry.Descriptor.Provenance.PackageId,
                            "EXTERNAL_FACTORY_RESOLUTION_FAILED"));
                        continue;
                    }
                    throw new InvalidOperationException(
                        $"Debug adapter factory resolution failed for '{frozenEntry.Descriptor.Id}' from package '{frozenEntry.Descriptor.Provenance.PackageId}'.",
                        exception);
                }
            }
        }
        _entries = entries.ToFrozenDictionary(StringComparer.Ordinal);
        _factories = factories.ToFrozenDictionary(StringComparer.Ordinal);
        _all = entries.Values.ToImmutableArray();
        _diagnostics = diagnostics.ToImmutableArray();
    }

    public IReadOnlyList<DebugAdapterCatalogEntry> Entries => _all;
    public IReadOnlyList<DebugAdapterCatalogDiagnostic> Diagnostics => _diagnostics;

    public bool TryGet(string id, out DebugAdapterCatalogEntry entry)
        => _entries.TryGetValue(id, out entry!);

    public IDebugAdapterFactory GetFactory(string id)
        => _factories.TryGetValue(id, out var factory)
            ? factory
            : throw new KeyNotFoundException($"No debug adapter with id '{id}' is registered.");
}

internal static class DebugAdapterCatalogSnapshot
{
    public static DebugAdapterCatalogEntry Freeze(DebugAdapterCatalogEntry entry) => entry with
    {
        Descriptor = entry.Descriptor with
        {
            Languages = entry.Descriptor.Languages.ToImmutableArray(),
            FileExtensions = entry.Descriptor.FileExtensions.ToImmutableArray(),
            RootMarkers = entry.Descriptor.RootMarkers.ToImmutableArray(),
            CommandHints = entry.Descriptor.CommandHints.ToImmutableArray(),
            ArgumentHints = entry.Descriptor.ArgumentHints.ToImmutableArray(),
            Port = entry.Descriptor.Port is { } port ? port with { Arguments = port.Arguments.ToImmutableArray() } : null,
            ProbeArguments = entry.Descriptor.ProbeArguments.ToImmutableArray()
        }
    };
}

public static class DebugAdapterFactoryResolution
{
    public static T GetRequired<T>(IServiceProvider services) where T : class
        => services.GetService(typeof(T)) as T
            ?? throw new InvalidOperationException($"Required debug adapter factory service '{typeof(T).FullName}' is not registered.");
}
