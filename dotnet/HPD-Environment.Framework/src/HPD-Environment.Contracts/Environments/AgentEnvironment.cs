namespace HPD.Environment.Contracts;

/// <summary>
/// The computer a runtime's agents work on. An application chooses one and gives it to the runtime, which opens it when
/// an agent first needs it. The runtime never disposes the object it was given, only the session it opened.
/// </summary>
/// <remarks>
/// New behaviour an environment may support arrives as a feature id and an optional interface, never as a new member here
/// or on <see cref="IEnvironmentSession"/>.
/// </remarks>
public interface IAgentEnvironment
{
    /// <summary>What it offers and what it was declared with. Known before opening.</summary>
    EnvironmentFeatures Features { get; }

    /// <summary>Opens a new environment, or reconnects to the one the request names.</summary>
    ValueTask<IEnvironmentSession> OpenAsync(EnvironmentOpenRequest request, CancellationToken cancellationToken = default);
}

/// <summary>One open environment.</summary>
public interface IEnvironmentSession : IAsyncDisposable
{
    /// <summary>Unique to this environment; not the provider's id.</summary>
    string Id { get; }

    EnvironmentHealth Health { get; }

    /// <summary>
    /// Access for one agent. It enforces the settings for file operations and for every process the agent starts, or
    /// throws <see cref="AgentEnvironmentException"/>. It never grants more and reports that as a warning.
    /// </summary>
    ValueTask<IAgentEnvironmentAccess> ForAgentAsync(
        AgentEnvironmentSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>What one agent was granted. The session owns it. A part that was not granted is null.</summary>
public interface IAgentEnvironmentAccess
{
    /// <summary>The sandbox the agent works in.</summary>
    string Sandbox { get; }

    EnvironmentFileAccess? Files { get; }

    EnvironmentCommandAccess? Commands { get; }

    IAgentDesktop? Desktop { get; }

    /// <summary>The services it was given.</summary>
    IReadOnlyList<IAgentService> Services { get; }
}

/// <summary>The folders an agent may use.</summary>
public sealed record EnvironmentFileAccess
{
    public required IEnvironmentFileStore Store { get; init; }
    public required IEnvironmentPathMapper Paths { get; init; }

    /// <summary>Where relative paths and commands start.</summary>
    public required EnvironmentPath WorkingDirectory { get; init; }
    public required IReadOnlyList<EnvironmentFolder> Folders { get; init; }

    /// <summary>The content that file operations and commands share.</summary>
    public required EnvironmentContentIdentity Content { get; init; }
}

/// <summary>How an agent starts processes. The provider refuses what the agent was not granted.</summary>
public sealed record EnvironmentCommandAccess
{
    public required IProcessProvider Processes { get; init; }
    public required TargetHandle<ExecutionUnit> Target { get; init; }

    /// <summary>The policy to start processes with.</summary>
    public required ProcessIsolationPolicy Isolation { get; init; }
    public required SandboxEnforcementLocation EnforcementLocation { get; init; }
    public PlatformSpec? Platform { get; init; }

    /// <summary>What the environment's <see cref="EnvironmentPartKinds.Program"/>s run as here, sorted.</summary>
    public IReadOnlyList<string> Programs { get; init; } = [];

    /// <summary>Whether a client may approve a command that needs more than <see cref="Isolation"/>.</summary>
    public bool EscapeAllowed { get; init; }
}

public sealed record EnvironmentOpenRequest
{
    /// <summary>The runtime that opens the environment.</summary>
    public required string RuntimeId { get; init; }

    /// <summary>A previous session's <see cref="IEnvironmentSession.Id"/>. An environment that cannot reconnect refuses it.</summary>
    public string? ReconnectTo { get; init; }
}

public enum EnvironmentHealthState
{
    Ready,

    /// <summary>A part failed; the others work.</summary>
    Degraded,
    Closed,
}

/// <summary>The state of an environment and of the parts that are not ready.</summary>
public sealed record EnvironmentHealth(EnvironmentHealthState State)
{
    public static EnvironmentHealth Ready { get; } = new(EnvironmentHealthState.Ready);
    public static EnvironmentHealth Closed { get; } = new(EnvironmentHealthState.Closed);

    public IReadOnlyList<EnvironmentPartHealth> Failed { get; init; } = [];
}

public sealed record EnvironmentPartHealth(EnvironmentPartRef Part, string Message);

/// <summary>Names the parts of an environment have when an application gave none, and the rule for the ones it gives.</summary>
public static class EnvironmentPartNames
{
    /// <summary>The part an application did not name.</summary>
    public const string Default = "default";

    /// <summary>Throws unless the name is 1 to 64 lower-case letters, digits, '-' or '_', starting with a letter or digit.</summary>
    public static string Validate(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length is 0 or > 64 || !char.IsAsciiLetterOrDigit(name[0]) ||
            name.Any(character => !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character is not ('-' or '_')))
            throw new ArgumentException(
                $"'{name}' is not a valid name: use 1 to 64 lower-case letters, digits, '-' or '_', starting with a letter or digit.",
                nameof(name));
        return name;
    }
}

/// <summary>
/// Something an environment holds. Each kind of thing is a type of its own, so a new kind adds a type and no member.
/// </summary>
public abstract record EnvironmentPartDefinition
{
    /// <summary>The kind, such as <see cref="EnvironmentPartKinds.Sandbox"/>.</summary>
    public abstract string Kind { get; }
}

public static class EnvironmentPartKinds
{
    public const string Folder = "folder";
    public const string Sandbox = "sandbox";
    public const string Desktop = "desktop";
    public const string Program = "program";

