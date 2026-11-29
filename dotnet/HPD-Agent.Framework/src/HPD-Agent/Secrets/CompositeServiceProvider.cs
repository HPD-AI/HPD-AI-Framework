using System;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Secrets;

/// <summary>
/// Wraps an existing service provider with exact singleton overrides owned by an agent build.
/// </summary>
internal class CompositeServiceProvider : IServiceProvider
{
    private readonly IServiceProvider _inner;
    private readonly IReadOnlyDictionary<Type, object> _overrides;

    /// <summary>Creates a provider overlay from the supplied singleton instances.</summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Every overlay service is instantiated by the runtime builder, so its concrete type and interface metadata are statically reachable.")]
    public CompositeServiceProvider(IServiceProvider? inner, params object[] services)
    {
        _inner = inner ?? new ServiceCollection().BuildServiceProvider();
        ArgumentNullException.ThrowIfNull(services);
        var overrides = new Dictionary<Type, object>();
        foreach (var service in services)
        {
            ArgumentNullException.ThrowIfNull(service);
            foreach (var contract in service.GetType().GetInterfaces().Append(service.GetType()))
                overrides[contract] = service;
        }
        _overrides = overrides;
    }

    private CompositeServiceProvider(IServiceProvider inner, IReadOnlyDictionary<Type, object> overrides)
    {
        _inner = inner;
        _overrides = overrides;
    }

    /// <summary>The same overlay with <paramref name="service"/> answering exactly <paramref name="contract"/>.</summary>
    internal CompositeServiceProvider With(Type contract, object service)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(service);
        var overrides = new Dictionary<Type, object>(_overrides) { [contract] = service };
        return new(_inner, overrides);
    }

    /// <summary>The same overlay over another provider, such as a scope created from the inner one.</summary>
    internal CompositeServiceProvider WithInner(IServiceProvider inner) => new(inner, _overrides);

    public object? GetService(Type serviceType)
    {
        return _overrides.TryGetValue(serviceType, out var service)
            ? service
            : _inner.GetService(serviceType);
    }
}
