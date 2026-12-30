using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// Where programs run that work for an agent without being its commands, such as a tool server: where the agent's run works, with the folders and
/// the internet access the run has. Two that are equal are the same place with the same access. Every run has one
/// (<see cref="Middleware.IRuntimeCapabilityRegistry"/>), and so has the loading of an agent's capabilities.
/// </summary>
internal sealed class AgentCompanions : IEquatable<AgentCompanions>
{
    private readonly AgentRuntime _runtime;
    private readonly AgentConfig _agent;
    private readonly RunPlace _place;
    private readonly AgentEnvironmentSettings _settings;

    /// <param name="runtime">The runtime that has the environments.</param>
    /// <param name="agent">The agent they work for.</param>
    /// <param name="run">The run they work for; null for what the agent's definition says.</param>
    internal AgentCompanions(AgentRuntime runtime, AgentConfig agent, AgentRunConfig? run)
    {
        _runtime = runtime;
        _agent = agent;
        _place = run is null ? RunPlace.OfAgent(agent.Environment, null) : RunPlace.Of(run, agent.Environment);
        var settings = EnvironmentSettings.ForRun(agent.Environment, run);
        // The rest is what the agent itself works with, and has no part in what a companion may do.
        _settings = new AgentEnvironmentSettings
        {
            Sandbox = _place.Sandbox == EnvironmentPartNames.Default ? null : _place.Sandbox,
            Files = settings.Files,
            Internet = settings.Internet,
        };
    }

    /// <summary>
    /// Whether the application declared no environment at all, so that everything runs on its machine. An environment that is only missing here
    /// does not count: what was to be limited must not run without limits.
    /// </summary>
    internal bool OnHost => _place == RunPlace.Default && !_runtime.Environments.AnyDeclared;

    /// <summary>The place, for messages.</summary>
    internal string Place => $"sandbox '{_settings.Sandbox ?? EnvironmentPartNames.Default}' of environment '{_place.Environment}'";

    /// <summary>Starts a program there. It is the caller's to dispose.</summary>
    /// <exception cref="AgentEnvironmentException">The place is missing, cannot keep to the settings, or cannot run such programs.</exception>
    internal ValueTask<IAgentCompanion> StartAsync(AgentCompanionRequest request, CancellationToken cancellationToken) =>
        Environment().StartCompanionAsync(_settings, request, cancellationToken);

    /// <summary>Says that a program there is being used, so that its sandbox is not deleted under it.</summary>
    internal IDisposable Use(string by) => Environment().Use(_settings, $"{by} for agent '{_agent.Name}'");

    private RuntimeEnvironment Environment() =>
        _runtime.Environments.For(_place, _agent, _runtime.Composition) ??
        throw RuntimeEnvironments.Missing(_place.Environment, _runtime.Environments.Select(static environment => environment.Name));

    public bool Equals(AgentCompanions? other) =>
        other is not null && ReferenceEquals(_runtime, other._runtime) && _place.Environment == other._place.Environment && _settings == other._settings;

    public override bool Equals(object? other) => Equals(other as AgentCompanions);
    public override int GetHashCode() => HashCode.Combine(_place.Environment, _settings);
}
