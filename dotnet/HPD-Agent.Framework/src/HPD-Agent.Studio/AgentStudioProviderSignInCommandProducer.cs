// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Studio;

/// <summary>
/// Signs provider accounts in and out from the Providers page through <see cref="IProviderAccountManagementService"/>.
/// Beginning a sign-in and signing out are reviewed and acknowledged; signing out is destructive and also needs fresh
/// authentication (enforced by the shared Studio command endpoint). Completing, polling and cancelling act only on a sign-in that was begun: the provider's
/// transaction is bound to the account and the runtime's authorization scope, so a guessed or foreign id fails.
/// No token ever appears in a result.
/// </summary>
internal sealed class AgentStudioProviderSignInCommandProducer(IServiceProvider services, string commandId)
    : IStudioCommandProducer
{
    internal const string PageId = "provider.catalog";
    internal const string BeginConfirmationId = "confirm.provider-signin.begin";
    internal const string BeginImpactId = "impact.provider-signin.begin";
    internal const string SignOutConfirmationId = "confirm.provider-signout";
    internal const string SignOutImpactId = "impact.provider-signout";
    private readonly ConcurrentDictionary<string, PreviewEvidence> _previews = new(StringComparer.Ordinal);

    internal static bool Handles(string commandId) => commandId is
        AgentStudioExperimentContracts.BeginSignIn or AgentStudioExperimentContracts.CompleteSignIn or
        AgentStudioExperimentContracts.PollSignIn or AgentStudioExperimentContracts.CancelSignIn or
        AgentStudioExperimentContracts.SignOut;

    private bool Acknowledged => AgentStudioExperimentContracts.Acknowledged(commandId);

    public async ValueTask<StudioCanonicalJson?> PreviewAsync(
        StudioProducerInvocation invocation, CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync(invocation, "base.studio.action.preview", cancellationToken).ConfigureAwait(false) ||
            !TryReadPreview(invocation.Request, out Target? target, out Input? input, out string? responseAuthorityChecksum) ||
            target is null || input is null ||
            !StringComparer.Ordinal.Equals(responseAuthorityChecksum, Hex(invocation.Authority.Checksum)) ||
            !TargetMatches(target, invocation) ||
            services.GetService<IProviderAccountManagementService>() is not { } accounts ||
            !await ValidAsync(accounts, input, cancellationToken).ConfigureAwait(false))
            return null;

        DateTimeOffset now = UtcNow;
        DateTimeOffset expiresAt = now.AddMinutes(5);
        string previewChecksum = Hash(string.Join('\n', commandId, target.AuthorityChecksum,
            Hex(invocation.Authority.Checksum), input.Account.ProviderKey, input.Account.BackendKey, input.Account.AccountId,
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))));
        foreach ((string key, PreviewEvidence stale) in _previews)
            if (stale.ExpiresAtUtc <= now) _previews.TryRemove(key, out _);
        if (_previews.Count >= 1_024 ||
            !_previews.TryAdd(previewChecksum, new PreviewEvidence(
                target, input, Hex(invocation.Authority.Checksum), expiresAt)))
            return null;
        return Result("preview", previewChecksum, expiresAt, null, Outcome.None);
    }

    public async ValueTask<StudioCanonicalJson?> ExecuteAsync(
        StudioProducerInvocation invocation, CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync(invocation, "base.studio.action.execute", cancellationToken).ConfigureAwait(false) ||
            !TryReadExecute(invocation.Request, out Target? target, out string? requestIdentity,
                out string? previewChecksum, out string? responseAuthorityChecksum,
                out Acknowledgement? acknowledgement) ||
            target is null || requestIdentity is null || previewChecksum is null ||
            Acknowledged && (acknowledgement is null || !AcknowledgementMatches(acknowledgement, previewChecksum)) ||
            !_previews.TryRemove(previewChecksum, out PreviewEvidence? preview) ||
            preview.ExpiresAtUtc <= UtcNow ||
            preview.Target != target ||
            !StringComparer.Ordinal.Equals(preview.ResponseAuthorityChecksum, Hex(invocation.Authority.Checksum)) ||
            !StringComparer.Ordinal.Equals(responseAuthorityChecksum, preview.ResponseAuthorityChecksum) ||
            services.GetService<IProviderAccountManagementService>() is not { } accounts)
            throw new StudioCommandFailedBeforeInfluenceException();

        Outcome outcome;
        try
        {
            outcome = await InvokeAsync(accounts, preview.Input, cancellationToken).ConfigureAwait(false);
        }
        catch (StudioCommandFailedBeforeInfluenceException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The result can't say why (the provider may have acted), so the host's log does.
            services.GetService<ILoggerFactory>()?.CreateLogger<AgentStudioProviderSignInCommandProducer>()
                .LogWarning(exception, "Provider sign-in command {CommandId} failed for {ProviderKey}/{BackendKey}.",
                    commandId, preview.Input.Account.ProviderKey, preview.Input.Account.BackendKey);
            throw new StudioCommandIndeterminateException();
        }

        string receipt = Hash(string.Join('\n', commandId, requestIdentity, previewChecksum,
            preview.Input.Account.ProviderKey, preview.Input.Account.BackendKey, preview.Input.Account.AccountId));
        return Result("execute", previewChecksum, null, receipt, outcome);
    }

    private async ValueTask<bool> ValidAsync(
        IProviderAccountManagementService accounts, Input input, CancellationToken cancellationToken)
    {
        if (commandId == AgentStudioExperimentContracts.SignOut)
            return (await accounts.ListAccountsAsync(cancellationToken).ConfigureAwait(false)).Any(account =>
                StringComparer.Ordinal.Equals(account.ProviderKey, input.Account.ProviderKey) &&
                StringComparer.Ordinal.Equals(account.BackendKey, input.Account.BackendKey) &&
                StringComparer.Ordinal.Equals(account.AccountId, input.Account.AccountId));
        ProviderSignInMethodDto? method = accounts.ListSignInMethods().FirstOrDefault(value =>
            StringComparer.Ordinal.Equals(value.ProviderKey, input.Account.ProviderKey) &&
            StringComparer.Ordinal.Equals(value.BackendKey, input.Account.BackendKey));
        return commandId switch
        {
            AgentStudioExperimentContracts.BeginSignIn =>
                method is not null && method.Flows.Contains(input.Flow.ToString(), StringComparer.Ordinal),
            AgentStudioExperimentContracts.CompleteSignIn =>
                method is not null && input.CallbackUri is not null,
            _ => method is not null,
        };
    }

    private async ValueTask<Outcome> InvokeAsync(
        IProviderAccountManagementService accounts, Input input, CancellationToken cancellationToken)
    {
        switch (commandId)
        {
            case AgentStudioExperimentContracts.BeginSignIn:
                ProviderAuthorizationChallenge challenge = await accounts.BeginSignInAsync(
                    input.Account, input.Flow, cancellationToken).ConfigureAwait(false);
                return new Outcome(true, Challenge: challenge);
            case AgentStudioExperimentContracts.CompleteSignIn:
                await accounts.CompleteBrowserSignInAsync(input.Account, new BrowserAuthorizationResponse
                {
                    TransactionId = input.TransactionId!,
                    CallbackUri = input.CallbackUri!
                }, cancellationToken).ConfigureAwait(false);
                return new Outcome(true, Status: nameof(ProviderDeviceAuthorizationStatusKind.Authorized));
            case AgentStudioExperimentContracts.PollSignIn:
                ProviderDeviceAuthorizationStatus status = await accounts.AdvanceDeviceSignInAsync(
                    input.Account, input.TransactionId!, cancellationToken).ConfigureAwait(false);
                return new Outcome(true, Status: status.Status.ToString(), NextPollAt: status.NextPollAt);
            case AgentStudioExperimentContracts.CancelSignIn:
                await accounts.CancelDeviceSignInAsync(input.Account, input.TransactionId!, cancellationToken).ConfigureAwait(false);
                return new Outcome(true, Status: "Cancelled");
            default:
                ProviderDisconnectResult result = await accounts.SignOutAsync(input.Account, cancellationToken).ConfigureAwait(false);
                if (!result.LocalStateDeleted) throw new StudioCommandFailedBeforeInfluenceException();
                // The account is gone; its name and any runtime default naming it go too. Best effort: the sign-out stands.
                if (services.GetService<IProviderConnectionCatalog>() is { } catalog)
                {
                    try
                    {
                        await catalog.ForgetAsync(ProviderConnectionIds.ForAccount(
                            input.Account.ProviderKey, input.Account.BackendKey, input.Account.AccountId), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                    }
                }
                return new Outcome(true, RemoteRevoked: result.RemoteRevocation?.Revoked);
        }
    }

    private async ValueTask<bool> AuthorizedAsync(
        StudioProducerInvocation invocation, string capability, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = services.CreateAsyncScope();
        AuthorizationResult result = await scope.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(invocation.Bootstrap.HttpContext.User, null, capability)
            .ConfigureAwait(false);
        return result.Succeeded;
    }

    private static bool TargetMatches(Target target, StudioProducerInvocation invocation) =>
        StringComparer.Ordinal.Equals(target.ApplicationId, invocation.Bootstrap.ApplicationGraph.ApplicationId) &&
        StringComparer.Ordinal.Equals(target.AuthorityChecksum,
            Hex(new StudioApplicationResource(target.ApplicationId).AuthorityChecksum));

    private DateTimeOffset UtcNow => services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;

    private bool TryReadPreview(StudioCanonicalJson request, out Target? target, out Input? input,
        out string? responseAuthorityChecksum)
    {
        target = null;
        input = null;
        responseAuthorityChecksum = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(request.ToArray());
            JsonElement root = document.RootElement;
            if (!Exact(root, "commandId", "input", "pageId", "responseAuthorityChecksum", "target") ||
                !StringComparer.Ordinal.Equals(root.GetProperty("commandId").GetString(), commandId) ||
                !StringComparer.Ordinal.Equals(root.GetProperty("pageId").GetString(), PageId) ||
                !TryTarget(root.GetProperty("target"), out target) ||
                !TryInput(root.GetProperty("input"), out input))
                return false;
            responseAuthorityChecksum = root.GetProperty("responseAuthorityChecksum").GetString();
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private bool TryInput(JsonElement element, out Input? input)
    {
        input = null;
        string[] names = commandId switch
        {
            AgentStudioExperimentContracts.BeginSignIn => ["accountId", "backendKey", "flow", "providerKey"],
            AgentStudioExperimentContracts.CompleteSignIn =>
                ["accountId", "backendKey", "callbackUrl", "providerKey", "transactionId"],
            AgentStudioExperimentContracts.SignOut => ["accountId", "backendKey", "providerKey"],
            _ => ["accountId", "backendKey", "providerKey", "transactionId"],
        };
        if (!Exact(element, names)) return false;
        string providerKey = element.GetProperty("providerKey").GetString() ?? "";
        string backendKey = element.GetProperty("backendKey").GetString() ?? "";
        string accountId = element.GetProperty("accountId").GetString() ?? "";
        if (providerKey.Length == 0 || backendKey.Length == 0 || !ValidAccountId(accountId)) return false;

        ProviderAuthorizationFlow flow = default;
        if (commandId == AgentStudioExperimentContracts.BeginSignIn)
        {
            switch (element.GetProperty("flow").GetString())
            {
                case "browser": flow = ProviderAuthorizationFlow.AuthorizationCodePkce; break;
                case "device": flow = ProviderAuthorizationFlow.DeviceAuthorization; break;
                default: return false;
            }
        }
        string? transactionId = element.TryGetProperty("transactionId", out JsonElement transaction)
            ? transaction.GetString()
            : null;
        if (names.Contains("transactionId") && string.IsNullOrWhiteSpace(transactionId)) return false;
        Uri? callback = null;
        if (commandId == AgentStudioExperimentContracts.CompleteSignIn &&
            (!Uri.TryCreate(element.GetProperty("callbackUrl").GetString(), UriKind.Absolute, out callback) ||
             callback.Scheme is not ("http" or "https")))
            return false;
        input = new Input(new ProviderAccountRequest(providerKey, backendKey, accountId), flow, transactionId, callback);
        return true;
    }

    /// <summary>An account label an agent definition can name: letters, digits, dot, dash and underscore.</summary>
    private static bool ValidAccountId(string value) =>
        value is { Length: >= 1 and <= 64 } &&
        value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private bool TryReadExecute(StudioCanonicalJson request, out Target? target,
        out string? requestIdentity, out string? previewChecksum, out string? responseAuthorityChecksum,
        out Acknowledgement? acknowledgement)
    {
        target = null;
        requestIdentity = null;
        previewChecksum = null;
        responseAuthorityChecksum = null;
        acknowledgement = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(request.ToArray());
            JsonElement root = document.RootElement;
            if (!Exact(root, "acknowledgements", "commandId", "freshAuthentication", "pageId",
                    "preview", "requestIdentity", "responseAuthorityChecksum", "target") ||
                !StringComparer.Ordinal.Equals(root.GetProperty("commandId").GetString(), commandId) ||
                !StringComparer.Ordinal.Equals(root.GetProperty("pageId").GetString(), PageId) ||
                !TryTarget(root.GetProperty("target"), out target))
                return false;
            JsonElement preview = root.GetProperty("preview");
            JsonElement acknowledgements = root.GetProperty("acknowledgements");
            if (Acknowledged)
            {
                bool destructive = commandId == AgentStudioExperimentContracts.SignOut;
                if (!(destructive
                        ? ValidFreshAuthentication(root.GetProperty("freshAuthentication"))
                        : root.GetProperty("freshAuthentication").ValueKind == JsonValueKind.Null) ||
                    acknowledgements.GetArrayLength() != 1 ||
                    !Exact(acknowledgements[0], "impactId", "previewChecksum", "purposeId"))
                    return false;
                JsonElement evidence = acknowledgements[0];
                acknowledgement = new Acknowledgement(
                    evidence.GetProperty("purposeId").GetString() ?? "",
                    evidence.GetProperty("impactId").GetString() ?? "",
                    evidence.GetProperty("previewChecksum").GetString() ?? "");
            }
            else if (acknowledgements.GetArrayLength() != 0 ||
                     root.GetProperty("freshAuthentication").ValueKind != JsonValueKind.Null)
                return false;
            if (!StringComparer.Ordinal.Equals(preview.GetProperty("mode").GetString(), "preview") ||
                preview.GetProperty("receiptChecksum").ValueKind != JsonValueKind.Null ||
                !TryCanonicalTime(preview.GetProperty("expiresAtUtc")))
                return false;
            requestIdentity = root.GetProperty("requestIdentity").GetString();
            previewChecksum = preview.GetProperty("previewChecksum").GetString();
            responseAuthorityChecksum = root.GetProperty("responseAuthorityChecksum").GetString();
            return requestIdentity is { Length: >= 1 and <= 128 } &&
                requestIdentity.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-') &&
                ValidSha256(previewChecksum) &&
                ValidSha256(responseAuthorityChecksum);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return false;
        }
    }

    private static bool TryTarget(JsonElement element, out Target? target)
    {
        target = null;
        if (!Exact(element, "applicationId", "authorityChecksum", "kind") ||
            !StringComparer.Ordinal.Equals(element.GetProperty("kind").GetString(), "application"))
            return false;
        target = new Target(
            element.GetProperty("applicationId").GetString() ?? "",
            element.GetProperty("authorityChecksum").GetString() ?? "");
        return target.ApplicationId.Length > 0 && ValidSha256(target.AuthorityChecksum);
    }

    private (string Purpose, string Impact) AcknowledgementIds =>
        commandId == AgentStudioExperimentContracts.BeginSignIn
            ? (BeginConfirmationId, BeginImpactId)
            : (SignOutConfirmationId, SignOutImpactId);

    private bool AcknowledgementMatches(Acknowledgement value, string previewChecksum) =>
        StringComparer.Ordinal.Equals(value.PurposeId, AcknowledgementIds.Purpose) &&
        StringComparer.Ordinal.Equals(value.ImpactId, AcknowledgementIds.Impact) &&
        StringComparer.Ordinal.Equals(value.PreviewChecksum, previewChecksum);

    private StudioCanonicalJson Result(string mode, string previewChecksum, DateTimeOffset? expiresAt,
        string? receiptChecksum, Outcome outcome)
    {
        var fields = new SortedDictionary<string, Action<Utf8JsonWriter>>(StringComparer.Ordinal)
        {
            ["acknowledgements"] = writer =>
            {
                writer.WriteStartArray("acknowledgements");
                if (Acknowledged)
                {
                    writer.WriteStartObject();
                    writer.WriteString("impactId", AcknowledgementIds.Impact);
                    writer.WriteString("purposeId", AcknowledgementIds.Purpose);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            },
            ["expiresAtUtc"] = writer => WriteNullable(writer, "expiresAtUtc", expiresAt is { } expiry ? Time(expiry) : null),
            ["mode"] = writer => writer.WriteString("mode", mode),
            ["previewChecksum"] = writer => writer.WriteString("previewChecksum", previewChecksum),
            ["receiptChecksum"] = writer => WriteNullable(writer, "receiptChecksum", receiptChecksum),
        };
        if (Acknowledged)
        {
            BrowserAuthorizationChallenge? browser = outcome.Challenge as BrowserAuthorizationChallenge;
            DeviceAuthorizationChallenge? device = outcome.Challenge as DeviceAuthorizationChallenge;
            fields["applied"] = writer => writer.WriteBoolean("applied", outcome.Applied);
            fields["authorizationUri"] = writer =>
                WriteNullable(writer, "authorizationUri", browser?.AuthorizationUri.AbsoluteUri);
            fields["challengeExpiresAtUtc"] = writer => WriteNullable(writer, "challengeExpiresAtUtc",
                outcome.Challenge?.ExpiresAt is { } challengeExpiry ? Time(challengeExpiry) : null);
            fields["remoteRevoked"] = writer =>
            {
                if (outcome.RemoteRevoked is { } revoked) writer.WriteBoolean("remoteRevoked", revoked);
                else writer.WriteNull("remoteRevoked");
            };
            fields["transactionId"] = writer => WriteNullable(writer, "transactionId", outcome.Challenge?.TransactionId);
            fields["userCode"] = writer => WriteNullable(writer, "userCode", device?.UserCode);
            fields["verificationUri"] = writer => WriteNullable(writer, "verificationUri",
                (device?.VerificationUriComplete ?? device?.VerificationUri)?.AbsoluteUri);
        }
        else
        {
            fields["nextPollAtUtc"] = writer => WriteNullable(writer, "nextPollAtUtc",
                outcome.NextPollAt is { } next ? Time(next) : null);
            fields["status"] = writer => WriteNullable(writer, "status", outcome.Status);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (Action<Utf8JsonWriter> write in fields.Values) write(writer);
            writer.WriteEndObject();
        }
        return StudioCanonicalJson.Create(buffer.WrittenSpan, 1_048_576);
    }

    private static bool Exact(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(static item => item.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static bool ValidFreshAuthentication(JsonElement value) =>
        value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: >= 32 and <= 4096 } protectedValue &&
        protectedValue.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool ValidSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool TryCanonicalTime(JsonElement value) =>
        DateTimeOffset.TryParseExact(value.GetString(), "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _);

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name);
        else writer.WriteString(name, value);
    }

    private static string Time(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static string Hex(StudioSha256 value) => Convert.ToHexString(value.ToArray()).ToLowerInvariant();

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Target(string ApplicationId, string AuthorityChecksum);

    private sealed record Acknowledgement(string PurposeId, string ImpactId, string PreviewChecksum);

    private sealed record Input(
        ProviderAccountRequest Account, ProviderAuthorizationFlow Flow, string? TransactionId, Uri? CallbackUri);

    private sealed record PreviewEvidence(
        Target Target, Input Input, string ResponseAuthorityChecksum, DateTimeOffset ExpiresAtUtc);

    private sealed record Outcome(
        bool Applied,
        ProviderAuthorizationChallenge? Challenge = null,
        string? Status = null,
        DateTimeOffset? NextPollAt = null,
        bool? RemoteRevoked = null)
    {
        public static Outcome None { get; } = new(false);
    }
}
