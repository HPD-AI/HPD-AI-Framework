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
    private readonly Dictionary<string, RuntimeEnvironment> _byName;

    internal RuntimeEnvironments(IReadOnlyDictionary<string, IAgentEnvironment> environments, string runtimeId, TimeProvider? time) =>
        _byName = environments.ToDictionary(
            entry => entry.Key, entry => new RuntimeEnvironment(entry.Key, entry.Value, runtimeId, time), StringComparer.Ordinal);

    public int Count => _byName.Count;

    /// <summary>The environment with this name; throws when the runtime does not have it.</summary>
    public RuntimeEnvironment this[string name] => TryGet(name, out var environment) ? environment : throw Missing(name, _byName.Keys);

    public bool TryGet(string name, [NotNullWhen(true)] out RuntimeEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out environment);
    }

    public IEnumerator<RuntimeEnvironment> GetEnumerator() => _byName.Values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The environment agents work in that name none, where the session names none either.</summary>
    internal RuntimeEnvironment? Default => _byName.GetValueOrDefault(EnvironmentPartNames.Default);

    /// <summary>The environment one run of the agent works in; null when nothing named one and the runtime has no default one.</summary>
    /// <exception cref="AgentEnvironmentException">The place is gone, or does not have what the agent needs.</exception>
    internal RuntimeEnvironment? For(RunPlace place, AgentConfig agent, AgentRuntimeComposition composition)
    {
        if (place is { Environment: EnvironmentPartNames.Default, Sandbox: null })
            return Default;
        var environment = this[place.Environment];
        // The definition was checked when the agent was added, against the place it names itself.
        if (agent.Environment is null or { Name: null, Sandbox: null })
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

        return environment;
    }

    /// <summary>Refuses a place the runtime does not have.</summary>
    internal void Check(SessionPlace place)
    {
        var features = this[place.Environment ?? EnvironmentPartNames.Default].Features;
        if (place.Sandbox is not { } sandbox)
            return;
        var known = features[EnvironmentFeatureIds.Commands]?.Parts.Select(static part => part.Name).ToArray() ?? [];
        if (!known.Contains(sandbox) && (sandbox != EnvironmentPartNames.Default || known.Length > 0))
        {
            throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing,
                $"Environment '{place.Environment ?? EnvironmentPartNames.Default}' has no sandbox named '{sandbox}'. It has {(known.Length == 0 ? "none" : string.Join(", ", known))}.");
        }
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
