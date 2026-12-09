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

    /// <summary>
    /// Builds a chat client exactly as an agent naming this provider, backend and credential would, and asks the
    /// model for a one-word reply. The provider may bill the request. Failures are reported, not thrown.
    /// </summary>
    ValueTask<ProviderConnectionTestResult> TestConnectionAsync(
        ProviderConnectionTestRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This host's provider service does not test connections.");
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

    /// <inheritdoc />
    public async ValueTask<ProviderConnectionTestResult> TestConnectionAsync(
        ProviderConnectionTestRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ModelId);
        var agent = new AgentConfig
        {
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = request.ProviderKey,
                        Backend = request.BackendKey,
                        Authentication = request.Authentication
                    },
                    ModelName = request.ModelId
                }
            }
        };
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var created = await Clients().CreateAsync<IChatClient>(agent, ProviderClientFamily.Chat,
                cancellationToken: timeout.Token).ConfigureAwait(false);
            await using (created.Owner.ConfigureAwait(false))
            {
                var updates = 0;
                await foreach (var _ in created.Client.GetStreamingResponseAsync(
                                   [new ChatMessage(ChatRole.User, "Reply with OK.")],
                                   new ChatOptions { ModelId = request.ModelId, MaxOutputTokens = 16 },
                                   timeout.Token).ConfigureAwait(false))
                    updates++;
                return updates == 0
                    ? new(false, Elapsed(started), "The provider finished without answering.")
                    : new(true, Elapsed(started), null);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(false, Elapsed(started), "The provider didn't answer within 30 seconds.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(false, Elapsed(started), Describe(exception));
        }
    }

    // Provider SDK messages can echo request details, so only HPD's redacted diagnostics and status codes are shown.
    private static string Describe(Exception exception) => exception switch
    {
        IClientSetupFailure failure => failure.Diagnostic.Message,
        System.Net.Http.HttpRequestException { StatusCode: { } status } => Status((int)status),
        _ when exception.GetType().GetProperty("Status")?.GetValue(exception) is int status => Status(status),
        _ => $"The request failed ({exception.GetType().Name}).",
    };

    private static string Status(int status) => status switch
    {
        401 or 403 => "The provider rejected the credential.",
        404 => "The provider doesn't know this model, or this credential can't use it.",
        429 => "The provider is rate limiting this credential, or its quota is used up.",
        >= 500 => $"The provider had an error ({status}). Try again.",
        _ => $"The provider refused the request ({status}).",
    };

    private static TimeSpan Elapsed(long started) => System.Diagnostics.Stopwatch.GetElapsedTime(started);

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
