using HPD.Agent.Hosting.Data;
using HPD.Agent.Validation;

namespace HPD.Agent.Hosting.Lifecycle;

public sealed class AgentDefinitionService : IAgentDefinitionService
{
    private readonly HPDAgentHost _host;

    public AgentDefinitionService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    private AgentDefinitions Definitions => _host.Agent.Definitions;

    public async Task<AgentServiceResult<StoredAgentDto>> CreateAgentAsync(
        CreateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentId);

        var errors = AgentConfigValidator.Validate(request.Config, _host.Options.ValidationLimits);
        if (errors.Count > 0)
            return AgentServiceResult<StoredAgentDto>.Validation("config", errors);

        if (await Definitions.GetAsync(request.AgentId, cancellationToken).ConfigureAwait(false) is not null)
        {
            return AgentServiceResult<StoredAgentDto>.ConflictWith(
                "AgentAlreadyExists",
                $"Agent definition '{request.AgentId}' already exists.");
        }

        try
        {
            var created = await Definitions.CreateAsync(
                    request.AgentId, request.Config, request.Metadata, cancellationToken)
                .ConfigureAwait(false);
            return AgentServiceResult<StoredAgentDto>.Success(ToDto(created));
        }
        catch (InvalidOperationException exception) when (
            exception.Message.StartsWith("definition_exists", StringComparison.Ordinal) ||
            exception.Message.StartsWith("definition_id_reserved", StringComparison.Ordinal))
        {
            return AgentServiceResult<StoredAgentDto>.ConflictWith(
                "AgentAlreadyExists",
                $"Agent definition '{request.AgentId}' already exists.");
        }
    }

    public async Task<IReadOnlyList<AgentSummaryDto>> ListAgentsAsync(
        CancellationToken cancellationToken = default)
    {
        var definitions = await Definitions.ListAsync(cancellationToken).ConfigureAwait(false);
        return definitions.Select(ToSummaryDto).ToList();
    }

    public async Task<StoredAgentDto?> GetAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var definition = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
        return definition is null ? null : ToDto(definition);
    }

    public async Task<AgentServiceResult<StoredAgentDto>> UpdateAgentAsync(
        string agentId,
        UpdateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Config is null && request.Metadata is null && request.ClearMetadata is not true)
        {
            return AgentServiceResult<StoredAgentDto>.Validation(
                "request",
                ["At least one of 'config', 'metadata', or 'clearMetadata' must be supplied."]);
        }
        if (request.ClearMetadata is true && request.Metadata is not null)
        {
            return AgentServiceResult<StoredAgentDto>.Validation(
                "metadata",
                ["metadata and clearMetadata cannot be supplied together."]);
        }

        var existing = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return AgentServiceResult<StoredAgentDto>.NotFound;
        if (!existing.IsEditable)
            return ReadOnly<StoredAgentDto>(agentId);

        // Definitions return a fresh snapshot per read; the patch edits a second one so the first
        // stays the unchanged expected value for the conditional update.
        var patchErrors = new List<string>();
        var config = existing.Config;
        if (request.Config is not null)
        {
            var working = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
            if (working is null)
                return AgentServiceResult<StoredAgentDto>.NotFound;
            config = request.Config.ApplyTo(working.Config, patchErrors);
        }
        var errors = patchErrors
            .Concat(AgentConfigValidator.Validate(config, _host.Options.ValidationLimits))
            .ToList();
        if (errors.Count > 0)
            return AgentServiceResult<StoredAgentDto>.Validation("config", errors);

        var metadata = request.ClearMetadata is true
            ? null
            : request.Metadata ?? existing.Metadata;

        try
        {
            var updated = await Definitions.UpdateAsync(
                    agentId, config, metadata, replaceMetadata: true, expected: existing, cancellationToken)
                .ConfigureAwait(false);
            return AgentServiceResult<StoredAgentDto>.Success(ToDto(updated));
        }
        catch (AgentStoreConcurrencyException)
        {
            return AgentServiceResult<StoredAgentDto>.ConflictWith(
                "AgentDefinitionConcurrencyConflict",
                $"Agent definition '{agentId}' changed after it was read. Refresh and retry the update.");
        }
    }

    public async Task<AgentServiceResult> DeleteAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        var existing = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return AgentServiceResult.NotFound;
        if (!existing.IsEditable)
        {
            return AgentServiceResult.ConflictWith(
                "AgentDefinitionReadOnly",
                $"Agent definition '{agentId}' is declared in code and cannot be deleted.");
        }

        await Definitions.DeleteAsync(agentId, cancellationToken).ConfigureAwait(false);
        return AgentServiceResult.Success;
    }

    private static AgentServiceResult<T> ReadOnly<T>(string agentId) =>
        AgentServiceResult<T>.ConflictWith(
            "AgentDefinitionReadOnly",
            $"Agent definition '{agentId}' is declared in code and cannot be changed.");

    private static StoredAgentDto ToDto(AgentDefinitionInfo definition) => new(
        definition.Id,
        definition.Config.Name,
        definition.Config,
        definition.CreatedAt,
        definition.UpdatedAt,
        definition.Metadata)
    {
        Source = definition.Source,
        IsDefault = definition.IsDefault
    };

    private static AgentSummaryDto ToSummaryDto(AgentDefinitionInfo definition) => new(
        definition.Id,
        definition.Config.Name,
        definition.CreatedAt,
        definition.UpdatedAt,
        definition.Metadata)
    {
        Source = definition.Source,
        IsDefault = definition.IsDefault
    };
}