    /// <summary>Every <see cref="ServiceDefinition"/>, whatever it is.</summary>
    public const string Service = "service";
}

public readonly record struct EnvironmentPartRef(string Kind, string Name);

/// <summary>A folder of the host that agents can be granted.</summary>
public sealed record FolderDefinition : EnvironmentPartDefinition
{
    public FolderDefinition(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = System.IO.Path.GetFullPath(path);
    }

    public override string Kind => EnvironmentPartKinds.Folder;

    /// <summary>The full host path.</summary>
    public string Path { get; }

    /// <summary>No agent may write to it.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// The sandbox gets a copy that is written back when it closes. Only one sandbox can have it, because two copies
    /// would overwrite each other.
    /// </summary>
    public bool Copy { get; init; }

    public static implicit operator FolderDefinition(string path) => new(path);
}

/// <summary>
/// A walled-off part of the environment where agents work. It is the most an agent in it can have: the agent's own settings can take away
/// from it and never add. Settings left out are the environment's own.
/// </summary>
public sealed record SandboxDefinition : EnvironmentPartDefinition
{
    public override string Kind => EnvironmentPartKinds.Sandbox;

    /// <summary>The names of the folders it has; null is every folder of the environment.</summary>
    public IReadOnlyList<string>? Folders { get; init; }

    /// <summary>No agent in it may write to a folder.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>The names of the programs it has; null is every program of the environment, and an empty list none.</summary>
    public IReadOnlyList<string>? Programs { get; init; }

    /// <summary>Its internet access; null is the environment's.</summary>
    public SandboxInternet? Internet { get; init; }
}

/// <summary>The internet access of a sandbox: the most an agent in it can have.</summary>
public sealed class SandboxInternet : IEquatable<SandboxInternet>
{
    private SandboxInternet(NetworkEgressMode mode, IReadOnlyList<string> domains) => (Mode, Domains) = (mode, domains);

    public static SandboxInternet Blocked { get; } = new(NetworkEgressMode.Blocked, []);
    public static SandboxInternet All { get; } = new(NetworkEgressMode.Unrestricted, []);

    public NetworkEgressMode Mode { get; }

    /// <summary>The domains that can be reached when the mode is <see cref="NetworkEgressMode.Filtered"/>.</summary>
    public IReadOnlyList<string> Domains { get; }

