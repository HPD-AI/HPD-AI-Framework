#pragma warning disable MEAI001 // Decision clients are an experimental Microsoft.Extensions.AI contract.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HPD.Agent.ErrorHandling;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.TypeSafe;

/// <summary>
/// TypeSafe's Jev, a decision model: it answers yes/no, choice and score questions with probabilities rather than
/// writing text. Jev answers over the System One protocol at <c>https://api.typesafe.ai/v1/systemone</c>.
/// </summary>
[HpdProvider("typesafe", "TypeSafe", DocumentationUrl = "https://typesafe.ai")]
[HpdProviderBackend("platform", ProviderAuthenticationKind.ApiKey, IsDefaultBackend = true, IsDefaultAuthentication = true, DefaultSecretKey = "typesafe:ApiKey")]
[HpdProviderFamily(ProviderClientFamily.Decision)]
[HpdProviderPayload(ProviderClientFamily.Decision, ProviderPayloadKind.Configuration, typeof(TypeSafeProviderConfig), typeof(TypeSafeJsonContext))]
[HpdProviderSecretAlias("typesafe:ApiKey", "TYPESAFE_API_KEY")]
internal sealed class TypeSafeProvider : IProvider, IProviderClientFactory<IDecisionClient>, IProviderSecretAliasProvider
{
    internal static readonly Uri DefaultEndpoint = new("https://api.typesafe.ai");
    internal const string DefaultDecisionModel = "jev-latest";

    /// <summary>Jev's limits: 255 candidates per choice question and 10 levels per score question.</summary>
    internal static readonly DecisionRequestLimits JevLimits = new(MaxChoiceCandidates: 255, MaxScoreLevels: 10);

    /// <summary>The header TypeSafe requires on a request with images.</summary>
    internal const string ImagesHeader = "TypeSafe-Danger-Zone-Images";

    /// <summary>The header that raises Jev's context to 262,144 tokens.</summary>
    internal const string LongContextHeader = "TypeSafe-Danger-Zone-Long-Context";

    private static readonly IReadOnlyDictionary<string, string> ImageHeaders =
        new Dictionary<string, string> { [ImagesHeader] = "true" };

    public string ProviderKey => "typesafe";
    public string DisplayName => "TypeSafe";

    public IReadOnlyList<ProviderSecretAliasRegistration> SecretAliases { get; } =
        new ProviderSecretAliasRegistration[]
        {
            new("typesafe:ApiKey", new[] { "TYPESAFE_API_KEY" }),
        };

    public ProviderClientCredentialBinding ResolveCredentialBinding(ProviderClientBindingDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return ProviderClientCredentialBinding.ConstructionTime;
    }

    public ValueTask<ProviderClientConstruction<IDecisionClient>> CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = ProviderClientConstructionUtilities.GetRequiredApiKey(context.CredentialBinding);
        var providerConfig = ReadConfig(config);

        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-typesafe");
        if (providerConfig?.TimeoutMs is { } timeoutMs)
            httpClient.Timeout = TimeSpan.FromMilliseconds(timeoutMs);
        httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");
        if (providerConfig?.LongContext == true)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(LongContextHeader, "true");
        foreach (var header in config.CustomHeaders)
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);

        IDecisionClient client = new SystemOneDecisionClient(
            httpClient,
            config.Endpoint ?? DefaultEndpoint,
            ProviderKey,
            string.IsNullOrWhiteSpace(config.ModelName) ? DefaultDecisionModel : config.ModelName,
            JevLimits,
            SystemOneMedia.Assets,
            ImageHeaders);
        return ValueTask.FromResult(new ProviderClientConstruction<IDecisionClient>
        {
            Client = client,
            Owner = ProviderClientConstructionUtilities.Own(client, httpClient)
        });
    }

    public IProviderErrorHandler CreateErrorHandler() => new GenericErrorHandler();

    public ProviderMetadata GetMetadata() => new()
    {
        ProviderKey = ProviderKey,
        DisplayName = DisplayName,
        DocumentationUri = new Uri("https://typesafe.ai"),
        Families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>
        {
            [ProviderClientFamily.Decision] = new() { Family = ProviderClientFamily.Decision }
        }
    };

    public ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        var errors = new List<ProviderValidationIssue>();
        if (config.Family != ProviderClientFamily.Decision)
            errors.Add(new ProviderValidationIssue("provider.family_unsupported", "family", "TypeSafe supports only decisions."));
        if (ReadConfig(config)?.TimeoutMs is <= 0)
            errors.Add(new ProviderValidationIssue("provider.configuration_invalid", "providerConfig", "TimeoutMs must be greater than zero when specified."));
        return errors.Count > 0
            ? ProviderValidationResult.Failure(errors.ToArray())
            : ProviderValidationResult.Success();
    }

    private static TypeSafeProviderConfig? ReadConfig(EffectiveProviderClientConfig config) =>
        config.ProviderConfiguration.CanonicalPayload.IsEmpty
            ? null
            : JsonSerializer.Deserialize(
                config.ProviderConfiguration.CanonicalPayload.AsSpan(),
                TypeSafeJsonContext.Default.TypeSafeProviderConfig);
}
