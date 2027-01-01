namespace HPD.Environment.Contracts;

/// <summary>A service of an environment. Derive from <see cref="ServiceDefinition{T}"/>.</summary>
public abstract record ServiceDefinition : EnvironmentPartDefinition
{
    private protected ServiceDefinition() { }

    public sealed override string Kind => EnvironmentPartKinds.Service;

    /// <summary>
    /// What it is, such as <c>database</c>, when a tool harness is to ask for one (<c>[UsesEnvironment("database")]</c>); null when none does.
    /// An environment that has such a service offers a feature with this id.
    /// </summary>
    public virtual string? Feature => null;

    /// <summary>The sandbox it runs in, which is apart from those of the agents; null when it needs none.</summary>
    public SandboxDefinition? Sandbox { get; init; }

    /// <summary>What tools get.</summary>
    public abstract Type Type { get; }

    /// <summary>For an environment, which knows the type only as <see cref="Type"/>.</summary>
    public abstract ValueTask<object> StartObjectAsync(IServiceStart start, CancellationToken cancellationToken = default);
}

/// <summary>
/// Something an environment holds beside its sandboxes, such as a database or a browser. It starts when a tool first asks for it, is shared by
/// every agent that was given it, and ends with the environment. Only tools reach it, so what an agent can do with it is what its tools let it
/// do; limits on the agent's files, commands and internet are not limits on it.
/// </summary>
/// <typeparam name="T">What tools get. It is disposed when the service ends, when it can be.</typeparam>
public abstract record ServiceDefinition<T> : ServiceDefinition where T : class
{
    public sealed override Type Type => typeof(T);

    public sealed override async ValueTask<object> StartObjectAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
        await StartAsync(start, cancellationToken).ConfigureAwait(false);

    /// <summary>Starts it. It runs in the application's process, with a sandbox when it opens one.</summary>
    public abstract ValueTask<T> StartAsync(IServiceStart start, CancellationToken cancellationToken = default);
}

/// <summary>
/// What a service starts can be this when it knows by itself that it has ended, such as a connection to something that runs elsewhere. The
/// environment sees only the end of a sandbox; without this, a service that has none never ends. The next run that uses it gets a new one.
/// </summary>
public interface IEndingService
{
    /// <summary>Completes with why it has ended, for a person to read. It never fails.</summary>
    Task<string> Ended { get; }
}

/// <summary>What a service gets from its environment while it starts.</summary>
public interface IServiceStart
{
    /// <summary>The service's name in the environment.</summary>
    string Name { get; }

    /// <summary>
    /// Whether its sandbox is on this machine itself, so that what starts in it is a program of this system. Otherwise it is in a container or a
    /// virtual machine, and what starts in it is a program of Linux, whatever this system is.
    /// </summary>
    bool OnThisMachine { get; }

    /// <summary>
    /// Opens <see cref="ServiceDefinition.Sandbox"/>, with its files and a way to start processes in it. It closes after the service was
    /// disposed. When it ends before that, the service has ended too, and the next run that uses the service gets a new one.
    /// </summary>
    /// <param name="request">Such as the processes that start with the sandbox and are kept running; it opens when they are ready.</param>
    ValueTask<IServiceSandbox> OpenSandboxAsync(ServiceSandboxRequest? request = null, CancellationToken cancellationToken = default);
}

/// <summary>What the programs of a sandbox are to the system's graphical side.</summary>
public enum SandboxApps
{
    /// <summary>Not apps.</summary>
    None,

    /// <summary>Apps that show no window, such as a browser that runs headless.</summary>
    WithoutWindows,

    /// <summary>Apps with windows.</summary>
    WithWindows,
}

/// <summary>What a service needs of its sandbox, beside what <see cref="ServiceDefinition.Sandbox"/> allows it.</summary>
public sealed record ServiceSandboxRequest
{
    /// <summary>What starts in it, in order.</summary>
    public IReadOnlyList<SandboxProcessRequest> Processes { get; init; } = [];

