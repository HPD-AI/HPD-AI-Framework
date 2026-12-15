using HPD.Agent.ErrorHandling;
using HPD.Agent.Providers.OpenAICompatible;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers.LMStudio;

[HpdProvider("lmstudio", "LM Studio")]
[HpdProviderBackend("local", ProviderAuthenticationKind.Anonymous, IsDefaultBackend = true, IsDefaultAuthentication = true)]
[HpdProviderFamily(ProviderClientFamily.Chat)]
[HpdProviderFamily(ProviderClientFamily.ModelCatalog, BindsModelToClient = false)]
[HpdProviderPayload(ProviderClientFamily.Chat, ProviderPayloadKind.Configuration, typeof(LMStudioProviderConfig), typeof(LMStudioJsonContext))]
[HpdProviderPayload(ProviderClientFamily.ModelCatalog, ProviderPayloadKind.Configuration, typeof(LMStudioProviderConfig), typeof(LMStudioJsonContext))]
[HpdProviderSecretAlias("lmstudio:ApiKey", "LMSTUDIO_API_KEY", "LM_STUDIO_API_KEY")]
[HpdProviderSecretAlias("lmstudio:Endpoint", "LMSTUDIO_ENDPOINT", "LMSTUDIO_BASE_URL", "LMSTUDIO_API_BASE", "LM_STUDIO_ENDPOINT", "LM_STUDIO_BASE_URL", "LM_STUDIO_API_BASE")]
internal sealed class LMStudioProvider : OpenAICompatibleChatProviderBase<LMStudioProviderConfig>,
    IProviderClientFactory<IModelCatalogClient>
{
    internal static readonly Uri DefaultEndpoint = new("http://localhost:1234/v1/");
    internal const string DefaultChatModel = "local-model";

    internal static readonly OpenAICompatibleRequestProfile ChatRequestProfile = new()
    {
        Temperature = true,
        TopP = true,
        TopK = true,
        MaxTokensField = OpenAICompatibleMaxTokensField.MaxTokens,
        FrequencyPenalty = true,
        PresencePenalty = true,
        StopSequences = true,
        Seed = true,
        JsonSchemaResponseFormat = true,
        Tools = true,
        AutoToolChoice = true,
        NoneToolChoice = true,
        RequiredToolChoice = true,
        Vision = true
    };

    private static readonly OpenAICompatibleProviderDefinition ProviderDefinition = new()
    {
        ProviderKey = "lmstudio",
        DisplayName = "LM Studio",
        DefaultEndpoint = DefaultEndpoint,
        DefaultModelId = DefaultChatModel,
        ApiKeySecretKey = "lmstudio:ApiKey",
        EndpointSecretKey = "lmstudio:Endpoint",
        ApiKeyEnvironmentVariables = new[] { "LMSTUDIO_API_KEY", "LM_STUDIO_API_KEY" },
        EndpointEnvironmentVariables = new[] { "LMSTUDIO_ENDPOINT", "LMSTUDIO_BASE_URL", "LMSTUDIO_API_BASE", "LM_STUDIO_ENDPOINT", "LM_STUDIO_BASE_URL", "LM_STUDIO_API_BASE" },
        ProviderUri = new Uri("https://lmstudio.ai/"),
        DocumentationUri = new Uri("https://lmstudio.ai/docs/developer/openai-compat"),
        RequiresApiKey = false,
        RequestProfile = ChatRequestProfile,
        Capabilities = new Dictionary<string, object?>
        {
            ["SupportsStreaming"] = true,
            ["SupportsFunctionCalling"] = true,
            ["SupportsJsonResponseFormat"] = true,
            ["SupportsSeed"] = true,
            ["SupportsVisionInput"] = true,
            ["OpenAICompatibleEndpoint"] = "http://localhost:1234/v1/",
            ["SupportsLocalRuntime"] = true
        }
    };

    protected override OpenAICompatibleProviderDefinition Definition => ProviderDefinition;
    protected override System.Text.Json.Serialization.Metadata.JsonTypeInfo<LMStudioProviderConfig> ConfigurationTypeInfo => LMStudioJsonContext.Default.LMStudioProviderConfig;

    public override IProviderErrorHandler CreateErrorHandler()
        => new OpenAICompatibleErrorHandler(DisplayName);

    /// <summary>The server's own model catalog, read from its REST API beside the OpenAI-compatible route.</summary>
    ValueTask<ProviderClientConstruction<IModelCatalogClient>> IProviderClientFactory<IModelCatalogClient>.CreateAsync(
        ProviderClientConstructionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var config = context.EffectiveConfig;
        var apiKey = GetApiKey(context.CredentialBinding, required: false);
        var httpClient = context.Services.HttpClientFactory.CreateClient("hpd-provider-lmstudio-models");
        ConfigureHttpClient(httpClient, config, apiKey);
        return ValueTask.FromResult(new ProviderClientConstruction<IModelCatalogClient>
        {
            Client = new LMStudioModelCatalogClient(
                httpClient,
                LMStudioModelCatalogClient.ServerRoot(config.Endpoint ?? DefaultEndpoint),
                config.Provider.Backend.BackendKey,
                context.Services.TimeProvider),
            Owner = ProviderClientConstructionUtilities.Own(httpClient)
        });
    }

    public override ProviderMetadata GetMetadata()
    {
        var metadata = base.GetMetadata();
        var families = new Dictionary<ProviderClientFamily, ProviderFamilyDescriptor>(metadata.Families)
        {
            [ProviderClientFamily.ModelCatalog] = new()
            {
                Family = ProviderClientFamily.ModelCatalog,
                BindsModelToClient = false
            }
        };
        return new ProviderMetadata
        {
            ProviderKey = metadata.ProviderKey,
            DisplayName = metadata.DisplayName,
            DocumentationUri = metadata.DocumentationUri,
            Families = families
        };
    }

    public override ProviderValidationResult ValidateConfiguration(EffectiveProviderClientConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Family == ProviderClientFamily.ModelCatalog
            ? ProviderValidationResult.Success()
            : base.ValidateConfiguration(config);
    }
}
