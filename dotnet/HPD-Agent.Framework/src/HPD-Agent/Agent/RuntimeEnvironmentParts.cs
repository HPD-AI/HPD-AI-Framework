using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// The sandboxes, the desktops or the other parts of one <see cref="RuntimeEnvironment"/>. Application code adds to them while the runtime runs; an agent and a
/// web client cannot. What is created here lasts as long as the runtime, and gives nobody access: an agent or a run must name it.
/// </summary>
public sealed class RuntimeEnvironmentParts<TDefinition> where TDefinition : EnvironmentPartDefinition
{
    private readonly RuntimeEnvironment _environment;
    private readonly string _kind;

    internal RuntimeEnvironmentParts(RuntimeEnvironment environment, string kind) => (_environment, _kind) = (environment, kind);

    /// <summary>What there is now, declared in code or created.</summary>
    public IReadOnlyList<RuntimeEnvironmentPart> List() => _environment.List(_kind);

    /// <summary>
    /// Adds one. The definition is checked at once, and what it describes starts when an agent first uses it. The environment is opened when it
    /// was not.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The name exists, or the environment cannot do what the definition asks.</exception>
    public ValueTask CreateAsync(string name, TDefinition definition, CancellationToken cancellationToken = default)
    {
        EnvironmentPartNames.Validate(name);
        ArgumentNullException.ThrowIfNull(definition);
        return _environment.CreateAsync(new(_kind, name), definition, cancellationToken);
    }

    /// <summary>Ends what runs in it, also the work of agents that use it now. The next run that uses it gets a new one.</summary>
    public ValueTask RestartAsync(string name, CancellationToken cancellationToken = default) =>
        _environment.RestartAsync(new(_kind, EnvironmentPartNames.Validate(name)), cancellationToken);

    /// <summary>Removes one that was created. One declared in code stays.</summary>
    /// <param name="force">Also when a run or a background command uses it, which then fails. Without it that is refused.</param>
    public ValueTask DeleteAsync(string name, bool force = false, CancellationToken cancellationToken = default) =>
        _environment.DeleteAsync(new(_kind, EnvironmentPartNames.Validate(name)), force, cancellationToken);
}

/// <summary>One sandbox, desktop or other part of a <see cref="RuntimeEnvironment"/>.</summary>
/// <param name="Name">Its name in the environment.</param>
/// <param name="Declared">Whether it was declared in code, and so cannot be deleted.</param>
/// <param name="InUse">Whether a run or a background command uses it now.</param>
/// <param name="Facts">What is known about it, by <see cref="EnvironmentFeatureFacts"/>.</param>
public sealed record RuntimeEnvironmentPart(string Name, bool Declared, bool InUse, IReadOnlyDictionary<string, string> Facts);

/// <summary>That a run, or work it left in the background, uses a sandbox and maybe a desktop and other parts. They are not deleted before it is disposed.</summary>
internal sealed class EnvironmentUse(RuntimeEnvironment environment, IReadOnlyList<EnvironmentPartRef> parts, string by) : IDisposable
{
    internal IReadOnlyList<EnvironmentPartRef> Parts => parts;

    /// <summary>Who uses them, for a message.</summary>
    internal string By => by;

    /// <summary>Another use of the same parts, for work that outlives the run.</summary>
    internal EnvironmentUse For(string operation) => environment.Use(new EnvironmentUse(environment, parts, $"{operation} of {by}"));

    public void Dispose() => environment.Leave(this);
}
