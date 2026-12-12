using System.Net;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;

namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// Provider account sign-in over <c>/composition/providers/{providerKey}/backends/{backendKey}/accounts/{accountId}</c>.
/// The in-process service signals failure with exceptions, so this one does too: a request the server refuses
/// (<c>400 provider_account_invalid</c>) throws <see cref="ArgumentException"/>, a provider that refuses or needs
/// interaction (<c>409 provider_authentication_failed</c>) throws <see cref="ProviderAuthenticationException"/> with the
/// failure kind the server named, and a host that cannot test connections (<c>501</c>) throws
/// <see cref="NotSupportedException"/>. Responses never carry tokens.
/// </summary>
internal sealed class RemoteProviderAccountManagementService(RemoteContext context) : IProviderAccountManagementService
{
    private const string FailedCode = "provider_authentication_failed";

    public IReadOnlyList<ProviderSignInMethodDto> ListSignInMethods() => context.Composition.SignInMethods;

    public async ValueTask<IReadOnlyList<ProviderAccountDto>> ListAccountsAsync(CancellationToken cancellationToken = default) =>
        await Send(
                account: null,
                () => context.Transport.SendJsonAsync(
                    HttpMethod.Get, "/composition/provider-accounts", query: null, body: null, replaySafe: false,
                    context.Info<List<ProviderAccountDto>>(), cancellationToken))
            .ConfigureAwait(false);

    public async ValueTask<ProviderAuthorizationChallenge> BeginSignInAsync(
        ProviderAccountRequest account, ProviderAuthorizationFlow flow, CancellationToken cancellationToken = default)
    {
        ValidateAccount(account);
        return await Send(
                account,
                () => context.Transport.SendJsonAsync(
                    HttpMethod.Post,
                    AccountPath(account) + "/sign-in",
                    query: null,
                    context.Body(new BeginProviderSignInRequest(flow.ToString())),
                    replaySafe: false,
                    context.Info<ProviderAuthorizationChallenge>(),
                    cancellationToken))
            .ConfigureAwait(false);
    }

    public async ValueTask CompleteBrowserSignInAsync(
        ProviderAccountRequest account, BrowserAuthorizationResponse response, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ValidateAccount(account);
        await Send(
                account,
                async () =>
                {
                    await context.Transport.SendAsync(
                            HttpMethod.Post,
                            AccountPath(account) + "/sign-in/browser/complete",
                            query: null,
                            context.Body(new CompleteProviderBrowserSignInRequest(response.TransactionId, response.CallbackUri)),
                            replaySafe: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                })
            .ConfigureAwait(false);
    }

    public async ValueTask<ProviderDeviceAuthorizationStatus> AdvanceDeviceSignInAsync(
        ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        ValidateAccount(account);
        return await Send(
                account,
                () => context.Transport.SendJsonAsync(
                    HttpMethod.Post,
                    $"{AccountPath(account)}/sign-in/device/{RemoteContext.Segment(transactionId)}/advance",
                    query: null,
                    body: null,
                    replaySafe: false,
                    context.Info<ProviderDeviceAuthorizationStatus>(),
                    cancellationToken))
            .ConfigureAwait(false);
    }

    public async ValueTask CancelDeviceSignInAsync(
        ProviderAccountRequest account, string transactionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        ValidateAccount(account);
        await Send(
                account,
                async () =>
                {
                    await context.Transport.SendAsync(
                            HttpMethod.Delete,
                            $"{AccountPath(account)}/sign-in/device/{RemoteContext.Segment(transactionId)}",
                            query: null,
                            body: null,
                            replaySafe: false,
                            cancellationToken)
                        .ConfigureAwait(false);
                    return true;
                })
            .ConfigureAwait(false);
    }

    public async ValueTask<ProviderDisconnectResult> SignOutAsync(
        ProviderAccountRequest account, CancellationToken cancellationToken = default)
    {
        ValidateAccount(account);
        return await Send(
                account,
                () => context.Transport.SendJsonAsync(
                    HttpMethod.Delete,
                    AccountPath(account),
                    query: null,
                    body: null,
                    replaySafe: false,
                    context.Info<ProviderDisconnectResult>(),
                    cancellationToken))
            .ConfigureAwait(false);
    }

    public async ValueTask<ProviderConnectionTestResult> TestConnectionAsync(
        ProviderConnectionTestRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ModelId);
        return await Send(
                account: null,
                () => context.Transport.SendJsonAsync(
                    HttpMethod.Post,
                    $"/composition/providers/{RemoteContext.Segment(request.ProviderKey)}/backends/{RemoteContext.Segment(request.BackendKey)}/test-connection",
                    query: null,
                    context.Body(new TestProviderConnectionRequest(request.Authentication, request.ModelId)),
                    replaySafe: false,
                    context.Info<ProviderConnectionTestResult>(),
                    cancellationToken),
                request.ProviderKey,
                request.BackendKey)
            .ConfigureAwait(false);
    }

    private static void ValidateAccount(ProviderAccountRequest account)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.ProviderKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.BackendKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.AccountId);
    }

    private static string AccountPath(ProviderAccountRequest account) =>
        $"/composition/providers/{RemoteContext.Segment(account.ProviderKey)}/backends/{RemoteContext.Segment(account.BackendKey)}" +
        $"/accounts/{RemoteContext.Segment(account.AccountId)}";

    // A refusal's message is in its errors map; the problem's own title is generic.
    private static string Describe(HpdAgentApiException exception) =>
        exception.Errors is { Count: > 0 } errors
            ? string.Join(" ", errors.Values.SelectMany(static messages => messages))
            : exception.ProblemMessage ?? exception.Message;

    /// <summary>Sends one call and throws what the in-process service throws for each failure the server encodes.</summary>
    private static async ValueTask<T> Send<T>(
        ProviderAccountRequest? account,
        Func<Task<T>> call,
        string? providerKey = null,
        string? backendKey = null)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (HpdAgentApiException exception) when (exception.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new ArgumentException(Describe(exception), exception);
        }
        catch (HpdAgentApiException exception) when (
            exception.StatusCode == HttpStatusCode.Conflict && exception.Code == FailedCode)
        {
            var kind = exception.Errors?.Keys
                .Select(static key => Enum.TryParse<ProviderAuthenticationFailureKind>(key, out var parsed) ? (ProviderAuthenticationFailureKind?)parsed : null)
                .FirstOrDefault(static parsed => parsed is not null)
                ?? ProviderAuthenticationFailureKind.ConfigurationError;
            throw new ProviderAuthenticationException(
                kind,
                account?.ProviderKey ?? providerKey ?? string.Empty,
                account?.BackendKey ?? backendKey ?? string.Empty,
                ProviderClientFamily.Chat,
                account?.AccountId ?? string.Empty,
                Describe(exception));
        }
        catch (HpdAgentApiException exception) when (exception.StatusCode == HttpStatusCode.NotImplemented)
        {
            throw new NotSupportedException(exception.ProblemMessage ?? exception.Message, exception);
        }
    }
}
