using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>Reads what the runtime can run agents with: <see cref="AgentRuntime.Composition"/>.</summary>
/// <remarks>Every read is fixed when the runtime is built; reading builds no agent and reads no storage.</remarks>
public interface IAgentCompositionService
{
    /// <summary>The providers agents can name, ordered as the runtime's provider composition orders them.</summary>
    IReadOnlyList<ProviderDescriptorDto> ListProviders();

    /// <summary>The tool harnesses agents can reference, ordered by activation identity.</summary>
    IReadOnlyList<ToolHarnessDescriptorDto> ListHarnesses();

    /// <summary>The middleware agents can declare, ordered by identity.</summary>
    IReadOnlyList<MiddlewareDescriptorDto> ListMiddleware();

    /// <summary>The events the runtime's agents emit, with their compatibility digest.</summary>
    EventCatalogDto GetEvents();

    /// <summary>The inputs the runtime's agents accept, with their compatibility digest.</summary>
    InputCatalogDto GetInputs();

    /// <summary>
    /// Where the runtime's secret chain finds <paramref name="secretName"/>: <c>saved</c> (a host secret store),
    /// <c>environment</c>, <c>configuration</c> or <c>other</c>; null when nothing provides it. Never the value.
    /// </summary>
    ValueTask<string?> GetSecretSourceAsync(string secretName, CancellationToken cancellationToken = default);
}

/// <summary>Maps <see cref="AgentRuntime.Composition"/> to the wire contract.</summary>
public sealed class AgentCompositionService : IAgentCompositionService
{
    private readonly HPDAgentHost _host;

    public AgentCompositionService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    private AgentRuntimeComposition Composition => _host.Runtime.Composition;

    public IReadOnlyList<ProviderDescriptorDto> ListProviders() =>
        Composition.Providers
            .Select(static provider => new ProviderDescriptorDto(
                provider.Key,
                provider.DisplayName,
                provider.Aliases,
                provider.Families.Select(static family => family.ToString()).ToList(),
                provider.DocumentationUri?.OriginalString,
                provider.SecretNames,
                provider.Models
                    .Select(static model => new ProviderModelDescriptorDto(
                        model.Id,
                        model.DisplayName,
                        model.ModelFamily,
                        model.ContextWindow,
                        model.MaxInputTokens,
                        model.MaxOutputTokens,
                        model.InputModalities,
                        model.OutputModalities,
                        model.SupportsReasoning,
                        model.SupportsToolCalls,
                        model.SupportsAttachments,
                        model.ReleaseDate,
                        model.Status))
                    .ToList()))
            .ToList();

    public IReadOnlyList<ToolHarnessDescriptorDto> ListHarnesses() =>
        Composition.ToolHarnesses
            .Select(static harness => new ToolHarnessDescriptorDto(
                harness.Identity,
                harness.Name,
                harness.Description,
                harness.InheritedHarnessIdentities,
                harness.Functions
                    .Select(static function => new ToolHarnessFunctionDescriptorDto(
                        function.Name, function.Description, function.RequiresApproval))
                    .ToList(),
                harness.ConfigType))
            .ToList();

    public IReadOnlyList<MiddlewareDescriptorDto> ListMiddleware() =>
        Composition.Middleware
            .Select(static middleware => new MiddlewareDescriptorDto(
                middleware.Identity,
                middleware.Name,
                middleware.ConfigType,
                middleware.KeepsSessionState,
                middleware.KeepsThreadState))
            .ToList();

    public EventCatalogDto GetEvents()
    {
        var events = Composition.Events;
        return new EventCatalogDto(
            events.Events
                .Select(static entry => new EventCatalogEntryDto(
                    entry.Discriminator,
                    entry.ContractName,
                    entry.Durability.ToString(),
                    entry.ModuleId,
                    entry.ContractDigest))
                .ToList(),
            events.Digest);
    }

    public InputCatalogDto GetInputs()
    {
        var inputs = Composition.Inputs;
        return new InputCatalogDto(
            inputs.Inputs
                .Select(static entry => new InputCatalogEntryDto(
                    entry.Discriminator,
                    entry.ContractName,
                    entry.ModuleId,
                    entry.IsPublic))
                .ToList(),
            inputs.Digest);
    }

    public async ValueTask<string?> GetSecretSourceAsync(string secretName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretName);
        var resolved = await _host.Runtime.SecretResolver.ResolveAsync(secretName, cancellationToken).ConfigureAwait(false);
        if (resolved is not { } secret) return null;
        var source = secret.Source;
        return source.StartsWith("secret-store:", StringComparison.Ordinal) ? "saved"
            : source.StartsWith("env:", StringComparison.Ordinal) ? "environment"
            : source.StartsWith("config:", StringComparison.Ordinal) ? "configuration"
            : "other";
    }
}
