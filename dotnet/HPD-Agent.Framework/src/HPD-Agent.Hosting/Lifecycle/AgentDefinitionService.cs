using HPD.Agent.Hosting.Data;
using HPD.Agent.Validation;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>Maps <see cref="AgentRuntime.Agents"/> to the wire contract.</summary>
public sealed class AgentDefinitionService : IAgentDefinitionService
{
    // Every error the runtime reports with a code starts with "{code}: ".
    private static readonly string[] DefinitionErrorCodes =
    [
        AgentDefinitionProcessLocalException.ErrorCode,
        AgentCompositionErrorCodes.ProviderUnknown,
        AgentCompositionErrorCodes.ProviderFamilyUnsupported,
        AgentCompositionErrorCodes.HarnessUnknown,
        AgentCompositionErrorCodes.HarnessFunctionUnknown,
        AgentCompositionErrorCodes.MiddlewareUnknown
    ];

    private readonly HPDAgentHost _host;

    public AgentDefinitionService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    private AgentDefinitions Definitions => _host.Runtime.Agents;

    public async Task<AgentServiceResult<AgentDefinitionDto>> CreateAgentAsync(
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
            return AgentServiceResult<AgentDefinitionDto>.Success(ToDto(created));
        }
        catch (ValidationException exception)
        {
            return AgentServiceResult<AgentDefinitionDto>.Validation(ByCode(exception.Errors));
        }
        catch (AgentDefinitionReadOnlyException exception)
        {
            return ReadOnly<AgentDefinitionDto>(exception, "created");
        }
        catch (AgentDefinitionExistsException)
        {
            return AgentServiceResult<AgentDefinitionDto>.ConflictWith(
                AgentDefinitionErrorCodes.Exists,
                $"Agent definition '{request.AgentId}' already exists.");
        }
    }

    public async Task<IReadOnlyList<AgentDefinitionDto>> ListAgentsAsync(
        CancellationToken cancellationToken = default)
    {
        var definitions = await Definitions.ListAsync(cancellationToken).ConfigureAwait(false);
        return definitions.Select(ToDto).ToList();
    }

    public async Task<AgentDefinitionDto?> GetAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var definition = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
        return definition is null ? null : ToDto(definition);
    }

    public async Task<AgentServiceResult<AgentDefinitionDto>> UpdateAgentAsync(
        string agentId,
        UpdateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Config is null && request.Metadata is null && request.ClearMetadata is not true)
        {
            return AgentServiceResult<AgentDefinitionDto>.Validation(
                "request",
                ["At least one of 'config', 'metadata', or 'clearMetadata' must be supplied."]);
        }
        if (request.ClearMetadata is true && request.Metadata is not null)
        {
            return AgentServiceResult<AgentDefinitionDto>.Validation(
                "metadata",
                ["metadata and clearMetadata cannot be supplied together."]);
        }

        var existing = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
            return AgentServiceResult<AgentDefinitionDto>.NotFoundWith(
                ThreadServiceErrorCodes.AgentDefinitionNotFound,
                $"Agent definition '{agentId}' was not found.");
        // A patch only applies to an editable definition, so a code definition is refused before patching.
        if (!existing.IsEditable)
            return ReadOnly<AgentDefinitionDto>(agentId, existing.Owner, "changed");

        // Definitions return a fresh snapshot per read; the patch edits a second one so the first
        // stays the unchanged expected value for the conditional update.
        var patchErrors = new List<string>();
        var config = existing.Config;
        if (request.Config is not null)
        {
            var working = await Definitions.GetAsync(agentId, cancellationToken).ConfigureAwait(false);
            if (working is null)
                return AgentServiceResult<AgentDefinitionDto>.NotFoundWith(
                ThreadServiceErrorCodes.AgentDefinitionNotFound,
                $"Agent definition '{agentId}' was not found.");
            config = request.Config.ApplyTo(working.Config, patchErrors);
        }
        if (patchErrors.Count > 0)
            return AgentServiceResult<AgentDefinitionDto>.Validation(ByCode(patchErrors));

        var metadata = request.ClearMetadata is true
            ? null
            : request.Metadata ?? existing.Metadata;

        try
        {
            var updated = await Definitions.UpdateAsync(
                    agentId, config, metadata, replaceMetadata: true, expected: existing, cancellationToken)
                .ConfigureAwait(false);
            return AgentServiceResult<AgentDefinitionDto>.Success(ToDto(updated));
        }
        catch (ValidationException exception)
        {
            return AgentServiceResult<AgentDefinitionDto>.Validation(ByCode(exception.Errors));
        }
        catch (AgentDefinitionReadOnlyException exception)
        {
            return ReadOnly<AgentDefinitionDto>(exception, "changed");
        }
        catch (KeyNotFoundException)
        {
            return AgentServiceResult<AgentDefinitionDto>.NotFoundWith(
                ThreadServiceErrorCodes.AgentDefinitionNotFound,
                $"Agent definition '{agentId}' was not found.");
        }
        catch (AgentStoreConcurrencyException)
        {
            return AgentServiceResult<AgentDefinitionDto>.ConflictWith(
                AgentDefinitionErrorCodes.Changed,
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
                : AgentServiceResult.NotFoundWith(
                    ThreadServiceErrorCodes.AgentDefinitionNotFound,
                    $"Agent definition '{agentId}' was not found.");
        }
        catch (AgentDefinitionReadOnlyException exception)
        {
            return AgentServiceResult.ConflictWith(
                AgentDefinitionErrorCodes.ReadOnly,
                ReadOnlyMessage(exception.AgentId, exception.Owner, "deleted"));
        }
    }

    /// <summary>
    /// Groups errors under the code each starts with; an error without one of the definition codes is under
    /// <see cref="AgentDefinitionErrorCodes.Config"/>. Each error keeps its text, which names its definition path.
    /// </summary>
    internal static IReadOnlyDictionary<string, string[]> ByCode(IEnumerable<string> errors) =>
        errors
            .GroupBy(CodeOf, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.ToArray(), StringComparer.Ordinal);

    private static string CodeOf(string error)
    {
        foreach (var code in DefinitionErrorCodes)
        {
            if (error.Length > code.Length + 1 &&
                error.StartsWith(code, StringComparison.Ordinal) &&
                error[code.Length] == ':')
                return code;
        }
        return AgentDefinitionErrorCodes.Config;
    }

    private static AgentServiceResult<T> ReadOnly<T>(AgentDefinitionReadOnlyException exception, string verb) =>
        ReadOnly<T>(exception.AgentId, exception.Owner, verb);

    private static AgentServiceResult<T> ReadOnly<T>(string agentId, string? owner, string verb) =>
        AgentServiceResult<T>.ConflictWith(AgentDefinitionErrorCodes.ReadOnly, ReadOnlyMessage(agentId, owner, verb));

    private static string ReadOnlyMessage(string agentId, string? owner, string verb) =>
        owner is null
            ? $"Agent definition '{agentId}' is declared in code and cannot be {verb}."
            : $"Agent definition '{agentId}' is declared in code by '{owner}' and cannot be {verb}.";

    private static AgentDefinitionDto ToDto(AgentDefinition definition) => new(
        definition.Id,
        definition.Source,
        definition.Config,
        definition.ProcessLocal
            .Select(static part => new ProcessLocalPartDto(part.Path, part.Kind, part.Description, part.Details))
            .ToList(),
        definition.IsDefault,
        definition.IsEditable)
    {
        CreatedAt = definition.CreatedAt,
        UpdatedAt = definition.UpdatedAt,
        Owner = definition.Owner,
        Metadata = definition.Metadata
    };
}
