using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using HPD.Agent;
using HPD.Agent.Middleware;

namespace HPDOS.ToolHarnesses.Middleware;

/// <summary>Agent-owned registry of language-server services keyed by workspace and server configuration.</summary>
[ToolHarnessAgentResource(typeof(LanguageServerWorkspaceRegistry))]
public interface ILanguageServerWorkspaceRegistry : IAsyncDisposable
{
    /// <summary>Acquires an execution-owned reference to the matching Agent-owned service.</summary>
    /// <param name="workspace">Where the servers run, and on which content.</param>
    /// <param name="options">The complete language-server configuration used to form the sharing key.</param>
    /// <returns>A lease that retains the keyed service for the accepted execution.</returns>
    ILanguageServerWorkspaceLease Acquire(LanguageServerWorkspaceKey workspace, LanguageServerOptions options);
}

/// <summary>What agents must have in common to share language servers.</summary>
/// <param name="Target">Where programs of the agent run. Agents with other rights have another one.</param>
/// <param name="Content">The content its tools and programs see.</param>
public sealed record LanguageServerWorkspaceKey(TargetHandle<ExecutionUnit> Target, EnvironmentContentIdentity Content);

/// <summary>Execution-owned reference to an Agent-owned language-server workspace service.</summary>
public interface ILanguageServerWorkspaceLease : IAsyncDisposable
{
    /// <summary>Gets the language-server service retained by this lease.</summary>
    ILanguageServerService Service { get; }
}

