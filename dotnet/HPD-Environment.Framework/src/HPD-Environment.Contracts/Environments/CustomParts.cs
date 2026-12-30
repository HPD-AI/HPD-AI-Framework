namespace HPD.Environment.Contracts;

/// <summary>Something of a kind the application defines. Derive from <see cref="CustomPartDefinition{T}"/>.</summary>
public abstract record CustomPartDefinition : EnvironmentPartDefinition
{
    private protected CustomPartDefinition() { }

    public sealed override string Kind => EnvironmentPartKinds.Custom;

    /// <summary>
    /// What it is, such as <c>database</c>, when a tool harness is to ask for one (<c>[UsesEnvironment("database")]</c>); null when none does.
    /// An environment that has such a part offers a feature with this id.
    /// </summary>
    public virtual string? Feature => null;

    /// <summary>The sandbox it runs in, which is apart from those of the agents; null when it needs none.</summary>
    public SandboxDefinition? Sandbox { get; init; }

    /// <summary>What tools get.</summary>
    public abstract Type Type { get; }

    /// <summary>For an environment, which knows the type only as <see cref="Type"/>.</summary>
    public abstract ValueTask<object> StartObjectAsync(IEnvironmentPartStart start, CancellationToken cancellationToken = default);
}

/// <summary>
/// Something an environment holds beside its sandboxes, such as a database or a browser. It starts when a tool first asks for it, is shared by
/// every agent that was given it, and ends with the environment. Only tools reach it, so what an agent can do with it is what its tools let it
/// do; limits on the agent's files, commands and internet are not limits on it.
/// </summary>
/// <typeparam name="T">What tools get. It is disposed when the part ends, when it can be.</typeparam>
public abstract record CustomPartDefinition<T> : CustomPartDefinition where T : class
{
    public sealed override Type Type => typeof(T);

    public sealed override async ValueTask<object> StartObjectAsync(IEnvironmentPartStart start, CancellationToken cancellationToken = default) =>
        await StartAsync(start, cancellationToken).ConfigureAwait(false);

    /// <summary>Starts it. It runs in the application's process, with a sandbox when it opens one.</summary>
    public abstract ValueTask<T> StartAsync(IEnvironmentPartStart start, CancellationToken cancellationToken = default);
}

/// <summary>What a part gets from its environment while it starts.</summary>
public interface IEnvironmentPartStart
{
    /// <summary>The part's name in the environment.</summary>
    string Name { get; }

    /// <summary>
    /// Opens <see cref="CustomPartDefinition.Sandbox"/>, with its files and a way to start processes in it. It closes after the part was
    /// disposed. When it ends before that, the part has ended too, and the next run that uses the part gets a new one.
    /// </summary>
    /// <param name="services">Processes that start with the sandbox and are kept running; it opens when they are ready.</param>
    ValueTask<IEnvironmentPartSandbox> OpenSandboxAsync(PartSandboxRequest? request = null, CancellationToken cancellationToken = default);
}

/// <summary>What a part needs of its sandbox, beside what <see cref="CustomPartDefinition.Sandbox"/> allows it.</summary>
public sealed record PartSandboxRequest
{
    /// <summary>What starts in it, in order.</summary>
    public IReadOnlyList<SandboxServiceRequest> Services { get; init; } = [];

    /// <summary>
    /// Its programs reach each other by Unix sockets, as those of a browser do. None of the machine's own may be in reach then: on this
    /// machine the sandbox sees only its folders and the system's programs (<c>/usr</c>, <c>/opt</c>, <c>/etc</c>), and the part is refused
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
}

/// <summary>The sandbox of a part. Only the part gets it; what tools get is up to the part.</summary>
public interface IEnvironmentPartSandbox : IAgentEnvironmentAccess
{
    /// <summary>
    /// Opens the pipe of a service with <see cref="SandboxServiceRequest.Pipe"/>, which can be done once. Reading gives what the service
    /// writes, and nothing once it has ended; writing gives it input; disposing ends its input. When the service has started again, this
    /// opens the pipe of the new one.
    /// </summary>
    /// <exception cref="SandboxRequestException">There is no such service, it has no pipe or an open one, or it is not running.</exception>
    Stream OpenPipe(string service);

    /// <summary>
    /// Connects to a port that one of the services named in <see cref="SandboxServiceRequest.Ports"/>. Each call is a connection of its own,
    /// which ends when the service does. Nothing is opened on this machine for it, so nobody else can use it.
    /// </summary>
    /// <exception cref="SandboxRequestException">No service named the port, or the one that did is not running.</exception>
    /// <exception cref="IOException">Nothing answers at the port.</exception>
    ValueTask<Stream> ConnectAsync(int port, CancellationToken cancellationToken = default);
}

/// <summary>A part an agent was given. It starts when somebody first opens it.</summary>
public interface IAgentEnvironmentPart
{
    string Name { get; }

    /// <summary>What <see cref="OpenAsync"/> returns.</summary>
    Type Type { get; }

    /// <summary>Whether <see cref="OpenAsync"/> returned.</summary>
    bool Opened { get; }

    /// <summary>
    /// The started part. It is the same object for every agent given it. Once this access has opened one that ended, it throws
    /// <see cref="EnvironmentErrorCodes.Lost"/> instead of quietly giving another; ask for access again to get a new one.
    /// </summary>
    ValueTask<object> OpenAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether what <see cref="OpenAsync"/> returned has not ended; false before it returned.</summary>
    ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default);
}
