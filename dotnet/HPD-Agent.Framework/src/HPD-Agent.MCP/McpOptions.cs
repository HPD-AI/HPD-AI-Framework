using System.Text.Json;

namespace HPD.Agent.MCP;

/// <summary>Configures SDK-owned MCP protocol negotiation.</summary>
public sealed record McpProtocolOptions
{
    /// <summary>Gets an optional exact protocol revision; null enables SDK negotiation and fallback.</summary>
    public string? ExactVersion { get; set; }
    /// <summary>Gets the maximum duration of discovery-first negotiation with a remote server.</summary>
    public TimeSpan DiscoveryTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Gets how long a local server may take until it answers. One that is started with a command such as <c>npx</c> is downloaded first.
    /// </summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(60);
}

/// <summary>Configures policy surrounding ordinary, MRTR, and task-enabled invocations.</summary>
public sealed class McpInvocationOptions
{
    /// <summary>Gets or sets the maximum accepted input payload size.</summary>
    public int MaxInputPayloadCharacters { get; set; } = 200_000;
    /// <summary>Gets or sets the maximum duration of one client-handler callback.</summary>
    public TimeSpan HandlerTimeout { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Gets or sets whether negotiated remote Tasks support may be used.</summary>
    public bool EnableRemoteTasks { get; set; }
    /// <summary>Gets or sets the application-owned resolver for MCP input requests.</summary>
    public IMcpInputResolver? InputResolver { get; set; }
    /// <summary>Gets or sets the application-owned authority check for sensitive MCP input requests.</summary>
    public IMcpInputAuthorizer? InputAuthorizer { get; set; }
    /// <summary>Gets or sets the application-owned protector for durable task recovery references.</summary>
    public IMcpRecoveryReferenceProtector? RecoveryReferenceProtector { get; set; }
    internal IMcpRemoteTaskAdapter? RemoteTaskAdapter { get; set; }
}

/// <summary>Protects and restores non-secret MCP task identity persisted in an operation journal.</summary>
public interface IMcpRecoveryReferenceProtector
{
    /// <summary>Protects a serialized recovery reference before it is journaled.</summary>
    ValueTask<string> ProtectAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Restores a protected recovery reference before task reconciliation.</summary>
    ValueTask<string> UnprotectAsync(string protectedReference, CancellationToken cancellationToken);
}

/// <summary>Controls initial MCP catalog loading and cache-aware refresh.</summary>
public sealed class McpCatalogOptions
{
    /// <summary>Gets or sets eager versus deferred initial loading.</summary>
    public McpCatalogLoadMode LoadMode { get; set; } = McpCatalogLoadMode.Eager;
    /// <summary>Gets or sets how long expired data may serve only after transient refresh failure.</summary>
    public TimeSpan StaleRetention { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Gets or sets the application ceiling applied to protocol TTL values.</summary>
    public TimeSpan MaximumTtl { get; set; } = TimeSpan.FromHours(1);
    /// <summary>Gets or sets whether invalidation starts coalesced refresh.</summary>
    public bool RefreshOnInvalidation { get; set; } = true;
    /// <summary>Gets or sets whether scope-compatible stale data may survive transient failure.</summary>
    public bool ServeStaleOnTransientFailure { get; set; } = true;
}

/// <summary>Selects initial MCP catalog materialization behavior.</summary>
public enum McpCatalogLoadMode
{
    /// <summary>Load and validate the catalog during agent construction.</summary>
    Eager,
    /// <summary>Load at the first safe capability boundary.</summary>
    Deferred
}

/// <summary>Controls negotiated MCP notification delivery.</summary>
public sealed class McpSubscriptionOptions
{
    /// <summary>Gets or sets whether catalog invalidation notifications are requested.</summary>
    public bool EnableCatalogInvalidation { get; set; }
    /// <summary>Gets or sets explicit resource URIs requested for updates.</summary>
    public IReadOnlyList<string> ResourceUris { get; set; } = [];
    /// <summary>Gets or sets listener failure behavior.</summary>
    public McpSubscriptionFailurePolicy FailurePolicy { get; set; } =
        McpSubscriptionFailurePolicy.ReportAndContinue;
}

/// <summary>Controls behavior when a requested subscription cannot remain active.</summary>
public enum McpSubscriptionFailurePolicy
{
    /// <summary>Emit bounded diagnostics and retain remaining capabilities.</summary>
    ReportAndContinue,
    /// <summary>Fail the owning MCP source revision.</summary>
    FailSource
}

/// <summary>Contains final application-level MCP runtime dependencies and policy.</summary>
public sealed class McpOptions : IDescribesProcessLocalPart
{
    /// <summary>Gets or sets whether failure of one configured server fails the complete source load.</summary>
    public bool FailOnServerError { get; set; } = true;
    /// <summary>Gets protocol negotiation options.</summary>
    public McpProtocolOptions Protocol { get; } = new();
    /// <summary>Gets invocation and MRTR options.</summary>
    public McpInvocationOptions Invocation { get; } = new();
    /// <summary>Gets catalog cache and refresh options.</summary>
    public McpCatalogOptions Catalog { get; } = new();
    /// <summary>Gets subscription options.</summary>
    public McpSubscriptionOptions Subscriptions { get; } = new();
    /// <summary>Gets OAuth options.</summary>
    public McpOAuthOptions OAuth { get; } = new();
    /// <summary>
    /// Lets a local server run on the application's machine, with the rights of the application and outside of every sandbox, wherever its agent
    /// works. Without this, a local server runs where its agent works, in a sandbox of its own. Only code can say this, never a manifest.
    /// </summary>
    /// <param name="serverName">The server's registration name.</param>
    /// <returns>The same options.</returns>
    public McpOptions AllowOnHost(string serverName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        lock (_onHost)
            _onHost.Add(serverName);
        return this;
    }

