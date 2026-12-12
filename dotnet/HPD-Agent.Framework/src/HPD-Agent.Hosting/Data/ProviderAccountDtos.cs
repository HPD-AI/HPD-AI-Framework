namespace HPD.Agent.Hosting.Data;

/// <summary>One provider account a sign-in operation acts on.</summary>
/// <param name="ProviderKey">The canonical provider key.</param>
/// <param name="BackendKey">The provider backend that signs in, for example <c>codex</c>.</param>
/// <param name="AccountId">The host's label for the account, for example <c>work</c>; an agent names it to use the account.</param>
public sealed record ProviderAccountRequest(string ProviderKey, string BackendKey, string AccountId);

/// <summary>One way a composed provider signs accounts in.</summary>
/// <param name="ProviderKey">The canonical provider key.</param>
/// <param name="BackendKey">The backend that signs in.</param>
/// <param name="Flows">The flows offered, by <see cref="Providers.ProviderAuthorizationFlow"/> name.</param>
/// <param name="SupportsRevocation">Whether signing out also revokes the grant at the provider.</param>
public sealed record ProviderSignInMethodDto(
    string ProviderKey,
    string BackendKey,
    IReadOnlyList<string> Flows,
    bool SupportsRevocation);

/// <summary>One signed-in account; never its tokens.</summary>
/// <param name="ProviderKey">The canonical provider key.</param>
/// <param name="BackendKey">The backend the account signed in with.</param>
/// <param name="AccountId">The host's label for the account.</param>
/// <param name="Status">
/// <see cref="Providers.ProviderAuthorizationStatusKind"/> by name, or <c>Unknown</c> when the current composition can
/// no longer derive the account's sign-in.
/// </param>
/// <param name="ExpiresAt">When the current access token expires, when known.</param>
public sealed record ProviderAccountDto(
    string ProviderKey,
    string BackendKey,
    string AccountId,
    string Status,
    DateTimeOffset? ExpiresAt);

/// <summary>One connection test: a small real request with exactly one credential.</summary>
/// <param name="ProviderKey">The canonical provider key.</param>
/// <param name="BackendKey">The backend to call.</param>
/// <param name="Authentication">The API key or account to use; never the key itself.</param>
/// <param name="ModelId">The model to ask.</param>
public sealed record ProviderConnectionTestRequest(
    string ProviderKey,
    string BackendKey,
    Providers.ProviderAuthentication Authentication,
    string ModelId);

/// <summary>What a connection test found. Never contains a key, token or provider response text.</summary>
/// <param name="Succeeded">Whether the provider answered.</param>
/// <param name="Elapsed">How long the request took.</param>
/// <param name="Failure">Why it failed, safe to show; null when it succeeded.</param>
public sealed record ProviderConnectionTestResult(bool Succeeded, TimeSpan Elapsed, string? Failure);

/// <summary>Starts a sign-in for the account named by the route.</summary>
/// <param name="Flow">The <see cref="Providers.ProviderAuthorizationFlow"/> name, for example <c>AuthorizationCodePkce</c> or <c>DeviceAuthorization</c>.</param>
public sealed record BeginProviderSignInRequest(string Flow);

/// <summary>Finishes a browser sign-in for the account named by the route.</summary>
/// <param name="TransactionId">The transaction id of the challenge that <c>BeginSignIn</c> returned.</param>
/// <param name="CallbackUri">The URL the provider redirected the browser to. It carries the authorization code; never log it.</param>
public sealed record CompleteProviderBrowserSignInRequest(string TransactionId, Uri CallbackUri);

/// <summary>A connection test for the provider and backend named by the route.</summary>
/// <param name="Authentication">The API key or account to use; never the key itself.</param>
/// <param name="ModelId">The model to ask.</param>
public sealed record TestProviderConnectionRequest(Providers.ProviderAuthentication Authentication, string ModelId);