    /// <summary>
    /// Its processes reach each other by Unix sockets, as those of a desktop do. What one process starts can do that anyway, except with all
    /// of the internet. None of the machine's own may be in reach then: on this
    /// machine the sandbox sees only its folders and the system's programs (<c>/usr</c>, <c>/opt</c>, <c>/etc</c>), and the service is refused
    /// where that is not possible.
    /// </summary>
    public bool UnixSockets { get; init; }

    /// <summary>
    /// The names under which its programs find each other on macOS, where those of a browser use the system's name service, such as
    /// <c>org.example.Browser.Rendezvous.*</c>; <c>.*</c> at the end stands for anything. Name as little as the program needs: everything
    /// of the same user can look a name up, and whoever takes it first has it. It has no effect on other systems, or in a container or a
    /// virtual machine.
    /// </summary>
    public IReadOnlyList<string> OwnMachNames { get; init; } = [];

    /// <summary>
    /// Windows: its programs find each other by pipes with names of their own. An AppContainer refuses those and a container does not, so the
    /// service is refused where Windows has no containers. Nobody outside can open such a pipe, or take its name. An app with windows
    /// (<see cref="Apps"/>) gets an AppContainer, so it cannot be one too. It has no effect on other systems.
    /// </summary>
    public bool OwnPipeNames { get; init; }

    /// <summary>
    /// Whether its programs are apps, which on macOS end when they cannot register with the system, and with windows when they cannot reach
    /// its window server. They can then read the names of the running apps and how the machine is connected, with windows the titles of the
    /// others' too, and use Unix sockets in their own temporary folder. They still cannot start anything outside the sandbox, see the screen or press keys. Windows
    /// appear on the user's screen there, as they do on Windows, where such programs get an AppContainer and never a container. It has no
    /// effect on other systems, or in a container or a virtual machine.
    /// </summary>
    public SandboxApps Apps { get; init; }

    /// <summary>
    /// macOS: the ports of 127.0.0.1 at which its programs listen for each other. A sandbox has no network of its own there, so everything on
    /// the machine can connect to them too: only for programs that have no other way, and that refuse strangers. Elsewhere they need not be said.
    /// </summary>
    public IReadOnlyList<int> OwnPorts { get; init; } = [];
}

/// <summary>The sandbox of a service. Only the service gets it; what tools get is up to the service.</summary>
public interface IServiceSandbox : IAgentEnvironmentAccess
{
    /// <summary>
    /// Opens the pipe of a process with <see cref="SandboxProcessRequest.Pipe"/>, which can be done once. Reading gives what the process
    /// writes, and nothing once it has ended; writing gives it input; disposing ends its input. When the process has started again, this
    /// opens the pipe of the new one.
    /// </summary>
    /// <exception cref="SandboxRequestException">There is no such process, it has no pipe or an open one, or it is not running.</exception>
    Stream OpenPipe(string process);

    /// <summary>
    /// Connects to a port that one of the processes named in <see cref="SandboxProcessRequest.Ports"/>. Each call is a connection of its own,
    /// which ends when the process does. Nothing is opened on this machine for it, so nobody else can use it.
    /// </summary>
    /// <exception cref="SandboxRequestException">No process named the port, or the one that did is not running.</exception>
    /// <exception cref="IOException">Nothing answers at the port.</exception>
    ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default);
}

/// <summary>A service an agent was given. It starts when somebody first opens it.</summary>
public interface IAgentService
{
    string Name { get; }

    /// <summary>What <see cref="OpenAsync"/> returns.</summary>
    Type Type { get; }

    /// <summary>Whether <see cref="OpenAsync"/> returned.</summary>
    bool Opened { get; }

    /// <summary>
    /// The started service. It is the same object for every agent given it. Once this access has opened one that ended, it throws
    /// <see cref="EnvironmentErrorCodes.Lost"/> instead of quietly giving another; ask for access again to get a new one.
    /// </summary>
    ValueTask<object> OpenAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether what <see cref="OpenAsync"/> returned has not ended; false before it returned.</summary>
    ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default);
}
