namespace HPD.Agent.Providers;

/// <summary>Creates defensive copies of mutable provider-client authoring configuration.</summary>
public static class ProviderClientConfigSnapshot
{
    /// <summary>Creates a defensive copy of one family configuration: the record is immutable, so only the provider reference is copied.</summary>
    /// <param name="source">The authoring configuration to copy.</param>
    /// <returns>An independent configuration snapshot.</returns>
    public static IProviderClientSettings Clone(IProviderClientSettings source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Provider is null
            ? source
            : ProviderClientSettings.WithProvider(source, CloneProviderReference(source.Provider));
    }

    /// <summary>
    /// Creates a defensive copy and snapshots provider-owned payloads through the
    /// source-generated serialization contracts for the selected provider family.
    /// </summary>
    /// <param name="source">The authoring configuration to copy.</param>
    /// <param name="providerKey">The canonical provider that owns the payloads.</param>
    /// <param name="family">The client family represented by <paramref name="source"/>.</param>
    /// <param name="composition">The immutable provider composition.</param>
    /// <returns>An independent configuration snapshot, including provider-owned payloads.</returns>
    public static IProviderClientSettings Clone(
        IProviderClientSettings source,
        string providerKey,
        ProviderClientFamily family,
        ProviderComposition composition)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentNullException.ThrowIfNull(composition);

        var target = Clone(source);
        // Only a payload the source carries is rewritten, so an unset member stays unset.
        if (source.ProviderConfig is not null)
            target = ProviderClientSettings.WithProviderConfig(target, (IProviderConfig?)SnapshotPayload(
                source.ProviderConfig,
                providerKey,
                family,
                ProviderPayloadKind.Configuration,
                composition));
        if (ProviderClientSettings.ProviderOptions(source) is { } options)
            target = ProviderClientSettings.WithProviderOptions(target, SnapshotPayload(
                options,
                providerKey,
                family,
                ProviderPayloadKind.OperationOptions,
                composition));
        return target;
    }

    /// <summary>Creates a defensive copy of one complete portable provider reference.</summary>
    /// <param name="source">The provider reference to copy.</param>
    /// <returns>An independent provider reference including its authentication selection.</returns>
    public static ProviderReference? CloneProviderReference(ProviderReference? source)
    {
        if (source is null)
            return null;
        return new ProviderReference
        {
            Key = source.Key,
            Backend = source.Backend,
            Authentication = CloneAuthenticationOrNull(source.Authentication)
        };
    }

    /// <summary>Creates a defensive copy of a portable or process-local authentication selection.</summary>
    /// <param name="source">The authentication selection to copy.</param>
    /// <returns>An independent authentication selection.</returns>
    public static ProviderAuthentication CloneAuthentication(ProviderAuthentication source) => source switch
    {
        ApiKeyProviderAuthentication value => new ApiKeyProviderAuthentication { SecretKey = value.SecretKey },
        ExplicitApiKeyProviderAuthentication value => new ExplicitApiKeyProviderAuthentication { RuntimeRegistrationName = value.RuntimeRegistrationName, Literal = value.Literal },
        OAuthProviderAuthentication value => new OAuthProviderAuthentication
        {
            AccountId = value.AccountId,
            Scopes = value.Scopes?.ToArray(),
            AuthorizationProfile = value.AuthorizationProfile,
            StoreKey = value.StoreKey
        },
        ExternalIdentityProviderAuthentication value => new ExternalIdentityProviderAuthentication { CredentialName = value.CredentialName },
        AnonymousProviderAuthentication => new AnonymousProviderAuthentication(),
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private static ProviderAuthentication? CloneAuthenticationOrNull(ProviderAuthentication? source) =>
        source is null ? null : CloneAuthentication(source);

    private static object? SnapshotPayload(
        object? value,
        string providerKey,
        ProviderClientFamily family,
        ProviderPayloadKind kind,
        ProviderComposition composition)
    {
        if (value is null)
            return null;
        if (value is IProviderPortabilityValidator portability)
        {
            var result = portability.ValidatePortability();
            if (!result.IsValid)
                throw new ClientSetupException(new ClientSetupDiagnostic
                {
                    Code = result.Errors.Count == 1
                        ? result.Errors[0].Code
                        : "provider.payload_not_portable",
                    Path = $"clients.{family}.{kind}",
                    Family = family,
                    ProviderKey = providerKey,
                    Message = string.Join("; ", result.Errors.Select(static issue => issue.Message)),
                    Issues = result.Errors
                });
        }
        if (!composition.Serialization.TryGet(providerKey, family, kind, out var contract) || contract is null)
            throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = kind == ProviderPayloadKind.Configuration
                    ? "ProviderConfigTypeMismatch"
                    : "ProviderOptionsTypeMismatch",
                Path = $"clients.{family}",
                Family = family,
                ProviderKey = providerKey,
                Message = $"Provider '{providerKey}' does not declare a {kind} payload for family '{family}'.",
                Guidance = "Install a compatible provider package that declares the required payload contract."
            });
        if (!contract.RuntimeType.IsInstanceOfType(value))
            throw new ClientSetupException(new ClientSetupDiagnostic
            {
                Code = kind == ProviderPayloadKind.Configuration
                    ? "ProviderConfigTypeMismatch"
                    : "ProviderOptionsTypeMismatch",
                Path = $"clients.{family}",
                Family = family,
                ProviderKey = providerKey,
                Message = $"The provider-owned payload is not compatible with provider '{providerKey}' and family '{family}'.",
                Guidance = "Use the provider configuration or operation-options type declared by the selected provider.",
                ExpectedType = contract.RuntimeType.FullName,
                ActualType = value.GetType().FullName
            });
        return contract.Snapshot(value);
    }
}