public interface ILanguageServerService : IAsyncDisposable
{
    /// <summary>
    /// Binds the service to the current sandbox process and workspace
    /// instances. The default keeps existing in-process test implementations
    /// source-compatible while real services override it.
    /// </summary>
    ValueTask ConfigureRuntimeAsync(
        EnvironmentExecution processExecution,
        EnvironmentFileAccess workspace,
        CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    ValueTask<IReadOnlyList<LanguageServerStatus>> GetStatusAsync(
        CancellationToken cancellationToken = default);

    ValueTask<bool> HasServerForFileAsync(
        string path,
        CancellationToken cancellationToken = default);

    ValueTask<LanguageServerDocumentResolution> ResolveDocumentAsync(
        string path,
        CancellationToken cancellationToken = default);

    ValueTask<LanguageServerOpenResult> OpenDocumentAsync(
        LanguageServerDocumentOpenRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<LanguageServerChangeResult> ChangeDocumentAsync(
        LanguageServerDocumentChangeRequest request,
        CancellationToken cancellationToken = default);

    ValueTask SaveDocumentAsync(
        LanguageServerDocumentSaveRequest request,
        CancellationToken cancellationToken = default);

    ValueTask CloseDocumentAsync(
        LanguageServerDocumentCloseRequest request,
        CancellationToken cancellationToken = default);

    ValueTask NotifyWatchedFileChangedAsync(
        LanguageServerWatchedFileChangeRequest request,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<LanguageServerDiagnosticSet>> GetDiagnosticsAsync(
        LanguageServerDiagnosticRequest request,
        CancellationToken cancellationToken = default);
}

public interface ILanguageServerRegistryProvider
{
    IEnumerable<LanguageServerDefinition> GetAll();
}

public interface ILanguageServerProvider : ILanguageServerConfigurationIdentity
{
    ValueTask<string?> ResolveRootAsync(
        LanguageServerRootContext context,
        CancellationToken cancellationToken = default);

    ValueTask<LanguageServerLaunchDescriptor?> ResolveLaunchAsync(
        LanguageServerLaunchContext context,
        CancellationToken cancellationToken = default);

    ValueTask<LanguageServerInitialization> CreateInitializationAsync(
        LanguageServerInitializationContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>Supplies stable configuration identity when provider instances may be recreated.</summary>
public interface ILanguageServerConfigurationIdentity
{
    /// <summary>Gets a value that changes whenever language-server provider behavior changes.</summary>
    string ConfigurationIdentity { get; }
}

public interface ILanguageServerToolResolver
{
    ValueTask<string?> FindExecutableAsync(
        string name,
        string root,
        CancellationToken cancellationToken = default);

    ValueTask<string?> FindNodeModuleAsync(
        string modulePath,
        string root,
        CancellationToken cancellationToken = default);

    ValueTask<string?> FindLocalBinAsync(
        string name,
        string root,
        CancellationToken cancellationToken = default);
}

public sealed record LanguageServerOptions
{
    public bool Enabled { get; init; } = true;

    public IReadOnlyList<LanguageServerDefinition> Servers { get; init; } = [];

    /// <summary>Server IDs that are explicitly enabled even when their declaration is disabled by default.</summary>
    public IReadOnlySet<string> EnabledServers { get; init; }
        = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Server IDs that are disabled for this runtime.</summary>
    public IReadOnlySet<string> DisabledServers { get; init; }
        = new HashSet<string>(StringComparer.Ordinal);

    public IReadOnlySet<string> EnabledExperimentalServers { get; init; }
        = new HashSet<string>(StringComparer.Ordinal);

    public LanguageServerFeedbackOptions Feedback { get; init; } = new();

    public IReadOnlyList<string> WorkspaceFolders { get; init; } = [];

    public IReadOnlyDictionary<string, object?> WorkspaceConfiguration { get; init; }
        = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>Stable identity for non-empty workspace configuration values used in Agent-level service sharing.</summary>
    public string? WorkspaceConfigurationIdentity { get; init; }


    public int ConfigVersion { get; init; }
}

[AgentConfig(Section = "feedback")]
public sealed partial record LanguageServerFeedbackOptions
{
    public partial bool Enabled { get; init; } = true;
    public partial bool ShowErrors { get; init; } = true;
    public partial bool ShowWarnings { get; init; }
    public partial bool ShowInformation { get; init; }
    public partial int MaxErrorsPerFile { get; init; } = 5;
    public partial int MaxWarningsPerFile { get; init; } = 3;
    public partial int MaxFeedbackCharacters { get; init; } = 8000;
}

public sealed record LanguageServerDefinition
{
    public required string Id { get; init; }
    public required IReadOnlyList<string> Extensions { get; init; }
    public IReadOnlyDictionary<string, string> LanguageIds { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
    public required ILanguageServerProvider Provider { get; init; }
    public bool EnabledByDefault { get; init; } = true;
    public bool Experimental { get; init; }
}

/// <summary>What the harness has to know about how a language server works.</summary>
[Flags]
public enum LanguageServerTraits
{
    None = 0,

    /// <summary>It publishes a file's old diagnostics again at once after a change, and the new ones when its compiler is done.</summary>
    RepeatsOldDiagnostics = 1,

    /// <summary>
    /// Its parts talk to each other over Unix sockets in /tmp, whatever the folder for temporary files is, or in the user's folders, and on
    /// Windows over named pipes. Without them it waits long, or finds nothing in a file with errors.
    /// </summary>
    NeedsUnixSockets = 2,

    /// <summary>
    /// Of a file it has open it is told only the new text, not that it was saved or changed on the disk. Such news at the wrong moment makes it
    /// forget the text (gleam), or take back the errors it just found (haskell-language-server).
    /// </summary>
    WantsOnlyTheText = 4,

    /// <summary>
    /// It reads a file when a question about it arrives, which can be before it applied the last change. It then answers for the old text, and keeps
    /// that answer. It is asked nothing about a file until it applied the change.
    /// </summary>
    AppliesChangesLate = 8,

    /// <summary>
    /// When it could not load the project it reports no errors in any file, and tells of it in an error message to the user or the log. Other
    /// servers log errors that mean nothing for the file, so those are not passed on.
    /// </summary>
    TellsWhenItCannotCheck = 16,

    /// <summary>
    /// It publishes at once that a file it can parse has no errors, and the compiler's errors after a build, which it announces in its log and ends
    /// with a telemetry event, both as ElixirLS does. A build is work that is waited for.
    /// </summary>
    TellsOfItsBuilds = 32,

    /// <summary>It is silent for seconds before and between the steps of loading the project, and finds no errors until it has done all of them.</summary>
    PausesWhileItLoads = 64,

    /// <summary>
    /// It was installed with parts of its own in the user's cache folder. It is not sent to another one where that can only be read, because it can
    /// do without writing there, and not without them.
    /// </summary>
    KeepsPartsInCache = 128,

    /// <summary>
    /// While it cannot load the project it reports no errors in the files, and shows that as work called "Error loading workspace", which ends when
    /// the project loads again. When it could not even begin, for example without a compiler that runs, it says so in an error message to the user.
    /// </summary>
    ShowsTroubleAsWork = 256,

    /// <summary>It runs on Node, and starts programs whose output it reads. Most versions of Node hang at that in a sandbox on Windows.</summary>
    StartsProgramsFromNode = 512,
}

public sealed record LanguageServerLaunchDescriptor
{
    public LanguageServerTraits Traits { get; init; }

    public required string FileName { get; init; }
    /// <summary><c>{temporary}</c> in one of them becomes the folder for temporary files where the server runs.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public IReadOnlyDictionary<string, string> Environment { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
    public string? WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, object?> InitializationOptions { get; init; }
        = new Dictionary<string, object?>(StringComparer.Ordinal);
}

public sealed record LanguageServerInitialization
{
    public IReadOnlyDictionary<string, object?> InitializationOptions { get; init; }
        = new Dictionary<string, object?>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, object?> WorkspaceConfiguration { get; init; }
        = new Dictionary<string, object?>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, object?> ClientCapabilities { get; init; }
        = new Dictionary<string, object?>(StringComparer.Ordinal);
}

public sealed record LanguageServerRootContext
{
    public required string Path { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required EnvironmentFileAccess Workspace { get; init; }
    public required LanguageServerDefinition Definition { get; init; }
    public required LanguageServerOptions Options { get; init; }
}

public sealed record LanguageServerLaunchContext
{
    public required string Root { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required EnvironmentFileAccess Workspace { get; init; }
    public required LanguageServerDefinition Definition { get; init; }
    public required LanguageServerOptions Options { get; init; }
    public required ILanguageServerToolResolver ToolResolver { get; init; }
}

public sealed record LanguageServerInitializationContext
{
    public required string Root { get; init; }
    public required string WorkspaceRoot { get; init; }
    public required EnvironmentFileAccess Workspace { get; init; }
    public required LanguageServerDefinition Definition { get; init; }
    public required LanguageServerOptions Options { get; init; }
    public required ILanguageServerToolResolver ToolResolver { get; init; }
}

public sealed record LanguageServerStatus
{
    public required string ServerId { get; init; }
    public required string Root { get; init; }
    public required LanguageServerStatusKind Status { get; init; }
    public string? Message { get; init; }
}

public sealed record LanguageServerDocumentResolution
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public IReadOnlyList<LanguageServerResolvedServer> Servers { get; init; } = [];
    public bool HasServers => Servers.Count > 0;
    public string? PrimaryLanguageId => Servers.Count == 0 ? null : Servers[0].LanguageId;
}

public sealed record LanguageServerResolvedServer
{
    public required string ServerId { get; init; }
    public required string Root { get; init; }
    public required string LanguageId { get; init; }
    public int ConfigVersion { get; init; }
}

public enum LanguageServerStatusKind
{
    Starting,
    Running,
    Unavailable,
    Stopped
}

public sealed record LanguageServerDocumentOpenRequest
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public required string LanguageId { get; init; }
    public required string Text { get; init; }
    public int Version { get; init; }
    public string PositionEncoding { get; init; } = "utf-16";
}

public sealed record LanguageServerOpenResult
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public required string LanguageId { get; init; }
    public int Version { get; init; }
    public bool Opened { get; init; }
    public string PositionEncoding { get; init; } = "utf-16";
    public IReadOnlyList<LanguageServerDiagnosticSet> Diagnostics { get; init; } = [];
    public string? Message { get; init; }
}

public sealed record LanguageServerDocumentChangeRequest
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public required string LanguageId { get; init; }
    public required string Text { get; init; }
    public int Version { get; init; }
}

public sealed record LanguageServerChangeResult
{
    public required string Path { get; init; }
    public int Version { get; init; }
    public IReadOnlyList<LanguageServerDiagnosticSet> Diagnostics { get; init; } = [];
}

public sealed record LanguageServerDocumentSaveRequest
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public string? Text { get; init; }
}

public sealed record LanguageServerDocumentCloseRequest
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
}

public sealed record LanguageServerWatchedFileChangeRequest
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public required LanguageServerWatchedFileChangeKind Kind { get; init; }
}

public enum LanguageServerWatchedFileChangeKind
{
    Created = 1,
    Changed = 2,
    Deleted = 3
}

public sealed record LanguageServerDiagnosticRequest
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public required LanguageServerDiagnosticMode Mode { get; init; }
    public required int DocumentVersion { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan Debounce { get; init; } = TimeSpan.FromMilliseconds(150);
}

public enum LanguageServerDiagnosticMode
{
    None,
    Document,
    Workspace
}

[MiddlewareState(Persistent = true, Scope = StateScope.Session)]
public sealed record LanguageServerState
{
    public IReadOnlyDictionary<string, LanguageServerDocumentSnapshot> DocumentsByPath { get; init; }
        = new Dictionary<string, LanguageServerDocumentSnapshot>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, LanguageServerDiagnosticSet> DiagnosticsByPath { get; init; }
        = new Dictionary<string, LanguageServerDiagnosticSet>(StringComparer.Ordinal);

