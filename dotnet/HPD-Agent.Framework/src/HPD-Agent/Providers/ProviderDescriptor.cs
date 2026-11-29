namespace HPD.Agent.Providers;

/// <summary>One provider of a runtime's composition.</summary>
/// <param name="Key">The canonical provider key.</param>
/// <param name="DisplayName">The provider's display name.</param>
/// <param name="Aliases">Other keys that name the provider.</param>
/// <param name="Families">The client families the provider implements.</param>
/// <param name="DocumentationUri">The provider's documentation, when it declares one.</param>
/// <param name="SecretNames">The secrets the provider reads its default credentials from (for example <c>openai:ApiKey</c>).</param>
/// <param name="Models">
/// The provider's models, when the runtime was built with a model catalog
/// (<see cref="AgentRuntimeBuilder.WithProviderModelCatalog"/>); otherwise empty.
/// </param>
public sealed record ProviderDescriptor(
    string Key,
    string DisplayName,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<ProviderClientFamily> Families,
    Uri? DocumentationUri,
    IReadOnlyList<string> SecretNames,
    IReadOnlyList<ProviderModelDescriptor> Models)
{
    internal static ProviderDescriptor From(IProviderDescriptor descriptor, IReadOnlyList<ProviderModelDescriptor> models)
    {
        var families = descriptor.Families.Keys
            .Concat(descriptor.Backends.Values.SelectMany(static backend => backend.Families.Keys))
            .Distinct()
            .Order()
            .ToArray();
        var secrets = descriptor.Backends.Values
            .OrderByDescending(static backend => backend.IsDefault)
            .ThenBy(static backend => backend.BackendKey, StringComparer.Ordinal)
            .SelectMany(static backend => backend.Authentication)
            .Select(static authentication => authentication.DefaultSecretKey)
            .OfType<string>()
            .Where(static name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var aliases = descriptor.Aliases
            .Where(alias => !string.Equals(alias, descriptor.ProviderKey, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return new ProviderDescriptor(
            descriptor.ProviderKey, descriptor.DisplayName, aliases, families, descriptor.DocumentationUri, secrets, models);
    }
}

/// <summary>One model a provider offers, as a model catalog describes it.</summary>
/// <param name="Id">The model id a definition names in <c>clients.{family}.modelName</c>.</param>
public sealed record ProviderModelDescriptor(string Id)
{
    /// <summary>The model's display name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The model family the catalog groups it under.</summary>
    public string? ModelFamily { get; init; }

    /// <summary>The context window, in tokens.</summary>
    public int? ContextWindow { get; init; }

    /// <summary>The most input tokens one request takes, when the catalog distinguishes it from the context window.</summary>
    public int? MaxInputTokens { get; init; }

    /// <summary>The most output tokens one response produces.</summary>
    public int? MaxOutputTokens { get; init; }

    /// <summary>The input modalities (for example <c>text</c>, <c>image</c>).</summary>
    public IReadOnlyList<string> InputModalities { get; init; } = [];

    /// <summary>The output modalities.</summary>
    public IReadOnlyList<string> OutputModalities { get; init; } = [];

    /// <summary>Whether the model reasons before it answers.</summary>
    public bool SupportsReasoning { get; init; }

    /// <summary>Whether the model calls tools.</summary>
    public bool SupportsToolCalls { get; init; }

    /// <summary>Whether the model takes file attachments.</summary>
    public bool SupportsAttachments { get; init; }

    /// <summary>The release date the catalog reports, as it reports it.</summary>
    public string? ReleaseDate { get; init; }

    /// <summary>The catalog's status for the model (for example <c>deprecated</c>), or null.</summary>
    public string? Status { get; init; }
}

/// <summary>
/// Supplies the models of a runtime's providers. <see cref="AgentRuntimeBuilder.BuildAsync"/> reads it once and the
/// runtime's composition keeps what it returned (<see cref="ProviderDescriptor.Models"/>).
/// </summary>
public interface IProviderModelCatalog
{
    /// <summary>Returns the models of each provider the catalog knows, keyed by provider key.</summary>
    /// <param name="providerKeys">The canonical keys of the runtime's providers.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Models by provider key; a provider the catalog does not know is left out.</returns>
    ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>> GetModelsAsync(
        IReadOnlyList<string> providerKeys,
        CancellationToken cancellationToken = default);
}
