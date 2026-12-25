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

/// <summary>
/// Controls whether native marked output is stored and replaced. One type serves the agent definition
/// (<see cref="AgentConfig.ToolOutputs"/>), a run (<see cref="AgentRunConfig.ToolOutputs"/>) and sub-agent defaults
/// (<see cref="SubAgentRunDefaults.ToolOutputs"/>). A member a run leaves unset inherits the layer beneath; every member here is
/// run-settable and replaces the value beneath it.
/// </summary>
[AgentConfig(Section = "toolOutputs")]
[JsonConverter(typeof(SettingsJsonConverter<ToolOutputSettings>))]
public sealed partial record ToolOutputSettings
{
    /// <summary>Gets whether [Offload] properties are projected.</summary>
    [RunConfig(Combine.Replace)] public partial bool Enabled { get; init; } = true;
    /// <summary>
    /// Gets the optional model-facing result byte cap. Null (the default) means no limit, for foreground and background
    /// results alike; a host may set a positive cap, and a foreground result above it becomes a <c>tool_output_too_large</c> error.
    /// A run that sets this to null removes a cap the agent set; a run that leaves it unset keeps the agent's cap.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial long? MaxInlineResultBytes { get; init; }
    /// <summary>Gets the failure policy for projection and inline overflow.</summary>
    [RunConfig(Combine.Replace)] public partial ToolOutputFailureMode FailureMode { get; init; } = ToolOutputFailureMode.FailClosed;
    /// <summary>Gets whether stored references may be retrieved.</summary>
    [RunConfig(Combine.Replace)] public partial bool ContentRetrievalEnabled { get; init; } = true;
    /// <summary>Gets retrieval limits. A run that sets this replaces the whole record; its members are never layered one by one.</summary>
    [RunConfig(Combine.Replace)] public partial ContentRetrievalLimits RetrievalLimits { get; init; } = new();
    /// <summary>
    /// Gets how many stored media from tool results (<see cref="FunctionContentOutputs.OffloadAsync"/>) are sent to the model:
    /// the newest ones, from this many up to twice as many less one, so the set sent changes in steps and the provider's
    /// prompt cache holds. Older ones are sent as a one-line note naming their content id. Default 3, or more when a tool
    /// that works from pictures asks for it (<see cref="FunctionContentOutputs.OffloadAsync"/>); a number set here is final.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial int MaxModelMedia { get; init; } = 3;
    /// <summary>
    /// Gets whether the model sees each tool's result shape. When on, each tool's description ends with a
    /// <c>Returns:</c> line giving its result shape (<c>Returns: unknown</c> when it declares none). Unset (null) means on when the agent uses
    /// ToolGraph (<see cref="AgentConfig.ToolGraph"/>), otherwise off. In a run, an unset member keeps the agent's setting while an
    /// explicit null falls back to that ToolGraph rule.
    /// </summary>
    [RunConfig(Combine.Replace)] public partial bool? ShowResultShape { get; init; }

    internal IReadOnlyList<string> Validate(string path)
    {
        var errors = new List<string>();
        if (MaxInlineResultBytes is <= 0)
            errors.Add($"{path}.MaxInlineResultBytes must be positive.");
        if (MaxModelMedia <= 0)
            errors.Add($"{path}.MaxModelMedia must be positive.");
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
        if (limits.MaxReadBytesPerTurn < limits.MaxReadBytesPerCall)
            errors.Add($"{path}.RetrievalLimits.MaxReadBytesPerTurn must be at least MaxReadBytesPerCall.");
        if (limits.MaxReadCallsPerTurn <= 0)
            errors.Add($"{path}.RetrievalLimits.MaxReadCallsPerTurn must be positive.");
        if (limits.MaxListCallsPerTurn <= 0)
            errors.Add($"{path}.RetrievalLimits.MaxListCallsPerTurn must be positive.");
        return errors;
    }
}

/// <summary>Controls final result behavior after offload projection.</summary>
public enum ToolOutputFailureMode
{
    FailClosed,
    PreserveInline
}

/// <summary>Bounds content list and read operations. A whole value: a run that sets it replaces the agent's limits entirely.</summary>
[SettingsValue]
[JsonConverter(typeof(SettingsJsonConverter<ContentRetrievalLimits>))]
public sealed partial record ContentRetrievalLimits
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
    /// Whether the model sees result shapes: the run's <see cref="ToolOutputSettings.ShowResultShape"/> if the run sets it, else the
    /// agent's; unset in both means on exactly when the agent uses ToolGraph.
    /// </summary>
    internal static bool ResultShapesOn(AgentConfig? agent, AgentRunConfig? run)
        => ToolOutputResolution.Resolve(agent?.ToolOutputs, run).ShowResultShape ?? agent?.ToolGraph is not null;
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
    private readonly IContentStore? _store;
    private readonly string? _sessionId;
    private readonly string? _threadId;
    private readonly string? _callId;
    private readonly string? _functionName;

    /// <summary>Outputs with no content store: <see cref="OffloadAsync"/> returns content unchanged.</summary>
    public FunctionContentOutputs() { }

    internal FunctionContentOutputs(IContentStore? store, string? sessionId, string? threadId, string? callId, string? functionName) =>
        (_store, _sessionId, _threadId, _callId, _functionName) = (store, sessionId, threadId, callId, functionName);

    /// <summary>
    /// Stores media (an image, audio, a document) so the model receives it as itself while its bytes stay out of the
    /// thread: return the reference this gives in place of the content. The thread and its journal keep only the
    /// reference; each request materializes it for the provider (a read URI, a hosted file, or the bytes), and only the
    /// newest stored media are sent (<see cref="ToolOutputSettings.MaxModelMedia"/>). With no content store or session
    /// the content is returned unchanged and travels inline, as before.
    /// </summary>
    /// <param name="content">The media to store.</param>
    /// <param name="keepNewest">
    /// How many media to keep in the requests, for a tool that makes many: each time old ones are left out, the provider reads
    /// the conversation after them anew. Null asks for nothing. The largest number asked for in a thread counts, and only
    /// where neither the agent nor the run sets <see cref="ToolOutputSettings.MaxModelMedia"/>.
    /// </param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async ValueTask<Microsoft.Extensions.AI.AIContent> OffloadAsync(
        Microsoft.Extensions.AI.DataContent content,
        int? keepNewest = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (keepNewest is <= 0) throw new ArgumentOutOfRangeException(nameof(keepNewest), keepNewest, "Must be positive.");
        if (_store is null || string.IsNullOrWhiteSpace(_sessionId) || string.IsNullOrWhiteSpace(_threadId) || content.Data.Length == 0)
            return content;
        var mediaType = content.MediaType ?? "application/octet-stream";
        var tags = new Dictionary<string, string> { ["kind"] = "tool-media", ["thread-id"] = _threadId };
        if (_callId is not null) tags["call-id"] = _callId;
        if (_functionName is not null) tags["function"] = _functionName;
        var info = await _store.WriteBytesAsync(
            ContentScope.Create(_sessionId),
            content.Data.ToArray(),
            new ContentMetadata { ContentType = mediaType, Name = content.Name, Origin = ContentSource.Agent, Tags = tags },
            new ContentWriteOptions { Mode = ContentWriteMode.Create },
            cancellationToken).ConfigureAwait(false);
        return new Middleware.StoredContentReferenceContent(info.Address, mediaType, content.Name) { KeepNewest = keepNewest };
    }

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
