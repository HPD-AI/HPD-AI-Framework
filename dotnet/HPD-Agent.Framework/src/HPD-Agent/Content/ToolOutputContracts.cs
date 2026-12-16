using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>Marks a native tool-result property whose complete value should be stored as retrievable content.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = true)]
public sealed class OffloadAttribute : Attribute
{
    /// <summary>Gets or sets the disclosure classification of the offloaded value.</summary>
    public ContentSensitivity Sensitivity { get; set; } = ContentSensitivity.Internal;
}

/// <summary>Controls how stored content is delivered.</summary>
public enum ContentDisposition
{
    ProviderMaterialized,
    ModelRetrievable,
    InternalOnly
}

/// <summary>Describes the practical lifetime of stored content.</summary>
public enum ContentLifetime
{
    Ephemeral,
    SessionLifetime,
    SessionLifetimeAcrossRestart
}

/// <summary>Classifies the disclosure and handling requirements of content.</summary>
public enum ContentSensitivity
{
    Public,
    Internal,
    Restricted
}

/// <summary>Identifies one independently retrievable member of a content bundle.</summary>
public sealed record ContentPartReference
{
    /// <summary>Gets the part name.</summary>
    public required string Name { get; init; }
    /// <summary>Gets the SHA-256 digest of the exact part bytes.</summary>
    public required string Digest { get; init; }
    /// <summary>Gets the part media type.</summary>
    public required string MediaType { get; init; }
    /// <summary>Gets the part size.</summary>
    public required long SizeBytes { get; init; }
    /// <summary>Gets the part sensitivity.</summary>
    public required ContentSensitivity Sensitivity { get; init; }
}

/// <summary>Records the trusted runtime provenance of stored content.</summary>
public sealed record ContentSourceInfo
{
    /// <summary>Gets the owning session.</summary>
    public required string SessionId { get; init; }
    /// <summary>Gets the owning thread.</summary>
    public required string ThreadId { get; init; }
    /// <summary>Gets the source call identifier.</summary>
    public string? CallId { get; init; }
    /// <summary>Gets the source function name.</summary>
    public string? FunctionName { get; init; }
    /// <summary>Gets the source part name.</summary>
    public string? PartName { get; init; }
}

/// <summary>Identifies one immutable stored content bundle and its retrieval metadata.</summary>
public sealed record ContentReference
{
    /// <summary>Gets the content identifier.</summary>
    public required string ContentId { get; init; }
    /// <summary>Gets the exact content version.</summary>
    public string? Version { get; init; }
    /// <summary>Gets the bundle SHA-256 digest.</summary>
    public required string Digest { get; init; }
    /// <summary>Gets the bundle media type.</summary>
    public required string MediaType { get; init; }
    /// <summary>Gets the bundle size.</summary>
    public required long SizeBytes { get; init; }
    /// <summary>Gets the delivery disposition.</summary>
    public required ContentDisposition Disposition { get; init; }
    /// <summary>Gets the practical lifetime.</summary>
    public required ContentLifetime Lifetime { get; init; }
    /// <summary>Gets the strictest sensitivity across the bundle.</summary>
    public required ContentSensitivity Sensitivity { get; init; }
    /// <summary>Gets the optional expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>Gets trusted source metadata.</summary>
    public required ContentSourceInfo Source { get; init; }
    /// <summary>Gets the independently retrievable parts.</summary>
    public IReadOnlyList<ContentPartReference> Parts { get; init; } = [];
}

/// <summary>Controls whether native marked output is stored and replaced.</summary>
public sealed record ToolOutputConfig
{
    /// <summary>Gets whether [Offload] properties are projected.</summary>
    [RunOverridable] public bool Enabled { get; init; } = true;
    /// <summary>
    /// Gets the optional model-facing result byte cap. Null (the default) means no limit, for foreground and background
    /// results alike; a host may set a positive cap, and a foreground result above it becomes a <c>tool_output_too_large</c> error.
    /// </summary>
    [RunOverridable] public long? MaxInlineResultBytes { get; init; }
    /// <summary>Gets the failure policy for projection and inline overflow.</summary>
    [RunOverridable] public ToolOutputFailureMode FailureMode { get; init; } = ToolOutputFailureMode.FailClosed;
    /// <summary>Gets whether stored references may be retrieved.</summary>
    [RunOverridable] public bool ContentRetrievalEnabled { get; init; } = true;
    /// <summary>Gets retrieval limits.</summary>
    [RunOverridable] public ContentRetrievalLimits RetrievalLimits { get; init; } = new();
    /// <summary>
    /// Gets whether the model sees each tool's result shape. When on, each tool's description ends with a
    /// <c>Returns:</c> line giving its result shape (<c>Returns: unknown</c> when it declares none). Unset (null) means on when the agent uses
    /// ToolGraph (<see cref="AgentConfig.ToolGraph"/>), otherwise off.
    /// </summary>
    [RunOverridable] public bool? ShowResultShape { get; init; }