    public IReadOnlyList<LanguageServerPendingOperation> PendingOperations { get; init; } = [];

    public IReadOnlyDictionary<string, LanguageServerUnavailableServer> UnavailableServers { get; init; }
        = new Dictionary<string, LanguageServerUnavailableServer>(StringComparer.Ordinal);

    /// <summary>What the agent was told last of each server's own trouble. It is told once in a session.</summary>
    public IReadOnlyDictionary<string, string> ToldTroubles { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record LanguageServerDocumentSnapshot
{
    public required string Path { get; init; }
    public required string Uri { get; init; }
    public required string LanguageId { get; init; }
    public int Version { get; init; }
    public string PositionEncoding { get; init; } = "utf-16";
    public string? ContentHash { get; init; }
    public DateTimeOffset? LastWriteTimeUtc { get; init; }
    public bool Opened { get; init; }
    public bool DirtySinceLastDiagnostics { get; init; }
    public DateTimeOffset LastObservedAt { get; init; }
}

public sealed record LanguageServerDiagnosticSet
{
    public required string Path { get; init; }
    public required string ServerId { get; init; }
    public required LanguageServerDiagnosticSource Source { get; init; }
    public int? Version { get; init; }
    public string? ResultId { get; init; }
    public IReadOnlyList<LanguageServerDiagnostic> Diagnostics { get; init; } = [];
    public DateTimeOffset ReceivedAt { get; init; }
    public bool Partial { get; init; }
    /// <summary>Why the server cannot check files, in its words.</summary>
    public string? Trouble { get; init; }
}

public enum LanguageServerDiagnosticSource
{
    Publish,
    DocumentPull,
    WorkspacePull
}

public sealed record LanguageServerDiagnostic
{
    public required LanguageServerDiagnosticSeverity Severity { get; init; }
    public int Line { get; init; }
    public int Character { get; init; }
    public string? Code { get; init; }
    public required string Message { get; init; }
}

public enum LanguageServerDiagnosticSeverity
{
    Error = 1,
    Warning = 2,
    Information = 3,
    Hint = 4
}

public sealed record LanguageServerPendingOperation
{
    public required string CallId { get; init; }
    public required string ToolName { get; init; }
    public string? Path { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
}

public sealed record LanguageServerUnavailableServer
{
    public required string ServerId { get; init; }
    public required string Root { get; init; }
    public int ConfigVersion { get; init; }
    /// <summary>What is missing or went wrong, in words.</summary>
    public string? Reason { get; init; }
    /// <summary>Whether it is started again after a while: it was not found, or ended after it had worked, rather than failing when it started.</summary>
    public bool TryAgain { get; init; }
    /// <summary>Whether the agent was told. It is told once in a session.</summary>
    public bool Told { get; init; }
    public DateTimeOffset LastAttemptedAt { get; init; }
}

public sealed record LanguageServerClientCapabilities
{
    public bool OpenClose { get; init; }
    public LanguageServerTextDocumentSyncKind Change { get; init; } = LanguageServerTextDocumentSyncKind.None;
    public bool Save { get; init; }
    public bool IncludeTextOnSave { get; init; }
    public string PositionEncoding { get; init; } = "utf-16";
    public bool DocumentDiagnostics { get; init; }

    /// <summary>The name under which the server gives its diagnostics, when it has one.</summary>
    public string? DiagnosticIdentifier { get; init; }
    public bool WorkspaceDiagnostics { get; init; }
}

public enum LanguageServerTextDocumentSyncKind
{
    None = 0,
    Full = 1,
    Incremental = 2
}