    private readonly SortedSet<string> _onHost = new(StringComparer.Ordinal);

    internal bool IsAllowedOnHost(string serverName)
    {
        lock (_onHost)
            return _onHost.Contains(serverName);
    }

    /// <summary>Gets or sets an application-owned HTTP client factory for MCP transports.</summary>
    /// <remarks>The returned client is not disposed by HPD; revision disposal releases only the MCP transport.</remarks>
    public Func<McpServerConfig, HttpClient>? HttpClientFactory { get; set; }
    /// <summary>Gets or sets durable, issuer-bound authorization storage.</summary>
    public IMcpAuthorizationStore? AuthorizationStore { get; set; }

    // A definition read describes the policy by its live providers' types, never by their state or credentials.
    string IDescribesProcessLocalPart.Describe(IDictionary<string, string> details)
    {
        details["failOnServerError"] = FailOnServerError ? "true" : "false";
        lock (_onHost)
        {
            if (_onHost.Count > 0)
                details["allowedOnHost"] = string.Join(", ", _onHost);
        }
        if (HttpClientFactory is not null)
        {
            var (declaringType, method) = ProcessLocalDescriptions.DelegateTarget(HttpClientFactory);
            details["httpClientFactory"] = $"{declaringType}.{method}";
        }
        if (AuthorizationStore is not null)
            details["authorizationStore"] = ProcessLocalDescriptions.TypeName(AuthorizationStore.GetType());
        return "MCP runtime policy";
    }

    internal void Validate()
    {
        if (Protocol.DiscoveryTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Protocol.DiscoveryTimeout));
        if (Protocol.StartupTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Protocol.StartupTimeout));
        if (Invocation.MaxInputPayloadCharacters <= 0)
            throw new ArgumentOutOfRangeException(nameof(Invocation.MaxInputPayloadCharacters));
        if (Invocation.HandlerTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Invocation.HandlerTimeout));
        if (Catalog.StaleRetention < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Catalog.StaleRetention));
        if (Catalog.MaximumTtl < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Catalog.MaximumTtl));
        if (OAuth.RegistrationMode == McpOAuthClientRegistrationMode.DynamicRegistration &&
            !OAuth.AllowDynamicRegistration)
            throw new InvalidOperationException("Dynamic MCP client registration requires AllowDynamicRegistration.");
    }
}

