using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// The effective catalog captured once for a group submission: the AIFunction map that name resolution runs against.
/// It is the only name-resolution authority. Nested groups submitted from a body of a call resolve against the
/// same captured catalog, so no activation can change what a name means inside a nested group.
/// </summary>
/// <remarks>
/// The captured map never changes. <see cref="Revoke"/> marks names whose functions left the catalog after capture
/// (for example a capability that was withdrawn); a prepared call for a revoked name fails with a typed
/// <c>UnknownTarget("catalog_revoked")</c> instead of running.
/// </remarks>
internal sealed class InvocationCatalog
{
    /// <summary>Stable reason code of a call whose function left the catalog before it ran.</summary>
    internal const string RevokedReasonCode = "catalog_revoked";

    private readonly IReadOnlyDictionary<string, AIFunction> _functions;
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public InvocationCatalog(IReadOnlyDictionary<string, AIFunction>? functions)
    {
        _functions = functions ?? new Dictionary<string, AIFunction>(StringComparer.Ordinal);
    }

    /// <summary>The captured functions by name.</summary>
    public IReadOnlyDictionary<string, AIFunction> Functions => _functions;

    /// <summary>Finds a function by exact name in the captured catalog. A revoked name still resolves; check <see cref="IsRevoked"/>.</summary>
    public AIFunction? Find(string? name) =>
        name is not null && _functions.TryGetValue(name, out var function) ? function : null;

    /// <summary>True when the captured catalog holds a function with this exact name.</summary>
    public bool Contains(string? name) => name is not null && _functions.ContainsKey(name);

    /// <summary>Marks names as having left the catalog. Calls prepared against them no longer run.</summary>
    public void Revoke(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        lock (_gate)
            foreach (var name in names)
                _revoked.Add(name);
    }

    /// <summary>True when the name was revoked after capture.</summary>
    public bool IsRevoked(string? name)
    {
        if (name is null) return false;
        lock (_gate) return _revoked.Contains(name);
    }
}
