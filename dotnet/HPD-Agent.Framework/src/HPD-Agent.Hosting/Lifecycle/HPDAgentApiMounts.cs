using System.Collections.Concurrent;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// Records where each hosted agent's HTTP API is mounted, so a consumer in the same host, such as
/// Agent Studio, can call it without configuring the path a second time.
/// </summary>
public sealed class HPDAgentApiMounts
{
    private readonly ConcurrentDictionary<HPDAgentHost, string> _mounts = new(ReferenceEqualityComparer.Instance);

    /// <summary>Records that <paramref name="host"/>'s API is mounted at <paramref name="routePrefix"/>.</summary>
    /// <param name="host">The hosted agent whose API was mapped.</param>
    /// <param name="routePrefix">The app-root route prefix, such as <c>/api/hpd</c>, or an empty string for the root.</param>
    public void Record(HPDAgentHost host, string routePrefix)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(routePrefix);
        _mounts[host] = "/" + routePrefix.Trim('/');
    }

    /// <summary>Gets the path <paramref name="host"/>'s API is mounted at.</summary>
    public bool TryGetRoutePrefix(HPDAgentHost host, out string routePrefix)
    {
        ArgumentNullException.ThrowIfNull(host);
        return _mounts.TryGetValue(host, out routePrefix!);
    }
}
