namespace HPD.Agent.Hosting.Data;

/// <summary>One provider of the runtime's composition, as <see cref="AgentRuntimeComposition.Providers"/> reads it.</summary>
/// <param name="Key">The canonical provider key a definition names in <c>clients.{family}.provider.key</c>.</param>
/// <param name="DisplayName">The provider's display name.</param>
/// <param name="Aliases">Other keys that name the provider.</param>
/// <param name="Families">The client families the provider implements, by <see cref="Providers.ProviderClientFamily"/> name.</param>
/// <param name="DocumentationUri">The provider's documentation, when it declares one.</param>
/// <param name="SecretNames">The secrets the provider reads its default credentials from.</param>
/// <param name="Models">The provider's models when the runtime has a model catalog; otherwise empty.</param>
public sealed record ProviderDescriptorDto(
    string Key,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> Families,
    string? DocumentationUri,
    IReadOnlyList<string> SecretNames,
    IReadOnlyList<ProviderModelDescriptorDto> Models);

/// <summary>One model a provider offers, as the runtime's model catalog describes it.</summary>
/// <param name="Id">The model id a definition names in <c>clients.{family}.modelName</c>.</param>
/// <param name="DisplayName">The model's display name.</param>
/// <param name="ModelFamily">The model family the catalog groups it under.</param>
/// <param name="ContextWindow">The context window, in tokens.</param>
/// <param name="MaxInputTokens">The most input tokens one request takes.</param>
/// <param name="MaxOutputTokens">The most output tokens one response produces.</param>
/// <param name="InputModalities">The input modalities, for example <c>text</c> or <c>image</c>.</param>
/// <param name="OutputModalities">The output modalities.</param>
/// <param name="SupportsReasoning">Whether the model reasons before it answers.</param>
/// <param name="SupportsToolCalls">Whether the model calls tools.</param>
/// <param name="SupportsAttachments">Whether the model takes file attachments.</param>
/// <param name="ReleaseDate">The release date the catalog reports.</param>
/// <param name="Status">The catalog's status for the model, for example <c>deprecated</c>.</param>
public sealed record ProviderModelDescriptorDto(
    string Id,
    string? DisplayName,
    string? ModelFamily,
    int? ContextWindow,
    int? MaxInputTokens,
    int? MaxOutputTokens,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> OutputModalities,
    bool SupportsReasoning,
    bool SupportsToolCalls,
    bool SupportsAttachments,
    string? ReleaseDate,
    string? Status);

/// <summary>One tool harness of the runtime's composition, as <see cref="AgentRuntimeComposition.ToolHarnesses"/> reads it.</summary>
/// <param name="Identity">The exact activation identity a definition names in <c>toolHarnesses[].name</c>.</param>
/// <param name="Name">The harness name (its class name).</param>
/// <param name="Description">The harness description, when it is collapsed behind one.</param>
/// <param name="InheritedHarnessIdentities">The identities of the base harnesses whose behavior it inherits.</param>
/// <param name="Functions">The functions it declares.</param>
/// <param name="ConfigType">The full name of its settings type, when it takes settings.</param>
public sealed record ToolHarnessDescriptorDto(
    string Identity,
    string Name,
    string? Description,
    IReadOnlyList<string> InheritedHarnessIdentities,
    IReadOnlyList<ToolHarnessFunctionDescriptorDto> Functions,
    string? ConfigType);

/// <summary>One function a tool harness declares.</summary>
/// <param name="Name">The model-facing function name a definition names in <c>toolHarnesses[].functions[]</c>.</param>
/// <param name="Description">The declared description, or null when it depends on harness metadata.</param>
/// <param name="RequiresApproval">Whether calling it needs permission.</param>
public sealed record ToolHarnessFunctionDescriptorDto(
    string Name,
    string? Description,
    bool RequiresApproval);

/// <summary>One middleware of the runtime's composition, as <see cref="AgentRuntimeComposition.Middleware"/> reads it.</summary>
/// <param name="Identity">The identity a definition declares in <c>middlewares[].name</c>.</param>
/// <param name="Name">The middleware's type name.</param>
/// <param name="ConfigType">The full name of its settings type, when it takes settings.</param>
/// <param name="KeepsSessionState">Whether it keeps persistent state shared by every thread of a session.</param>
/// <param name="KeepsThreadState">Whether it keeps persistent state per thread.</param>
public sealed record MiddlewareDescriptorDto(
    string Identity,
    string Name,
    string? ConfigType,
    bool KeepsSessionState,
    bool KeepsThreadState);

/// <summary>The events the runtime's agents emit, as <see cref="AgentRuntimeComposition.Events"/> reads them.</summary>
/// <param name="Events">The event contracts in canonical order.</param>
/// <param name="Digest">The structural compatibility digest; a client decodes events only when its digest matches.</param>
public sealed record EventCatalogDto(
    IReadOnlyList<EventCatalogEntryDto> Events,
    string Digest);

/// <summary>One event contract of the runtime's composition.</summary>
/// <param name="Discriminator">The wire discriminator.</param>
/// <param name="ContractName">The contract's type name.</param>
/// <param name="Durability"><c>Durable</c> when the event enters the thread journal, <c>LiveOnly</c> otherwise.</param>
/// <param name="ModuleId">The event module that declares it.</param>
/// <param name="ContractDigest">The digest of its serialized property contract.</param>
public sealed record EventCatalogEntryDto(
    string Discriminator,
    string ContractName,
    string Durability,
    string ModuleId,
    string ContractDigest);

/// <summary>The inputs the runtime's agents accept, as <see cref="AgentRuntimeComposition.Inputs"/> reads them.</summary>
/// <param name="Inputs">The input contracts in canonical order.</param>
/// <param name="Digest">The compatibility digest.</param>
public sealed record InputCatalogDto(
    IReadOnlyList<InputCatalogEntryDto> Inputs,
    string Digest);

/// <summary>One input contract of the runtime's composition.</summary>
/// <param name="Discriminator">The wire discriminator.</param>
/// <param name="ContractName">The contract's type name.</param>
/// <param name="ModuleId">The input module that declares it.</param>
/// <param name="IsPublic">Whether clients may submit it; internal inputs are runtime-only.</param>
public sealed record InputCatalogEntryDto(
    string Discriminator,
    string ContractName,
    string ModuleId,
    bool IsPublic);
