// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Secrets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Studio;

/// <summary>
/// Saves or deletes a provider API key in the host's <see cref="ISecretStore"/>. Saving accepts a secret name some
/// composed provider reads, or a further key of that name (<c>openai:ApiKey_team_billing</c>), with an optional display
/// name kept in the host's <see cref="IProviderConnectionCatalog"/>; deleting accepts only a name the store holds and
/// also forgets the key's name and any runtime default that named it. The key is held in memory between review and
/// execution and never appears in a checksum, receipt or result. Both are acknowledged; deleting is destructive and
/// also needs fresh authentication, enforced by the shared Studio command endpoint before this producer executes.
/// </summary>
internal sealed class AgentStudioProviderKeyCommandProducer(IServiceProvider services, string commandId)
    : IStudioCommandProducer
{
    internal const string PageId = "provider.catalog";
    internal const string SaveConfirmationId = "confirm.provider-key.save";
    internal const string SaveImpactId = "impact.provider-key.save";
    internal const string DeleteConfirmationId = "confirm.provider-key.delete";
    internal const string DeleteImpactId = "impact.provider-key.delete";
    private readonly ConcurrentDictionary<string, PreviewEvidence> _previews = new(StringComparer.Ordinal);

    private bool Saving => commandId == AgentStudioExperimentContracts.SaveProviderKey;

    public async ValueTask<StudioCanonicalJson?> PreviewAsync(
        StudioProducerInvocation invocation, CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync(invocation, "base.studio.action.preview", cancellationToken).ConfigureAwait(false) ||
            !TryReadPreview(invocation.Request, out Target? target, out string? secretName, out string? value,
                out string? displayName, out string? responseAuthorityChecksum) ||
            target is null || secretName is null ||
            !StringComparer.Ordinal.Equals(responseAuthorityChecksum, Hex(invocation.Authority.Checksum)) ||
            !TargetMatches(target, invocation) ||
            services.GetService<ISecretStore>() is not { } store)
            return null;

        string? name = Saving
            ? ReferencedSecretName(secretName)
            : (await store.ListAsync(cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(saved => StringComparer.OrdinalIgnoreCase.Equals(saved, secretName));
        if (name is null) return null;

        DateTimeOffset now = UtcNow;
        DateTimeOffset expiresAt = now.AddMinutes(5);
        // A fresh nonce, not the key, makes each review distinct.
        string previewChecksum = Hash(string.Join('\n', commandId, target.AuthorityChecksum,
            Hex(invocation.Authority.Checksum), name, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))));
        foreach ((string key, PreviewEvidence stale) in _previews)
            if (stale.ExpiresAtUtc <= now) _previews.TryRemove(key, out _);
        if (_previews.Count >= 1_024 ||
            !_previews.TryAdd(previewChecksum, new PreviewEvidence(
                target, name, value, displayName, Hex(invocation.Authority.Checksum), expiresAt)))
            return null;
        return Result("preview", previewChecksum, expiresAt, null, applied: false);
    }

    public async ValueTask<StudioCanonicalJson?> ExecuteAsync(
        StudioProducerInvocation invocation, CancellationToken cancellationToken)
    {
        if (!await AuthorizedAsync(invocation, "base.studio.action.execute", cancellationToken).ConfigureAwait(false) ||
            !TryReadExecute(invocation.Request, out Target? target, out string? requestIdentity,
                out string? previewChecksum, out string? responseAuthorityChecksum,
                out Acknowledgement? acknowledgement) ||
            target is null || requestIdentity is null || previewChecksum is null || acknowledgement is null ||
            !AcknowledgementMatches(acknowledgement, previewChecksum) ||
            !_previews.TryRemove(previewChecksum, out PreviewEvidence? preview) ||
            preview.ExpiresAtUtc <= UtcNow ||
            preview.Target != target ||
            !StringComparer.Ordinal.Equals(preview.ResponseAuthorityChecksum, Hex(invocation.Authority.Checksum)) ||
            !StringComparer.Ordinal.Equals(responseAuthorityChecksum, preview.ResponseAuthorityChecksum) ||
            services.GetService<ISecretStore>() is not { } store)
            throw new StudioCommandFailedBeforeInfluenceException();

        bool applied;
        try
        {
            if (Saving)
            {
                await store.SaveAsync(preview.SecretName, preview.Value.AsMemory(), cancellationToken).ConfigureAwait(false);
                applied = true;
            }
            else applied = await store.DeleteAsync(preview.SecretName, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            throw new StudioCommandIndeterminateException();
        }

        if (!applied) throw new StudioCommandFailedBeforeInfluenceException();
        await RecordAsync(preview, cancellationToken).ConfigureAwait(false);
        string receipt = Hash(string.Join('\n', commandId, requestIdentity, previewChecksum, preview.SecretName));
        return Result("execute", previewChecksum, null, receipt, applied: true);
    }

    /// <summary>
    /// The provider's spelling of <paramref name="secretName"/>: a name a composed provider reads, or a further key
    /// of that name. Null otherwise.
    /// </summary>
    private string? ReferencedSecretName(string secretName) =>
        services.GetService<HPDAgentHost>() is { IsStarted: true } &&
        services.GetService<IAgentCompositionService>() is { } composition
            ? AgentStudioProviderConnections.KeyOwner(
                composition.ListProviders().Select(static provider => (provider.Key, provider.SecretNames)), secretName)?.SecretName
            : null;

    /// <summary>
    /// Keeps the key's display name, or forgets it and any default naming the key. The key itself is already saved
    /// or deleted, so a failure here leaves only a missing name or a default the runtime can no longer resolve.
    /// </summary>
    private async ValueTask RecordAsync(PreviewEvidence preview, CancellationToken cancellationToken)
    {
        if (services.GetService<IProviderConnectionCatalog>() is not { } catalog) return;
        string connectionId = ProviderConnectionIds.ForApiKey(preview.SecretName);
        try
        {
            if (Saving) await catalog.SetDisplayNameAsync(connectionId, preview.DisplayName, cancellationToken).ConfigureAwait(false);
            else await catalog.ForgetAsync(connectionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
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

    private bool TryReadPreview(StudioCanonicalJson request, out Target? target, out string? secretName,
        out string? value, out string? displayName, out string? responseAuthorityChecksum)
    {
        target = null;
        secretName = null;
        value = null;
        displayName = null;
        responseAuthorityChecksum = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(request.ToArray());
            JsonElement root = document.RootElement;
            if (!Exact(root, "commandId", "input", "pageId", "responseAuthorityChecksum", "target") ||
                !StringComparer.Ordinal.Equals(root.GetProperty("commandId").GetString(), commandId) ||
                !StringComparer.Ordinal.Equals(root.GetProperty("pageId").GetString(), PageId) ||
                !TryTarget(root.GetProperty("target"), out target))
                return false;
            JsonElement input = root.GetProperty("input");
            if (Saving ? !Exact(input, "displayName", "secretName", "value") : !Exact(input, "secretName")) return false;
            secretName = input.GetProperty("secretName").GetString();
            if (Saving)
            {
                value = input.GetProperty("value").GetString();
                JsonElement name = input.GetProperty("displayName");
                if (name.ValueKind == JsonValueKind.String) displayName = name.GetString()!.Trim();
                else if (name.ValueKind != JsonValueKind.Null) return false;
                if (displayName is { Length: > 80 } || displayName?.Any(char.IsControl) == true) return false;
                if (displayName is { Length: 0 }) displayName = null;
            }
            responseAuthorityChecksum = root.GetProperty("responseAuthorityChecksum").GetString();
            return secretName is { Length: > 0 } && (!Saving || !string.IsNullOrWhiteSpace(value));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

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
                !FreshAuthenticationMatches(root.GetProperty("freshAuthentication"), required: !Saving) ||
                root.GetProperty("acknowledgements").GetArrayLength() != 1 ||
                !TryTarget(root.GetProperty("target"), out target))
                return false;
            JsonElement preview = root.GetProperty("preview");
            JsonElement evidence = root.GetProperty("acknowledgements")[0];
            if (!Exact(preview, "acknowledgements", "applied", "expiresAtUtc", "mode",
                    "previewChecksum", "receiptChecksum") ||
                !StringComparer.Ordinal.Equals(preview.GetProperty("mode").GetString(), "preview") ||
                preview.GetProperty("applied").ValueKind != JsonValueKind.False ||
                preview.GetProperty("receiptChecksum").ValueKind != JsonValueKind.Null ||
                !TryCanonicalTime(preview.GetProperty("expiresAtUtc")) ||
                !Exact(evidence, "impactId", "previewChecksum", "purposeId"))
                return false;
            requestIdentity = root.GetProperty("requestIdentity").GetString();
            previewChecksum = preview.GetProperty("previewChecksum").GetString();
            responseAuthorityChecksum = root.GetProperty("responseAuthorityChecksum").GetString();
            acknowledgement = new Acknowledgement(
                evidence.GetProperty("purposeId").GetString() ?? "",
                evidence.GetProperty("impactId").GetString() ?? "",
                evidence.GetProperty("previewChecksum").GetString() ?? "");
            return requestIdentity is { Length: >= 1 and <= 128 } &&
                requestIdentity.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-') &&
                ValidSha256(previewChecksum) &&
                ValidSha256(responseAuthorityChecksum);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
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

    private (string Purpose, string Impact) AcknowledgementIds => Saving
        ? (SaveConfirmationId, SaveImpactId)
        : (DeleteConfirmationId, DeleteImpactId);

    private bool AcknowledgementMatches(Acknowledgement value, string previewChecksum) =>
        StringComparer.Ordinal.Equals(value.PurposeId, AcknowledgementIds.Purpose) &&
        StringComparer.Ordinal.Equals(value.ImpactId, AcknowledgementIds.Impact) &&
        StringComparer.Ordinal.Equals(value.PreviewChecksum, previewChecksum);

    private StudioCanonicalJson Result(string mode, string previewChecksum, DateTimeOffset? expiresAt,
        string? receiptChecksum, bool applied)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("acknowledgements");
            writer.WriteStartObject();
            writer.WriteString("impactId", AcknowledgementIds.Impact);
            writer.WriteString("purposeId", AcknowledgementIds.Purpose);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteBoolean("applied", applied);
            if (expiresAt is { } expiry) writer.WriteString("expiresAtUtc", Time(expiry));
            else writer.WriteNull("expiresAtUtc");
            writer.WriteString("mode", mode);
            writer.WriteString("previewChecksum", previewChecksum);
            if (receiptChecksum is null) writer.WriteNull("receiptChecksum");
            else writer.WriteString("receiptChecksum", receiptChecksum);
            writer.WriteEndObject();
        }
        return StudioCanonicalJson.Create(buffer.WrittenSpan, 1_048_576);
    }

    private static bool Exact(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Select(static item => item.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(names.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    // Only deleting is destructive; the shell sends fresh authentication for destructive commands alone.
    private static bool FreshAuthenticationMatches(JsonElement value, bool required) =>
        required ? ValidFreshAuthentication(value) : value.ValueKind == JsonValueKind.Null;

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

    private static string Time(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static string Hex(StudioSha256 value) => Convert.ToHexString(value.ToArray()).ToLowerInvariant();

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record Target(string ApplicationId, string AuthorityChecksum);

    private sealed record Acknowledgement(string PurposeId, string ImpactId, string PreviewChecksum);

    private sealed record PreviewEvidence(
        Target Target, string SecretName, string? Value, string? DisplayName, string ResponseAuthorityChecksum,
        DateTimeOffset ExpiresAtUtc);
}