    /// <summary>Validates every rule of this value, including the relations between the retrieval limits.</summary>
    internal IReadOnlyList<string> Validate(string path)
    {
        var errors = new List<string>(ValidateMembers(path));
        if (RetrievalLimits is { } limits)
        {
            if (limits.MaxReadBytesPerTurn < limits.MaxReadBytesPerCall)
                errors.Add($"{path}.RetrievalLimits.MaxReadBytesPerTurn must be at least MaxReadBytesPerCall.");
        }
        return errors;
    }

    /// <summary>
    /// Validates the rules that concern one member at a time. A run layer is checked this way before an agent is known,
    /// because a layer that sets only one of two related limits is valid against the agent that supplies the other.
    /// </summary>
    internal IReadOnlyList<string> ValidateMembers(string path)
    {
        var errors = new List<string>();
        if (MaxInlineResultBytes is <= 0)
            errors.Add($"{path}.MaxInlineResultBytes must be positive.");
        if (!Enum.IsDefined(FailureMode))
            errors.Add($"{path}.FailureMode is invalid.");
        if (RetrievalLimits is null)
        {
            errors.Add($"{path}.RetrievalLimits is required.");
            return errors;
        }
        var limits = RetrievalLimits;
        if (limits.MaxListResultsPerCall <= 0)
            errors.Add($"{path}.RetrievalLimits.MaxListResultsPerCall must be positive.");
        if (limits.MaxReadBytesPerCall <= 0)
            errors.Add($"{path}.RetrievalLimits.MaxReadBytesPerCall must be positive.");
        if (limits.MaxReadCallsPerTurn <= 0)
            errors.Add($"{path}.RetrievalLimits.MaxReadCallsPerTurn must be positive.");
        if (limits.MaxListCallsPerTurn <= 0)
            errors.Add($"{path}.RetrievalLimits.MaxListCallsPerTurn must be positive.");
        return errors;
    }
}

/// <summary>
/// The run-time overrides of <see cref="ToolOutputConfig"/>; every member is generated from the record's <c>[RunOverridable]</c> settings.
/// This declaration exists only so the source-generated JSON contexts of this assembly can see the type; they cannot see generated code.
/// </summary>
[JsonConverter(typeof(ConfigOverridesJsonConverter<ToolOutputConfigOverrides>))]
public sealed partial record ToolOutputConfigOverrides;

/// <summary>Controls final result behavior after offload projection.</summary>
public enum ToolOutputFailureMode
{
    FailClosed,
    PreserveInline
}

/// <summary>Bounds content list and read operations.</summary>
public sealed record ContentRetrievalLimits
{
    /// <summary>Gets the maximum list size per call.</summary>
    public int MaxListResultsPerCall { get; init; } = 50;
    /// <summary>Gets the maximum read size per call.</summary>
    public long MaxReadBytesPerCall { get; init; } = 64 * 1024;
    /// <summary>Gets the maximum read bytes per accepted input turn.</summary>
    public long MaxReadBytesPerTurn { get; init; } = 256 * 1024;
    /// <summary>Gets the maximum read calls per accepted input turn.</summary>
    public int MaxReadCallsPerTurn { get; init; } = 8;
    /// <summary>Gets the maximum list calls per accepted input turn.</summary>
    public int MaxListCallsPerTurn { get; init; } = 8;
}

/// <summary>Resolves whether tool descriptions carry result shapes.</summary>
internal static class ResultShapeSetting
{
    /// <summary>
    /// Whether the model sees result shapes: the run's <see cref="ToolOutputConfigOverrides.ShowResultShape"/>, else the
    /// agent's <see cref="ToolOutputConfig.ShowResultShape"/>; unset means on exactly when the agent uses ToolGraph.
    /// </summary>
    internal static bool ResultShapesOn(AgentConfig? agent, AgentRunConfig? run)
        => ToolOutputSettings.Resolve(run?.ToolOutputs, agent?.ToolOutputs).ShowResultShape ?? agent?.ToolGraph is not null;
}

