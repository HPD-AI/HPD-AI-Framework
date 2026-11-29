using System.Collections;

namespace HPD.Agent;

/// <summary>Generated harness registrations keyed by their exact activation identity.</summary>
internal sealed class ToolHarnessCatalog : IReadOnlyDictionary<string, ToolHarnessFactory>
{
    private readonly Dictionary<string, ToolHarnessFactory> _identities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolHarnessFactory> _originals = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, ToolHarnessFactory> _types = [];

    internal void Register(ToolHarnessFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var identity = factory.ActivationIdentity;
        if (_identities.TryGetValue(identity, out var existing))
        {
            var original = _originals[identity];
            if (!ReferenceEquals(original, factory) && !original.Equals(factory) && !existing.Equals(factory))
                throw new InvalidOperationException($"Conflicting ToolHarness registrations for identity '{identity}'.");
            return;
        }
        if (_types.TryGetValue(factory.ToolHarnessType, out existing))
            throw new InvalidOperationException(
                $"ToolHarness type '{factory.ToolHarnessType}' has conflicting identities '{existing.ActivationIdentity}' and '{identity}'.");

        var originalFactory = factory;
        var middlewareSettings = (factory.Middleware ?? []).Concat(factory.EagerMiddleware ?? [])
            .Select(descriptor => descriptor.Config).OfType<ConfigDefinition>().ToArray();
        if (middlewareSettings.Length > 0 && factory.Configuration is not ComposedHarnessConfigurationContract)
            factory = factory with { Configuration = new ComposedHarnessConfigurationContract(factory.Configuration, middlewareSettings) };

        _originals.Add(identity, originalFactory);
        _identities.Add(identity, factory);
        _types.Add(factory.ToolHarnessType, factory);
    }

    internal bool TryGetByType(Type type, out ToolHarnessFactory factory) => _types.TryGetValue(type, out factory!);

    /// <summary>Gets the registration of <paramref name="identity"/> as generated, before middleware settings are composed into it.</summary>
    internal ToolHarnessFactory Original(string identity) => _originals[identity];

    public bool TryGetValue(string key, out ToolHarnessFactory value) => _identities.TryGetValue(key, out value!);

    public ToolHarnessFactory this[string key] => TryGetValue(key, out var factory)
        ? factory : throw new KeyNotFoundException($"ToolHarness '{key}' was not found.");
    public bool ContainsKey(string key) => _identities.ContainsKey(key);
    public IEnumerable<string> Keys => _identities.Keys;
    public IEnumerable<ToolHarnessFactory> Values => _identities.Values;
    public int Count => _identities.Count;
    public IEnumerator<KeyValuePair<string, ToolHarnessFactory>> GetEnumerator() => _identities.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