/// <summary>Describes one protocol-neutral request for user or host input.</summary>
public sealed record McpInputResolutionContext
{
    /// <summary>Gets the server registration name.</summary>
    public required string ServerName { get; init; }
    /// <summary>Gets the original tool name when reliably known.</summary>
    public string? ToolName { get; init; }
    /// <summary>Gets a generated HPD invocation identifier.</summary>
    public string? InvocationId { get; init; }
    /// <summary>Gets the bounded user-facing request description.</summary>
    public required string Description { get; init; }
    /// <summary>Gets the bounded JSON schema text supplied by the server.</summary>
    public required string Schema { get; init; }
    /// <summary>Gets whether resolving the request requires sensitive-input authority.</summary>
    public bool IsSensitive { get; init; }
}

/// <summary>Contains an application decision for one MCP input request.</summary>
public sealed record McpInputResolution
{
    /// <summary>Gets whether the request was resolved.</summary>
    public required bool Resolved { get; init; }
    /// <summary>Gets the resolved protocol-neutral JSON value.</summary>
    public JsonElement? Value { get; init; }
    /// <summary>Gets a bounded rejection reason.</summary>
    public string? RejectionReason { get; init; }
}

/// <summary>Resolves SDK-owned MRTR input requests through application policy.</summary>
public interface IMcpInputResolver
{
    /// <summary>Resolves or rejects one requested input.</summary>
    ValueTask<McpInputResolution> ResolveAsync(
        McpInputResolutionContext context,
        CancellationToken cancellationToken);
}

/// <summary>Authorizes an MCP input request before any application resolver receives it.</summary>
public interface IMcpInputAuthorizer
{
    /// <summary>Returns whether the current invocation may expand authority to resolve the request.</summary>
    ValueTask<bool> AuthorizeAsync(
        McpInputResolutionContext context,
        CancellationToken cancellationToken);
}

/// <summary>Identifies one normalized MCP resource registration independently from display name.</summary>
public sealed record McpResourceRegistrationId
{
    private McpResourceRegistrationId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value;
    }

    /// <summary>Gets the normalized registration identifier.</summary>
    public string Value { get; }

    /// <summary>Creates a validated resource-registration identifier.</summary>
    public static McpResourceRegistrationId Create(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return new(value);
    }
}

/// <summary>Stores a versioned SDK token envelope bound to resource, issuer, client, and scope.</summary>
public sealed record McpAuthorizationRecord
{
    /// <summary>Gets the storage schema version.</summary>
    public required int Version { get; init; }
    /// <summary>Gets the normalized MCP resource-registration identity bound to this envelope.</summary>
    public required string ResourceRegistrationId { get; init; }
    /// <summary>Gets the normalized authorization-server issuer.</summary>
    public required string Issuer { get; init; }
    /// <summary>Gets the OAuth client identifier.</summary>
    public required string ClientId { get; init; }
    /// <summary>Gets normalized scopes.</summary>
    public required IReadOnlyList<string> Scopes { get; init; }
    /// <summary>Gets the protected SDK token-container payload.</summary>
    public required byte[] ProtectedTokenContainer { get; init; }
}

/// <summary>Persists issuer-bound MCP authorization state for one resource registration.</summary>
public interface IMcpAuthorizationStore
{
    /// <summary>Loads the current final record for a resource registration.</summary>
    ValueTask<McpAuthorizationRecord?> LoadAsync(
        McpResourceRegistrationId resource,
        CancellationToken cancellationToken);
    /// <summary>Atomically replaces the final record for a resource registration.</summary>
    ValueTask SaveAsync(
        McpResourceRegistrationId resource,
        McpAuthorizationRecord record,
        CancellationToken cancellationToken);
    /// <summary>Deletes authorization state for a resource registration.</summary>
    ValueTask DeleteAsync(
        McpResourceRegistrationId resource,
        CancellationToken cancellationToken);
}