/// <summary>Combines an agent's tool-output settings with a run's overrides.</summary>
internal static class ToolOutputSettings
{
    /// <summary>The effective settings: the run's overrides applied over the agent's value (library defaults when the agent has none).</summary>
    internal static ToolOutputConfig Resolve(ToolOutputConfigOverrides? run, ToolOutputConfig? agent, string path = "RunConfig.ToolOutputs")
        => run is null ? agent ?? new ToolOutputConfig() : run.Apply(agent ?? new ToolOutputConfig(), path);

    /// <summary>Combines two run layers; <paramref name="higher"/> wins member by member, and either may be absent.</summary>
    internal static ToolOutputConfigOverrides? Layer(ToolOutputConfigOverrides? lower, ToolOutputConfigOverrides? higher,
        string lowerLayer = "the lower layer", string higherLayer = "the higher layer")
        => lower is null ? higher : higher is null ? lower
            : ToolOutputConfigOverrides.Layer(lower, higher, lowerLayer, higherLayer, "ToolOutputs");

    /// <summary>
    /// Checks one run layer on its own: its shape, then each applied member against the library defaults. Relations between
    /// limits wait for the agent (see <see cref="ValidateAgainst"/>).
    /// </summary>
    internal static IReadOnlyList<string> ValidateLayer(ToolOutputConfigOverrides layer, string path)
    {
        layer.Validate(path);
        return layer.Apply(new ToolOutputConfig(), path).ValidateMembers(path);
    }

    /// <summary>Checks the effective value of a run layer over the agent that will run it.</summary>
    internal static IReadOnlyList<string> ValidateAgainst(ToolOutputConfigOverrides layer, ToolOutputConfig? agent, string path)
        => Resolve(layer, agent, path).Validate(path);
}

/// <summary>Declares one serialized result property selected for offloading.</summary>
public sealed record ContentProjectionPath(
    string Pointer,
    string Name,
    ContentSensitivity Sensitivity,
    bool StreamingCapture = false,
    string MediaType = "application/json");

/// <summary>Describes generated native tool-result projection metadata.</summary>
public sealed record ContentProjectionPlan(
    Type ResultType,
    IReadOnlyList<ContentProjectionPath> Paths)
{
    /// <summary>Gets whether the plan contains any offloaded properties.</summary>
    public bool HasOffloads => Paths.Count > 0;
}

/// <summary>Deletes all content in a closed store scope.</summary>
public interface IContentStoreLifecycle
{
    /// <summary>Deletes all content in the specified scope.</summary>
    ValueTask DeleteScopeAsync(ContentScope scope, CancellationToken cancellationToken = default);
}

/// <summary>Represents buffered or streamed output captured during tool execution.</summary>
public sealed class ContentCapturePart : IAsyncDisposable
{
    private Stream _stream = new MemoryStream();
    private bool _completed;

    internal ContentCapturePart(string name, string mediaType, ContentSensitivity sensitivity)
    {
        Name = name;
        MediaType = mediaType;
        Sensitivity = sensitivity;
    }

    /// <summary>Gets the part name.</summary>
    public string Name { get; }
    /// <summary>Gets the part media type.</summary>
    public string MediaType { get; }
    /// <summary>Gets the part sensitivity.</summary>
    public ContentSensitivity Sensitivity { get; }
    /// <summary>Gets the captured size.</summary>
    public long SizeBytes => _stream.Length;

    /// <summary>Writes bytes to the capture.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_completed, this);
        await _stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finalizes the capture and returns its complete bytes.</summary>
    /// <remarks>Finalization is idempotent. Tool result projection calls this before bundle publication.</remarks>
    public byte[] Complete()
    {
        if (_completed)
            return ((MemoryStream)_stream).ToArray();
        _completed = true;
        return ((MemoryStream)_stream).ToArray();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _stream.DisposeAsync();
}

/// <summary>Creates tool-output captures without exposing content-store internals to tool bodies.</summary>
public sealed class FunctionContentOutputs
{
    /// <summary>Creates one named buffered or streamed output part.</summary>
    /// <param name="name">The stable part name.</param>
    /// <param name="mediaType">The media type of the captured bytes.</param>
    /// <param name="sensitivity">The required disclosure classification.</param>
    public ContentCapturePart CreatePart(
        string name,
        string mediaType,
        ContentSensitivity sensitivity = ContentSensitivity.Internal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        if (!Enum.IsDefined(sensitivity))
            throw new ArgumentOutOfRangeException(nameof(sensitivity));
        return new ContentCapturePart(name, mediaType, sensitivity);
    }
}
