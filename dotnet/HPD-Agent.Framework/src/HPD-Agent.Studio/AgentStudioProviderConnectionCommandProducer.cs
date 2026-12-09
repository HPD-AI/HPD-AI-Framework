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
using HPD.Agent.Secrets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Studio;

/// <summary>
/// Renames a provider connection, makes it the runtime default for its provider backend, or tests it with one small
/// real request. Each is reviewed, then executed without an acknowledgement: renaming and testing change nothing an
/// agent uses, and a default can be changed back. The default lives in the host's
/// <see cref="IProviderConnectionCatalog"/>, which every hosted runtime consults when an agent names a provider
/// without naming a key or account. Results never contain a key, token or provider response text.
/// </summary>
internal sealed class AgentStudioProviderConnectionCommandProducer(IServiceProvider services, string commandId)
    : IStudioCommandProducer
{
    internal const string PageId = "provider.catalog";
    private const int MaximumDisplayNameLength = 80;
    private readonly ConcurrentDictionary<string, PreviewEvidence> _previews = new(StringComparer.Ordinal);

    internal static bool Handles(string commandId) => commandId is
        AgentStudioExperimentContracts.RenameConnection or AgentStudioExperimentContracts.MakeDefaultConnection or
        AgentStudioExperimentContracts.TestConnection;

    public async ValueTask<StudioCanonicalJson?> PreviewAsync(
        StudioProducerInvocation invocation, CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync(invocation, "base.studio.action.preview", cancellationToken).ConfigureAwait(false) ||
            !TryReadPreview(invocation.Request, out Target? target, out Input? input, out string? responseAuthorityChecksum) ||
            target is null || input is null ||
            !StringComparer.Ordinal.Equals(responseAuthorityChecksum, Hex(invocation.Authority.Checksum)) ||
            !TargetMatches(target, invocation) ||
            !await ValidAsync(input, cancellationToken).ConfigureAwait(false))
            return null;

        DateTimeOffset now = UtcNow;
        DateTimeOffset expiresAt = now.AddMinutes(5);
        string previewChecksum = Hash(string.Join('\n', commandId, target.AuthorityChecksum,
            Hex(invocation.Authority.Checksum), AgentStudioProviderConnections.Id(input.Connection),
            input.ProviderKey, input.BackendKey, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))));
        foreach ((string key, PreviewEvidence stale) in _previews)
            if (stale.ExpiresAtUtc <= now) _previews.TryRemove(key, out _);
        if (_previews.Count >= 1_024 ||
            !_previews.TryAdd(previewChecksum, new PreviewEvidence(target, input, Hex(invocation.Authority.Checksum), expiresAt)))
            return null;
        return Result("preview", previewChecksum, expiresAt, null, Outcome.None);
    }

    public async ValueTask<StudioCanonicalJson?> ExecuteAsync(
        StudioProducerInvocation invocation, CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync(invocation, "base.studio.action.execute", cancellationToken).ConfigureAwait(false) ||
            !TryReadExecute(invocation.Request, out Target? target, out string? requestIdentity,
                out string? previewChecksum, out string? responseAuthorityChecksum) ||
            target is null || requestIdentity is null || previewChecksum is null ||
            !_previews.TryRemove(previewChecksum, out PreviewEvidence? preview) ||
            preview.ExpiresAtUtc <= UtcNow ||
            preview.Target != target ||
            !StringComparer.Ordinal.Equals(preview.ResponseAuthorityChecksum, Hex(invocation.Authority.Checksum)) ||
            !StringComparer.Ordinal.Equals(responseAuthorityChecksum, preview.ResponseAuthorityChecksum))
            throw new StudioCommandFailedBeforeInfluenceException();

        Outcome outcome;
        try
        {
            outcome = await InvokeAsync(preview.Input, cancellationToken).ConfigureAwait(false);
        }
        catch (StudioCommandFailedBeforeInfluenceException)
        {
            throw;
        }
        catch
        {
            throw new StudioCommandIndeterminateException();
        }

        string receipt = Hash(string.Join('\n', commandId, requestIdentity, previewChecksum,
            AgentStudioProviderConnections.Id(preview.Input.Connection), preview.Input.ProviderKey, preview.Input.BackendKey));
        return Result("execute", previewChecksum, null, receipt, outcome);
    }

    private async ValueTask<bool> ValidAsync(Input input, CancellationToken cancellationToken)
    {
        if (services.GetService<HPDAgentHost>() is not { IsStarted: true } host) return false;
        IReadOnlyList<ProviderDescriptor> providers = host.Runtime.Composition.Providers;
        if (!await ExistsAsync(providers, input.Connection, cancellationToken).ConfigureAwait(false)) return false;
        return commandId switch
        {
            AgentStudioExperimentContracts.RenameConnection =>
                services.GetService<IProviderConnectionCatalog>() is not null,
            AgentStudioExperimentContracts.MakeDefaultConnection =>
                services.GetService<IProviderConnectionCatalog>() is not null &&
                AgentStudioProviderConnections.Fits(providers, input.ProviderKey, input.BackendKey, input.Connection),
            _ => services.GetService<IProviderAccountManagementService>() is not null &&
                AgentStudioProviderConnections.Fits(providers, input.ProviderKey, input.BackendKey, input.Connection),
        };
    }

    /// <summary>Whether the credential is there: a key some source supplies, or a signed-in account.</summary>
    private async ValueTask<bool> ExistsAsync(
        IReadOnlyList<ProviderDescriptor> providers, AgentStudioProviderConnections.Connection connection,
        CancellationToken cancellationToken)
    {
        switch (connection)
        {
            case AgentStudioProviderConnections.KeyConnection key:
                return services.GetService<IAgentCompositionService>() is { } composition &&
                    AgentStudioProviderConnections.KeyOwner(
                        composition.ListProviders().Select(static value => (value.Key, value.SecretNames)), key.SecretName) is not null &&
                    await composition.GetSecretSourceAsync(key.SecretName, cancellationToken).ConfigureAwait(false) is not null;
            case AgentStudioProviderConnections.AccountConnection account:
                return services.GetService<IProviderAccountManagementService>() is { } accounts &&
                    (await accounts.ListAccountsAsync(cancellationToken).ConfigureAwait(false)).Any(value =>
                        StringComparer.Ordinal.Equals(value.ProviderKey, account.ProviderKey) &&
                        StringComparer.Ordinal.Equals(value.BackendKey, account.BackendKey) &&
                        StringComparer.Ordinal.Equals(value.AccountId, account.AccountId));
            default:
                return false;
        }
    }

    private async ValueTask<Outcome> InvokeAsync(Input input, CancellationToken cancellationToken)
    {
        switch (commandId)
        {
            case AgentStudioExperimentContracts.RenameConnection:
                await Catalog().SetDisplayNameAsync(AgentStudioProviderConnections.Id(input.Connection),
                    input.DisplayName, cancellationToken).ConfigureAwait(false);
                return new Outcome("renamed");
            case AgentStudioExperimentContracts.MakeDefaultConnection:
                await Catalog().SetDefaultAsync(input.ProviderKey, input.BackendKey,
                    AgentStudioProviderConnections.Authentication(input.Connection), cancellationToken).ConfigureAwait(false);
                return new Outcome("default");
            default:
                IProviderAccountManagementService accounts = services.GetService<IProviderAccountManagementService>()
                    ?? throw new StudioCommandFailedBeforeInfluenceException();
                ProviderConnectionTestResult result = await accounts.TestConnectionAsync(new ProviderConnectionTestRequest(
                    input.ProviderKey, input.BackendKey,
                    AgentStudioProviderConnections.Authentication(input.Connection), input.ModelId!),
                    cancellationToken).ConfigureAwait(false);
                return new Outcome(result.Succeeded ? "succeeded" : "failed",
                    ((long)result.Elapsed.TotalMilliseconds).ToString(CultureInfo.InvariantCulture), result.Failure);
        }
    }

    private IProviderConnectionCatalog Catalog() =>
        services.GetService<IProviderConnectionCatalog>() ?? throw new StudioCommandFailedBeforeInfluenceException();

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
            AgentStudioExperimentContracts.RenameConnection => ["connectionId", "displayName"],
            AgentStudioExperimentContracts.MakeDefaultConnection => ["backendKey", "connectionId", "providerKey"],
            _ => ["backendKey", "connectionId", "modelId", "providerKey"],
        };
        if (!Exact(element, names)) return false;
        if (AgentStudioProviderConnections.Parse(element.GetProperty("connectionId").GetString()) is not { } connection)
            return false;
        string providerKey = names.Contains("providerKey") ? element.GetProperty("providerKey").GetString() ?? "" : "";
        string backendKey = names.Contains("backendKey") ? element.GetProperty("backendKey").GetString() ?? "" : "";
        if (names.Contains("providerKey") && (providerKey.Length is 0 or > 100 || backendKey.Length is 0 or > 100))
            return false;
        string? displayName = null;
        if (names.Contains("displayName"))
        {
            JsonElement name = element.GetProperty("displayName");
            if (name.ValueKind == JsonValueKind.String) displayName = name.GetString()!.Trim();
            else if (name.ValueKind != JsonValueKind.Null) return false;
            if (displayName is { Length: > MaximumDisplayNameLength } || displayName?.Any(char.IsControl) == true) return false;
            if (displayName is { Length: 0 }) displayName = null;
        }
        string? modelId = names.Contains("modelId") ? element.GetProperty("modelId").GetString()?.Trim() : null;
        if (names.Contains("modelId") && modelId is null or { Length: 0 or > 200 }) return false;
        input = new Input(connection, providerKey, backendKey, displayName, modelId);
        return true;
    }

    private bool TryReadExecute(StudioCanonicalJson request, out Target? target,
        out string? requestIdentity, out string? previewChecksum, out string? responseAuthorityChecksum)
    {
        target = null;
        requestIdentity = null;
        previewChecksum = null;
        responseAuthorityChecksum = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(request.ToArray());
            JsonElement root = document.RootElement;
            if (!Exact(root, "acknowledgements", "commandId", "freshAuthentication", "pageId",
                    "preview", "requestIdentity", "responseAuthorityChecksum", "target") ||
                !StringComparer.Ordinal.Equals(root.GetProperty("commandId").GetString(), commandId) ||
                !StringComparer.Ordinal.Equals(root.GetProperty("pageId").GetString(), PageId) ||
                root.GetProperty("acknowledgements").GetArrayLength() != 0 ||
                root.GetProperty("freshAuthentication").ValueKind != JsonValueKind.Null ||
                !TryTarget(root.GetProperty("target"), out target))
                return false;
            JsonElement preview = root.GetProperty("preview");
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

    private static StudioCanonicalJson Result(string mode, string previewChecksum, DateTimeOffset? expiresAt,
        string? receiptChecksum, Outcome outcome)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("acknowledgements");
            writer.WriteEndArray();
            WriteNullable(writer, "elapsedMilliseconds", outcome.ElapsedMilliseconds);
            WriteNullable(writer, "expiresAtUtc", expiresAt is { } expiry ? Time(expiry) : null);
            WriteNullable(writer, "failure", outcome.Failure);
            writer.WriteString("mode", mode);
            writer.WriteString("previewChecksum", previewChecksum);
            WriteNullable(writer, "receiptChecksum", receiptChecksum);
            WriteNullable(writer, "status", outcome.Status);
            writer.WriteEndObject();
        }
        return StudioCanonicalJson.Create(buffer.WrittenSpan, 1_048_576);
    }

    private static bool Exact(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(static item => item.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal);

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

    private sealed record Input(
        AgentStudioProviderConnections.Connection Connection,
        string ProviderKey,
        string BackendKey,
        string? DisplayName,
        string? ModelId);

    private sealed record PreviewEvidence(
        Target Target, Input Input, string ResponseAuthorityChecksum, DateTimeOffset ExpiresAtUtc);

    private sealed record Outcome(string? Status, string? ElapsedMilliseconds = null, string? Failure = null)
    {
        public static Outcome None { get; } = new((string?)null);
    }
}
