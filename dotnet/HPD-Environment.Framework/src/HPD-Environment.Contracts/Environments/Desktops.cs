namespace HPD.Environment.Contracts;

/// <summary>
/// A screen with apps on it. It is a unit of its own, apart from the sandboxes, and shares files with them through folders. Every agent granted
/// it can use everything on it, and agents that share it can undo each other's work between two actions; give agents that must not do that a
/// desktop each. A setting that does not apply to the environment is refused.
/// </summary>
public sealed record DesktopDefinition : EnvironmentPartDefinition
{
    public override string Kind => EnvironmentPartKinds.Desktop;

    /// <summary>The apps an agent may open here. No agent definition contains a command.</summary>
    public IReadOnlyList<DesktopApp> Apps { get; init; } = [];

    /// <summary>
    /// The names of the folders it has; null is every folder the environment can share with it. One it cannot share is then left out and
    /// listed in <see cref="EnvironmentFeatureFacts.FoldersLeftOut"/>, while naming that folder here is refused.
    /// </summary>
    public IReadOnlyList<string>? Folders { get; init; }

    /// <summary>Host paths its apps may read, such as an app installed in a user's folder. Only application code should choose them.</summary>
    public IReadOnlyList<string> ReadablePaths { get; init; } = [];

    /// <summary>macOS, where it is required: the agent account whose session, behind the console, is the desktop.</summary>
    public string? Account { get; init; }

    /// <summary>macOS: the account's home when it is not <c>/Users/{account}</c>.</summary>
    public string? AccountHome { get; init; }

    /// <summary>An image with a desktop in it, where the environment has images; null is the environment's own.</summary>
    public string? Image { get; init; }

    /// <summary>Linux: the size of its screen; null is 1280 by 1024. Elsewhere the system decides it.</summary>
    public DesktopScreen? Screen { get; init; }

    /// <summary>Linux: whether a window manager runs; null is yes. Without one, windows cannot be raised or moved.</summary>
    public bool? WindowManager { get; init; }

    /// <summary>Linux image: the size of the home directory, which is gone when the desktop ends.</summary>
    public ByteSize? HomeSize { get; init; }

    /// <summary>Linux image: the size of <c>/dev/shm</c>, of which browsers need much.</summary>
    public ByteSize? SharedMemory { get; init; }

    /// <summary>Linux image: whether a browser keeps its own sandbox.</summary>
    public SandboxSecurityProfile? SecurityProfile { get; init; }
}

/// <summary>The size of a screen, in pixels: 320 to 16384 each way.</summary>
public sealed record DesktopScreen
{
    public DesktopScreen(int width, int height)
    {
        Width = Check(width, nameof(width));
        Height = Check(height, nameof(height));
    }

    public int Width { get; }
    public int Height { get; }

    private static int Check(int pixels, string name) =>
        pixels is >= 320 and <= 16384 ? pixels : throw new ArgumentOutOfRangeException(name, pixels, "A screen is 320 to 16384 pixels each way.");
}

/// <summary>An app on a desktop.</summary>
/// <param name="Name">What an agent calls it: 1 to 64 lower-case letters, digits, '-' or '_'.</param>
/// <param name="Command">The program and its arguments, as the desktop sees them.</param>
public sealed record DesktopApp(string Name, IReadOnlyList<string> Command)
{
    /// <summary>Whether it starts with the desktop.</summary>
    public bool StartWithDesktop { get; init; }
}

/// <summary>A desktop an agent was granted. It starts when somebody first opens it.</summary>
public interface IAgentDesktop
{
    string Name { get; }

    /// <summary>The apps that can be opened on it.</summary>
    IReadOnlyList<DesktopApp> Apps { get; }

    /// <summary>The desktop <see cref="OpenAsync"/> returned; null before that.</summary>
    IOpenDesktop? Opened { get; }

    /// <summary>The desktop when somebody has started it and it was not found ended; null otherwise. Asking starts nothing.</summary>
    IOpenDesktop? Running { get; }

    /// <summary>
    /// The running desktop, started if needed. It is the same object for every agent granted it. Once this access has opened one that ended,
    /// it throws <see cref="EnvironmentErrorCodes.Lost"/> instead of quietly giving another; ask for access again to get a new one.
    /// </summary>
    ValueTask<IOpenDesktop> OpenAsync(CancellationToken cancellationToken = default);
}

/// <summary>A running desktop. The environment's session owns it.</summary>
public interface IOpenDesktop
{
    /// <summary>Unique to this start of the desktop.</summary>
    string Id { get; }

    string Name { get; }

    /// <summary>Where its processes run.</summary>
    SandboxEnforcementLocation EnforcementLocation { get; }

    /// <summary>The account whose session it is; null when the desktop has none.</summary>
    string? Account { get; }

    /// <summary>The home directory its apps save in, as the desktop sees it; null where they can save in <see cref="Folders"/> alone.</summary>
    string? Home { get; }

    /// <summary>Its folders, as the desktop sees them.</summary>
    IReadOnlyList<string> Folders { get; }

    /// <summary>Whether a client runs under the same limits as the apps; see <see cref="StartClientAsync"/>.</summary>
    bool ClientsConfined { get; }

    ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts one of <see cref="IAgentDesktop.Apps"/> by its name, under the desktop's limits. Disposing the handle stops the app; the
    /// desktop's end stops it too.
    /// </summary>
    ValueTask<IProcessInvocationHandle> StartAppAsync(string app, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a program that reads or drives the apps, such as an accessibility helper or a recorder. Its input and output are streams. Where
    /// such a program does not work inside the desktop's limits it runs outside them (<see cref="ClientsConfined"/>), so it must be code the
    /// application trusts and never something an agent chose.
    /// </summary>
    ValueTask<IProcessInvocationHandle> StartClientAsync(DesktopClient client, CancellationToken cancellationToken = default);

    /// <summary>
    /// The one <typeparamref name="T"/> of this desktop, shared by every agent granted it and disposed before the desktop ends.
    /// <paramref name="create"/> runs for the first caller only, so it must not depend on who that is. A caller that stops waiting does not
    /// stop it for the others, its token is cancelled when the desktop closes, and a failure is not remembered.
    /// </summary>
    ValueTask<T> AttachAsync<T>(Func<IOpenDesktop, CancellationToken, ValueTask<T>> create, CancellationToken cancellationToken = default)
        where T : class, IAsyncDisposable;
}

/// <summary>A trusted program that works on a desktop's apps.</summary>
/// <param name="FileName">The program, as the desktop sees it.</param>
public sealed record DesktopClient(string FileName)
{
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();

    /// <summary>Host paths this program may read besides what the desktop shows, such as its own directory.</summary>
    public IReadOnlyList<string> ReadablePaths { get; init; } = [];
}
