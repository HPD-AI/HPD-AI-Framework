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
    ValueTask<IAgentEnvironmentAccess> OpenSandboxAsync(
        IReadOnlyList<SandboxServiceRequest>? services = null, CancellationToken cancellationToken = default);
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
