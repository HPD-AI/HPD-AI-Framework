using System.Collections;
using System.Diagnostics.CodeAnalysis;
using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// The environments of a runtime, by name. The one given to <see cref="AgentRuntimeBuilder.WithEnvironment"/> is named <c>default</c>; an agent
/// that names none works there. Each opens, fails and closes by itself.
/// </summary>
public sealed class RuntimeEnvironments : IReadOnlyCollection<RuntimeEnvironment>
{
    private readonly string _runtimeId;
    private readonly TimeProvider? _time;
    private readonly HashSet<string> _declared;
    private readonly Lock _changing = new();
    private bool _closed;

    // Replaced as a whole under the lock, and read without it.
    private volatile IReadOnlyDictionary<string, RuntimeEnvironment> _byName;

    internal RuntimeEnvironments(IReadOnlyDictionary<string, IAgentEnvironment> environments, string runtimeId, TimeProvider? time)
    {
        (_runtimeId, _time) = (runtimeId, time);
        _byName = environments.ToDictionary(entry => entry.Key, entry => Create(entry.Key, entry.Value), StringComparer.Ordinal);
        _declared = _byName.Keys.ToHashSet(StringComparer.Ordinal);
    }

    private RuntimeEnvironment Create(string name, IAgentEnvironment environment) => new(name, environment, _runtimeId, _time);

    /// <summary>
    /// Adds an environment while the runtime runs. Its settings are checked at once, and it opens when an agent first needs it. The agents that
    /// were declared in code do not know it; a run, a stored agent, or a subagent of a run there works in it.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The name exists, or the environment's settings contradict each other.</exception>
    public RuntimeEnvironment Add(string name, IAgentEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (EnvironmentPartNames.Validate(name) == EnvironmentPartNames.Default)
            throw new ArgumentException("The default environment is set when the runtime is built, with WithEnvironment.", nameof(name));
        _ = environment.Features;
        lock (_changing)
        {
            ObjectDisposedException.ThrowIf(_closed, typeof(AgentRuntime));
            if (_byName.ContainsKey(name))
                throw new AgentEnvironmentException(EnvironmentErrorCodes.PartExists, $"The runtime already has an environment named '{name}'.");
            var added = Create(name, environment);
            _byName = new Dictionary<string, RuntimeEnvironment>(_byName, StringComparer.Ordinal) { [name] = added };
            return added;
        }
    }

    /// <summary>Removes an environment that was added while the runtime runs, and closes what the runtime opened of it.</summary>
    /// <param name="name">Its name in the runtime. One declared in code stays.</param>
    /// <param name="force">Also when a run or a background command works in it, which then fails. Without it that is refused.</param>
    /// <param name="cancellationToken">Not observed once the environment is closing.</param>
    public async ValueTask RemoveAsync(string name, bool force = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeEnvironment removed;
        lock (_changing)
        {
            removed = this[name];
            if (_declared.Contains(name))
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.PartDeclared, $"Environment '{name}' was declared in code, so it stays while the runtime runs.");
            removed.Retire(force);
            var left = new Dictionary<string, RuntimeEnvironment>(_byName, StringComparer.Ordinal);
            left.Remove(name);
            _byName = left;
        }

        await removed.CloseAsync().ConfigureAwait(false);
    }

    /// <summary>Adds nothing from now on, and lists what is to be closed.</summary>
    internal IReadOnlyCollection<RuntimeEnvironment> Close()
    {
        lock (_changing)
        {
            _closed = true;
            return [.. _byName.Values];
        }
    }

    /// <summary>What each offers now.</summary>
    internal IReadOnlyDictionary<string, EnvironmentFeatures> Offered() =>
        _byName.ToDictionary(static entry => entry.Key, static entry => entry.Value.Features, StringComparer.Ordinal);

    public int Count => _byName.Count;

    /// <summary>Whether the application declared one. Without, its agents work on its machine.</summary>
    internal bool AnyDeclared => _declared.Count > 0;

    /// <summary>The environment with this name; throws when the runtime does not have it.</summary>
    public RuntimeEnvironment this[string name] => TryGet(name, out var environment) ? environment : throw Missing(name, _byName.Keys);

    public bool TryGet(string name, [NotNullWhen(true)] out RuntimeEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out environment);
    }

    public IEnumerator<RuntimeEnvironment> GetEnumerator() => _byName.Values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The environment of agents that name none and were started by no run that works elsewhere.</summary>
    internal RuntimeEnvironment? Default => _byName.GetValueOrDefault(EnvironmentPartNames.Default);

    /// <summary>The environment one run of the agent works in; null when that is the default one and the runtime has none.</summary>
    /// <exception cref="AgentEnvironmentException">The place is gone, or does not have what the agent needs.</exception>
    internal RuntimeEnvironment? For(RunPlace place, AgentConfig agent, AgentRuntimeComposition composition)
    {
        // The agent was checked against the place its definition says when it was added.
        if (place != RunPlace.OfAgent(agent.Environment, null))
        {
            var errors = new List<string>();
            Validation.AgentCompositionChecks.CheckEnvironment(
                agent, (agent.Environment ?? new()) with { Name = place.Environment, Sandbox = place.Sandbox }, composition, errors);
            if (errors.Count > 0)
            {
                throw new AgentEnvironmentException(
                    errors.Any(static error => error.StartsWith(EnvironmentErrorCodes.PartMissing, StringComparison.Ordinal))
                        ? EnvironmentErrorCodes.PartMissing
                        : EnvironmentErrorCodes.FeatureMissing,
                    $"Agent '{agent.Name}' cannot work where this run does. {string.Join(" ", errors)}");
            }
        }

        return place == RunPlace.Default ? Default : this[place.Environment];
    }

    /// <summary>Forgets what a deleted thread had.</summary>
    internal void Forget(ThreadKey thread)
    {
        foreach (var environment in _byName.Values)
            environment.Forget(thread);
    }

    internal static AgentEnvironmentException Missing(string name, IEnumerable<string> known) =>
        new(EnvironmentErrorCodes.PartMissing, MissingText(name, known));

    internal static string MissingText(string name, IEnumerable<string> known) =>
        $"The runtime has no environment named '{name}'. It has {(known.Any() ? string.Join(", ", known.Order(StringComparer.Ordinal)) : "none")}.";
}
