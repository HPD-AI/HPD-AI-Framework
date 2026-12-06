using HPD.Agent.Hosting.Data;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// Signs provider accounts in and out for the hosted runtime. Every operation names a provider, backend and account;
/// the runtime derives the rest (scope, audience, store) exactly as an agent's chat client does, so an account signed in
/// here is the one an agent naming that account uses. Never exposes tokens or decrypted sessions.
/// </summary>
public interface IProviderAccountManagementService
{
    /// <summary>The composed providers' OAuth sign-in methods.</summary>
    IReadOnlyList<ProviderSignInMethodDto> ListSignInMethods();

    /// <summary>The accounts signed in for the runtime's authorization scope, with their current status.</summary>
    ValueTask<IReadOnlyList<ProviderAccountDto>> ListAccountsAsync(CancellationToken cancellationToken = default);

    /// <summary>Starts signing <paramref name="account"/> in and returns the challenge to show the user.</summary>
    ValueTask<ProviderAuthorizationChallenge> BeginSignInAsync(
        ProviderAccountRequest account, ProviderAuthorizationFlow flow, CancellationToken cancellationToken = default);

    /// <summary>Finishes a browser sign-in with the URL the provider redirected the browser to.</summary>
    ValueTask CompleteBrowserSignInAsync(
        ProviderAccountRequest account, BrowserAuthorizationResponse response, CancellationToken cancellationToken = default);

    /// <summary>Advances a device sign-in by at most one provider step.</summary>
    ValueTask<ProviderDeviceAuthorizationStatus> AdvanceDeviceSignInAsync(
        ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default);

    /// <summary>Cancels a device sign-in without changing an existing session.</summary>
    ValueTask CancelDeviceSignInAsync(
        ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default);

    /// <summary>Revokes the account's grant where the provider supports it, then deletes the local session.</summary>
    ValueTask<ProviderDisconnectResult> SignOutAsync(
        ProviderAccountRequest account, CancellationToken cancellationToken = default);
}

/// <summary>Default sign-in management over the hosted runtime's provider authentication coordinator.</summary>
public sealed class ProviderAccountManagementService(HPDAgentHost host) : IProviderAccountManagementService
{
    private readonly HPDAgentHost _host = host ?? throw new ArgumentNullException(nameof(host));

    /// <inheritdoc />
    public IReadOnlyList<ProviderSignInMethodDto> ListSignInMethods()
    {
        var runtime = _host.Runtime;
        if (runtime.Services.GetService<IProviderAuthenticationStrategyRegistry>() is not { } strategies) return [];
        var composed = runtime.Composition.Providers.Select(static provider => provider.Key).ToHashSet(StringComparer.Ordinal);
        return [.. strategies.Descriptors
            .Where(descriptor => descriptor.Kind == ProviderAuthenticationKind.OAuth && composed.Contains(descriptor.ProviderKey))
            .Select(static descriptor => new ProviderSignInMethodDto(
                descriptor.ProviderKey,
                descriptor.BackendKey,
                [.. descriptor.Flows.Select(static flow => flow.ToString())],
                descriptor.SupportsRevocation))];
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ProviderAccountDto>> ListAccountsAsync(CancellationToken cancellationToken = default)
    {
        if (_host.Runtime.Services.GetService<IProviderAuthorizationStoreRegistry>() is not { } stores) return [];
        ProviderAuthorizationStoreRegistration store;
        try { store = stores.Resolve(null); }
        catch (InvalidOperationException) { return []; }
        var coordinator = Coordinator();
        var accounts = new List<ProviderAccountDto>();
        foreach (var identity in await store.Store.ListAsync(Clients().AuthorizationScope, cancellationToken).ConfigureAwait(false))
        {
            var account = new ProviderAccountRequest(identity.ProviderKey, identity.BackendKey, identity.AccountId);
            ProviderAuthorizationStatus? status = null;
            try
            {
                status = await coordinator.GetStatusAsync(await PrepareAsync(account, cancellationToken).ConfigureAwait(false),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A sign-in the current composition can no longer derive (a removed provider or changed audience)
                // is still listed, so it can be seen; its status is unknown.
            }
            accounts.Add(new ProviderAccountDto(account.ProviderKey, account.BackendKey, account.AccountId,
                status?.Status.ToString() ?? "Unknown", status?.ExpiresAt));
        }
        return accounts;
    }

    /// <inheritdoc />
    public async ValueTask<ProviderAuthorizationChallenge> BeginSignInAsync(
        ProviderAccountRequest account, ProviderAuthorizationFlow flow, CancellationToken cancellationToken = default) =>
        await Coordinator().BeginAuthorizationAsync(new BeginProviderAuthorizationRequest
        {
            Plan = await PrepareAsync(account, cancellationToken).ConfigureAwait(false),
            Flow = flow
        }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask CompleteBrowserSignInAsync(
        ProviderAccountRequest account, BrowserAuthorizationResponse response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        await Coordinator().CompleteBrowserAuthorizationAsync(
            await PrepareAsync(account, cancellationToken).ConfigureAwait(false), response, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProviderDeviceAuthorizationStatus> AdvanceDeviceSignInAsync(
        ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        return await Coordinator().AdvanceDeviceAuthorizationAsync(
            await PrepareAsync(account, cancellationToken).ConfigureAwait(false), transactionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask CancelDeviceSignInAsync(
        ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        await Coordinator().CancelDeviceAuthorizationAsync(
            await PrepareAsync(account, cancellationToken).ConfigureAwait(false), transactionId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ProviderDisconnectResult> SignOutAsync(
        ProviderAccountRequest account, CancellationToken cancellationToken = default)
    {
        var plan = await PrepareAsync(account, cancellationToken).ConfigureAwait(false);
        var coordinator = Coordinator();
        return ListSignInMethods().Any(method => method.SupportsRevocation &&
                StringComparer.Ordinal.Equals(method.ProviderKey, account.ProviderKey) &&
                StringComparer.Ordinal.Equals(method.BackendKey, account.BackendKey))
            ? await coordinator.RevokeAndDisconnectAsync(plan, cancellationToken).ConfigureAwait(false)
            : await coordinator.DisconnectAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The plan an agent whose chat client names this provider, backend and account prepares. The reference names no
    /// store or scopes, so it is the host's own selection and needs no selection authorizer.
    /// </summary>
    private async ValueTask<ProviderCredentialPlan> PrepareAsync(ProviderAccountRequest account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.ProviderKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.BackendKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.AccountId);
        var agent = new AgentConfig
        {
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = account.ProviderKey,
                        Backend = account.BackendKey,
                        Authentication = new OAuthProviderAuthentication { AccountId = account.AccountId }
                    }
                }
            }
        };
        var request = Clients().CreateCredentialRequest<IChatClient>(agent, ProviderClientFamily.Chat);
        return await Coordinator().PrepareAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private ProviderFamilyClientRuntime Clients()
    {
        var runtime = _host.Runtime;
        return new ProviderFamilyClientRuntime(
            runtime.ProviderComposition ?? throw new InvalidOperationException("The runtime has no provider composition."),
            runtime.ProviderRegistry,
            runtime.Services);
    }

    private ProviderAuthenticationCoordinator Coordinator() =>
        _host.Runtime.Services.GetService<IProviderCredentialSource>() as ProviderAuthenticationCoordinator
            ?? throw new InvalidOperationException(
                "Provider sign-in needs the runtime's provider authentication coordinator; the host replaced it.");
}