    /// <summary>Only these domains; <c>*.example.com</c> covers subdomains.</summary>
    public static SandboxInternet Only(params string[] domains)
    {
        ArgumentNullException.ThrowIfNull(domains);
        if (domains.Length == 0 || domains.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Name at least one domain, or use Blocked.", nameof(domains));
        return new(NetworkEgressMode.Filtered, domains.Order(StringComparer.Ordinal).ToArray());
    }

    public bool Equals(SandboxInternet? other) => other is not null && Mode == other.Mode && Domains.SequenceEqual(other.Domains);
    public override bool Equals(object? obj) => Equals(obj as SandboxInternet);
    public override int GetHashCode() => HashCode.Combine(Mode, Domains.Count);
}

/// <summary>
/// Optional, on a session: things can be added while it is open. An environment with fixed contents does not implement it. It does not know who
/// uses a part; the runtime asks before it deletes one that is in use.
/// </summary>
public interface IEnvironmentManager
{
    /// <summary>What the environment offers now: what it was declared with and what was created.</summary>
    EnvironmentFeatures Features { get; }

    /// <summary>Checks the definition at once, and refuses a name that exists. What it describes starts when an agent first uses it.</summary>
    ValueTask CreateAsync(string name, EnvironmentPartDefinition part, CancellationToken cancellationToken = default);

    /// <summary>Ends what runs in the part; its next use starts it again.</summary>
    ValueTask RestartAsync(EnvironmentPartRef part, CancellationToken cancellationToken = default);

    /// <summary>Removes a part that was created and ends what runs in it. One declared in code is refused.</summary>
    ValueTask DeleteAsync(EnvironmentPartRef part, CancellationToken cancellationToken = default);
}

public static class EnvironmentErrorCodes
{
    /// <summary>The agent has no environment.</summary>
    public const string Missing = "environment_missing";

    /// <summary>The environment does not offer what the settings ask for.</summary>
    public const string FeatureMissing = "environment_feature_missing";

    /// <summary>The settings name a sandbox, folder or other part that does not exist.</summary>
    public const string PartMissing = "environment_part_missing";

    /// <summary>There already is a part with this name.</summary>
    public const string PartExists = "environment_part_exists";

    /// <summary>The part cannot be deleted while a run or a command uses it.</summary>
    public const string PartInUse = "environment_part_in_use";

    /// <summary>The part was declared in code, so it cannot be deleted while the application runs.</summary>
    public const string PartDeclared = "environment_part_declared";

    /// <summary>The environment cannot enforce the settings.</summary>
    public const string LimitNotEnforceable = "environment_limit_not_enforceable";

    /// <summary>The settings contradict each other.</summary>
    public const string SettingsInvalid = "environment_settings_invalid";

    /// <summary>A process asked for more than the agent was granted.</summary>
    public const string EscapeNotAllowed = "environment_escape_not_allowed";

    /// <summary>The sandbox or desktop a run worked in ended before the run did.</summary>
    public const string Lost = "environment_lost";

    /// <summary>The environment or a sandbox in it did not start, or does not answer any more.</summary>
    public const string StartFailed = "environment_start_failed";

    /// <summary>A command ended while something was still expected of it.</summary>
    public const string CommandEnded = "environment_command_ended";

    /// <summary>A program that works for an agent did not start.</summary>
    public const string CompanionFailed = "environment_companion_failed";

    /// <summary>Another desktop already uses the account.</summary>
    public const string DesktopInUse = "desktop_in_use";

    /// <summary>Another environment has a copy of the folder, and both would write theirs back.</summary>
    public const string FolderInUse = "folder_in_use";

    /// <summary>The environment cannot find the session it was asked to reconnect to.</summary>
    public const string ReconnectFailed = "environment_reconnect_failed";
}

/// <summary>An environment refused a request. Nothing was opened with weaker limits instead.</summary>
public sealed class AgentEnvironmentException(string code, string message, Exception? innerException = null)
    : InvalidOperationException($"{code}: {message}", innerException)
{
    /// <summary>One of <see cref="EnvironmentErrorCodes"/>, or a custom environment's own.</summary>
    public string Code { get; } = code;
}
