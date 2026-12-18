namespace HPD.Agent.Providers;

/// <summary>Defines the runtime boundary that owns a transferred override.</summary>
public enum RuntimeOverrideLifetime
{
    /// <summary>The owning agent runtime.</summary>
    Agent,
    /// <summary>One agent run.</summary>
    Run,
    /// <summary>One stateful provider component.</summary>
    Component
}

/// <summary>A runtime-only borrowed or transferred provider client.</summary>
public abstract class ClientOverride<TClient> where TClient : class
{
    private protected ClientOverride(
        TClient client,
        string? providerKey,
        string? backendKey,
        string? operationAdapterKey)
    {
        Client = client ?? throw new ArgumentNullException(nameof(client));
        ProviderKey = providerKey;
        BackendKey = backendKey;
        OperationAdapterKey = operationAdapterKey;
    }

    /// <summary>Gets the runtime client.</summary>
    public TClient Client { get; }
    /// <summary>
    /// Gets the optional provider identity used for capability validation and usage attribution. When null, the
    /// family configuration's provider is used when it selects one with a backend, otherwise <c>host</c>.
    /// </summary>
    public string? ProviderKey { get; }
    /// <summary>
    /// Gets the optional backend identity. When null, the family configuration's backend is used when it selects the
    /// same provider, otherwise <c>custom</c>.
    /// </summary>
    public string? BackendKey { get; }
    /// <summary>
    /// Gets the optional generated operation-adapter identity. When null, the client's declared usage adapter is used,
    /// otherwise <c>{provider}/{backend}/{family}</c>.
    /// </summary>
    public string? OperationAdapterKey { get; }

    /// <summary>
    /// Whether the client is a host-supplied client without a provider identity of its own. Its execution
    /// identity comes from the family configuration's provider when one is selected, otherwise from the
    /// <c>host/custom</c> identity.
    /// </summary>
    internal bool HostOwnedIdentity { get; private init; }

    /// <summary>
    /// The execution identity of this override for <paramref name="family"/>. Identity the override leaves out is
    /// derived: the provider and backend from <paramref name="config"/> when it selects them (otherwise <c>host</c> and
    /// <c>custom</c>), the operation adapter from <paramref name="usageAdapter"/> or the provider, backend and family.
    /// </summary>
    internal ProviderClientExecutionIdentity CreateExecutionIdentity(
        ProviderClientFamily family,
        IProviderClientSettings? config,
        string? usageAdapter = null)
    {
        var configuredProvider = Blank(config?.Provider?.Key);
        var configuredBackend = Blank(config?.Provider?.Backend);
        string provider;
        string backend;
        if (Blank(ProviderKey) is { } declared)
        {
            provider = declared;
            backend = Blank(BackendKey)
                ?? (string.Equals(declared, configuredProvider, StringComparison.OrdinalIgnoreCase) ? configuredBackend : null)
                ?? "custom";
        }
        else if (configuredProvider is not null && (Blank(BackendKey) ?? configuredBackend) is { } selected)
        {
            provider = configuredProvider;
            backend = selected;
        }
        else
        {
            provider = "host";
            backend = Blank(BackendKey) ?? "custom";
        }
        var adapter = Blank(OperationAdapterKey) ?? Blank(usageAdapter) ?? $"{provider}/{backend}/{family}";
        return ProviderClientExecutionIdentity.CreateSafe(
            provider, backend, family, config?.ModelName, adapter, Blank(usageAdapter) ?? provider);

        static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>A client whose lifetime remains owned by the caller.</summary>
    public sealed class Borrowed : ClientOverride<TClient>
    {
        internal Borrowed(TClient client, string? providerKey, string? backendKey, string? operationAdapterKey)
            : base(client, providerKey, backendKey, operationAdapterKey) { }
    }

    /// <summary>A client whose owner transfers exactly once to an HPD runtime handle.</summary>
    public sealed class Transferred : ClientOverride<TClient>
    {
        private int _consumed;
        internal Transferred(
            TClient client,
            IAsyncDisposable owner,
            RuntimeOverrideLifetime lifetime,
            string? providerKey,
            string? backendKey,
            string? operationAdapterKey)
            : base(client, providerKey, backendKey, operationAdapterKey)
        {
            Owner = owner ?? throw new ArgumentNullException(nameof(owner));
            Lifetime = lifetime;
        }
        internal IAsyncDisposable Owner { get; }
        internal RuntimeOverrideLifetime Lifetime { get; }
        internal bool TryConsume() => Interlocked.Exchange(ref _consumed, 1) == 0;
    }

    /// <summary>Creates a borrowed runtime override.</summary>
    /// <param name="client">The client; its lifetime stays the caller's.</param>
    /// <param name="providerKey">The provider the client stands for; optional (see <see cref="ProviderKey"/>).</param>
    /// <param name="backendKey">The provider's backend; optional (see <see cref="BackendKey"/>).</param>
    /// <param name="operationAdapterKey">The operation adapter; optional (see <see cref="OperationAdapterKey"/>).</param>
    public static ClientOverride<TClient> Borrow(
        TClient client,
        string? providerKey = null,
        string? backendKey = null,
        string? operationAdapterKey = null) =>
        new Borrowed(client, providerKey, backendKey, operationAdapterKey);

    /// <summary>
    /// Creates a single-transfer override for a host-supplied client that declares no provider identity.
    /// </summary>
    internal static ClientOverride<TClient> TransferHostOwned(
        TClient client,
        IAsyncDisposable owner,
        RuntimeOverrideLifetime lifetime) =>
        new Transferred(client, owner, lifetime, null, null, null) { HostOwnedIdentity = true };

    /// <summary>Creates an unconsumed single-transfer runtime override.</summary>
    /// <param name="client">The client.</param>
    /// <param name="owner">Disposed when the runtime boundary named by <paramref name="lifetime"/> ends.</param>
    /// <param name="lifetime">The runtime boundary that owns the client.</param>
    /// <param name="providerKey">The provider the client stands for; optional (see <see cref="ProviderKey"/>).</param>
    /// <param name="backendKey">The provider's backend; optional (see <see cref="BackendKey"/>).</param>
    /// <param name="operationAdapterKey">The operation adapter; optional (see <see cref="OperationAdapterKey"/>).</param>
    public static ClientOverride<TClient> Transfer(
        TClient client,
        IAsyncDisposable owner,
        RuntimeOverrideLifetime lifetime,
        string? providerKey = null,
        string? backendKey = null,
        string? operationAdapterKey = null) =>
        new Transferred(client, owner, lifetime, providerKey, backendKey, operationAdapterKey);
}

/// <summary>Creates an owned provider component using the uniform asynchronous construction shape.</summary>
public sealed class ComponentFactoryOverride<TComponent> where TComponent : class
{
    /// <summary>Gets the runtime-only component construction factory.</summary>
    public required Func<ProviderComponentLifetimeContext, CancellationToken,
        ValueTask<ProviderClientConstruction<TComponent>>> Factory { get; init; }

    /// <summary>Gets the optional provider identity used for capability validation.</summary>
    public string? ProviderKey { get; init; }

    /// <summary>Gets the optional backend identity used for capability validation.</summary>
    public string? BackendKey { get; init; }

    /// <summary>Gets the optional generated operation-adapter identity.</summary>
    public string? OperationAdapterKey { get; init; }
}
