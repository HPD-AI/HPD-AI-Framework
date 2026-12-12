using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Provider account endpoints: each route is the <see cref="IProviderAccountManagementService"/> operation of the same
/// name. They sign accounts in and out and test connections, so they belong to the administration module. Responses
/// never carry tokens or decrypted sessions. Relative to the route group prefix set by
/// <see cref="HPDAgentHostEndpointRouteBuilderExtensions"/>.
/// </summary>
/// <remarks>
/// A request the runtime cannot act on (a blank key, an unknown provider or flow) is <c>400</c> with the code
/// <c>provider_account_invalid</c>. A provider that refuses or needs interaction is <c>409</c> with the code
/// <c>provider_authentication_failed</c> and the failure kind as the error key.
/// </remarks>
internal static class ProviderAccountEndpoints
{
    private const string InvalidCode = "provider_account_invalid";
    private const string FailedCode = "provider_authentication_failed";

    private const string AccountRoute =
        "/composition/providers/{providerKey}/backends/{backendKey}/accounts/{accountId}";

    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IProviderAccountManagementService accounts,
        string endpointName)
    {
        endpoints.MapGet("/composition/provider-sign-in-methods", () => ListSignInMethods(accounts))
            .WithHostName(endpointName, "ListProviderSignInMethods")
            .WithSummary("List the OAuth sign-in methods of the composed providers");

        endpoints.MapGet("/composition/provider-accounts", (CancellationToken ct) => ListAccounts(accounts, ct))
            .WithHostName(endpointName, "ListProviderAccounts")
            .WithSummary("List the signed-in provider accounts with their status, never their tokens");

        endpoints.MapPost($"{AccountRoute}/sign-in", (
                string providerKey, string backendKey, string accountId,
                BeginProviderSignInRequest request, CancellationToken ct) =>
                BeginSignIn(Account(providerKey, backendKey, accountId), request, accounts, ct))
            .WithHostName(endpointName, "BeginProviderSignIn")
            .WithSummary("Start signing a provider account in and return the browser or device challenge to show the user")
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapPost($"{AccountRoute}/sign-in/browser/complete", (
                string providerKey, string backendKey, string accountId,
                CompleteProviderBrowserSignInRequest request, CancellationToken ct) =>
                CompleteBrowserSignIn(Account(providerKey, backendKey, accountId), request, accounts, ct))
            .WithHostName(endpointName, "CompleteProviderBrowserSignIn")
            .WithSummary("Finish a browser sign-in with the URL the provider redirected the browser to")
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapPost($"{AccountRoute}/sign-in/device/{{transactionId}}/advance", (
                string providerKey, string backendKey, string accountId, string transactionId, CancellationToken ct) =>
                AdvanceDeviceSignIn(Account(providerKey, backendKey, accountId), RouteValue.Decode(transactionId), accounts, ct))
            .WithHostName(endpointName, "AdvanceProviderDeviceSignIn")
            .WithSummary("Advance a device sign-in by at most one provider step")
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapDelete($"{AccountRoute}/sign-in/device/{{transactionId}}", (
                string providerKey, string backendKey, string accountId, string transactionId, CancellationToken ct) =>
                CancelDeviceSignIn(Account(providerKey, backendKey, accountId), RouteValue.Decode(transactionId), accounts, ct))
            .WithHostName(endpointName, "CancelProviderDeviceSignIn")
            .WithSummary("Cancel a device sign-in without changing an existing session")
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapDelete(AccountRoute, (
                string providerKey, string backendKey, string accountId, CancellationToken ct) =>
                SignOut(Account(providerKey, backendKey, accountId), accounts, ct))
            .WithHostName(endpointName, "SignOutProviderAccount")
            .WithSummary("Sign a provider account out: revoke its grant where the provider supports it, then delete the local session")
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapPost("/composition/providers/{providerKey}/backends/{backendKey}/test-connection", (
                string providerKey, string backendKey, TestProviderConnectionRequest request, CancellationToken ct) =>
                TestConnection(RouteValue.Decode(providerKey), RouteValue.Decode(backendKey), request, accounts, ct))
            .WithHostName(endpointName, "TestProviderConnection")
            .WithSummary("Ask the model for a one-word reply with exactly one credential; the provider may bill the request")
            .ProducesProblem(StatusCodes.Status501NotImplemented);
    }

    private static ProviderAccountRequest Account(string providerKey, string backendKey, string accountId) =>
        new(RouteValue.Decode(providerKey), RouteValue.Decode(backendKey), RouteValue.Decode(accountId));

    private static Ok<List<ProviderSignInMethodDto>> ListSignInMethods(IProviderAccountManagementService accounts) =>
        TypedResults.Ok(accounts.ListSignInMethods().ToList());

    private static async Task<Results<Ok<List<ProviderAccountDto>>, ProblemHttpResult, ValidationProblem>> ListAccounts(
        IProviderAccountManagementService accounts, CancellationToken ct) =>
        await Run(async () => TypedResults.Ok((await accounts.ListAccountsAsync(ct)).ToList()));

    private static async Task<Results<Ok<ProviderAuthorizationChallenge>, ProblemHttpResult, ValidationProblem>> BeginSignIn(
        ProviderAccountRequest account,
        BeginProviderSignInRequest request,
        IProviderAccountManagementService accounts,
        CancellationToken ct)
    {
        if (request is null ||
            !Enum.TryParse<ProviderAuthorizationFlow>(request.Flow, ignoreCase: true, out var flow) ||
            !Enum.IsDefined(flow))
            return ServiceProblems.Validation(InvalidCode, "The sign-in flow must be AuthorizationCodePkce or DeviceAuthorization.");
        return await Run(async () => TypedResults.Ok(await accounts.BeginSignInAsync(account, flow, ct)));
    }

    private static async Task<Results<NoContent, ProblemHttpResult, ValidationProblem>> CompleteBrowserSignIn(
        ProviderAccountRequest account,
        CompleteProviderBrowserSignInRequest request,
        IProviderAccountManagementService accounts,
        CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.TransactionId) || request.CallbackUri is null)
            return ServiceProblems.Validation(InvalidCode, "A browser sign-in needs the transaction id and the callback URL.");
        return await Run(async () =>
        {
            await accounts.CompleteBrowserSignInAsync(
                account,
                new BrowserAuthorizationResponse { TransactionId = request.TransactionId, CallbackUri = request.CallbackUri },
                ct);
            return TypedResults.NoContent();
        });
    }

    private static async Task<Results<Ok<ProviderDeviceAuthorizationStatus>, ProblemHttpResult, ValidationProblem>> AdvanceDeviceSignIn(
        ProviderAccountRequest account, string transactionId, IProviderAccountManagementService accounts, CancellationToken ct) =>
        await Run(async () => TypedResults.Ok(await accounts.AdvanceDeviceSignInAsync(account, transactionId, ct)));

    private static async Task<Results<NoContent, ProblemHttpResult, ValidationProblem>> CancelDeviceSignIn(
        ProviderAccountRequest account, string transactionId, IProviderAccountManagementService accounts, CancellationToken ct) =>
        await Run(async () =>
        {
            await accounts.CancelDeviceSignInAsync(account, transactionId, ct);
            return TypedResults.NoContent();
        });

    private static async Task<Results<Ok<ProviderDisconnectResult>, ProblemHttpResult, ValidationProblem>> SignOut(
        ProviderAccountRequest account, IProviderAccountManagementService accounts, CancellationToken ct) =>
        await Run(async () => TypedResults.Ok(await accounts.SignOutAsync(account, ct)));

    private static async Task<Results<Ok<ProviderConnectionTestResult>, ProblemHttpResult, ValidationProblem>> TestConnection(
        string providerKey,
        string backendKey,
        TestProviderConnectionRequest request,
        IProviderAccountManagementService accounts,
        CancellationToken ct)
    {
        if (request?.Authentication is null || string.IsNullOrWhiteSpace(request.ModelId))
            return ServiceProblems.Validation(InvalidCode, "A connection test needs the authentication to use and a model id.");
        try
        {
            return await Run(async () => TypedResults.Ok(await accounts.TestConnectionAsync(
                new ProviderConnectionTestRequest(providerKey, backendKey, request.Authentication, request.ModelId), ct)));
        }
        catch (NotSupportedException ex)
        {
            return TypedResults.Problem(
                title: "Not implemented",
                detail: ex.Message,
                statusCode: StatusCodes.Status501NotImplemented,
                extensions: new Dictionary<string, object?> { ["code"] = "provider_connection_test_unsupported" });
        }
    }

    /// <summary>Runs one service call, mapping a refused request to <c>400</c> and a provider refusal to <c>409</c>.</summary>
    private static async Task<Results<TOk, ProblemHttpResult, ValidationProblem>> Run<TOk>(Func<Task<TOk>> call)
        where TOk : IResult
    {
        try
        {
            return await call();
        }
        catch (ArgumentException ex)
        {
            return ServiceProblems.Validation(InvalidCode, ex.Message);
        }
        catch (ProviderAuthenticationException ex)
        {
            return ServiceProblems.Conflict(
                AgentServiceStatus.Conflict, FailedCode, ex.Message, null,
                new Dictionary<string, string[]> { [ex.FailureKind.ToString()] = [ex.Message] },
                FailedCode, ex.Message);
        }
        catch (AgentRunConfigurationException ex)
        {
            return ServiceProblems.Validation(InvalidCode, ex.Message);
        }
    }
}
