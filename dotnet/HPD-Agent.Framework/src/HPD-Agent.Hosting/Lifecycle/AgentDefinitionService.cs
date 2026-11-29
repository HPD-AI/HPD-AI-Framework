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

    private AgentDefinitions Definitions => _host.Runtime.Agents;

    public async Task<AgentServiceResult<StoredAgentDto>> CreateAgentAsync(
        CreateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentId);

        try
        {
            var created = await Definitions.CreateAsync(
                    request.AgentId, request.Config, request.Metadata, cancellationToken)
                .ConfigureAwait(false);
            return AgentServiceResult<StoredAgentDto>.Success(ToDto(created));
        }
        catch (AgentDefinitionProcessLocalException exception)
        {
            return AgentServiceResult<StoredAgentDto>.Validation(
                AgentDefinitionProcessLocalException.ErrorCode, exception.Errors);
        }
        catch (ValidationException exception)
        {
            return AgentServiceResult<StoredAgentDto>.Validation("config", exception.Errors);
        }
        catch (Exception exception) when (exception is AgentDefinitionExistsException or AgentDefinitionReadOnlyException)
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
        // A patch only applies to an editable definition, so a code definition is refused before patching.
        if (!existing.IsEditable)
            return ReadOnly<StoredAgentDto>(agentId, "changed");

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
        if (patchErrors.Count > 0)
            return AgentServiceResult<StoredAgentDto>.Validation("config", patchErrors);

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
        catch (AgentDefinitionProcessLocalException exception)
        {
            return AgentServiceResult<StoredAgentDto>.Validation(
                AgentDefinitionProcessLocalException.ErrorCode, exception.Errors);
        }
        catch (ValidationException exception)
        {
            return AgentServiceResult<StoredAgentDto>.Validation("config", exception.Errors);
        }
        catch (AgentDefinitionReadOnlyException)
        {
            return ReadOnly<StoredAgentDto>(agentId, "changed");
        }
        catch (KeyNotFoundException)
        {
            return AgentServiceResult<StoredAgentDto>.NotFound;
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

        try
        {
            return await Definitions.DeleteAsync(agentId, cancellationToken).ConfigureAwait(false)
                ? AgentServiceResult.Success
                : AgentServiceResult.NotFound;
        }
        catch (AgentDefinitionReadOnlyException)
        {
            return AgentServiceResult.ConflictWith(
                "AgentDefinitionReadOnly",
                $"Agent definition '{agentId}' is declared in code and cannot be deleted.");
        }
    }

    private static AgentServiceResult<T> ReadOnly<T>(string agentId, string verb) =>
        AgentServiceResult<T>.ConflictWith(
            "AgentDefinitionReadOnly",
            $"Agent definition '{agentId}' is declared in code and cannot be {verb}.");

    private static StoredAgentDto ToDto(AgentDefinition definition) => new(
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

    private static AgentSummaryDto ToSummaryDto(AgentDefinition definition) => new(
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
