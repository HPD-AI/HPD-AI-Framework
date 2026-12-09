using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent.Client;

/// <summary>AOT-safe builders for the common Microsoft.Extensions.AI wire shapes.</summary>
public static class HpdAgentChatContent
{
    public static JsonElement Text(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("$type", "text");
            writer.WriteString("text", text);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    public static JsonElement UserMessage(string text) =>
        UserMessage([Text(text)]);

    public static JsonElement UserMessage(IEnumerable<JsonElement> contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WritePropertyName("contents");
            writer.WriteStartArray();
            foreach (var content in contents)
                content.WriteTo(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>Creates a stored-content AIContent reference scoped to a session.</summary>
    public static JsonElement StoredContentReference(
        string sessionId,
        string contentId,
        string version,
        string mediaType,
        string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("$type", "hpd:stored-content-reference");
            writer.WritePropertyName("address");
            writer.WriteStartObject();
            writer.WritePropertyName("scope");
            writer.WriteStartObject();
            writer.WriteString("value", sessionId);
            writer.WriteEndObject();
            writer.WriteString("contentId", contentId);
            writer.WriteString("version", version);
            writer.WriteEndObject();
            writer.WriteString("mediaType", mediaType);
            if (name is not null)
                writer.WriteString("name", name);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
}

/// <summary>The hosted answer to an agent-input submission.</summary>
public sealed class HpdAgentInputSubmissionResult
{
    /// <summary>How the runtime admitted the input.</summary>
    [JsonPropertyName("admission")]
    public HpdAgentAdmission? Admission { get; init; }

    /// <summary>For a control (<c>noExecution</c>): its result, which completes within the request.</summary>
    [JsonPropertyName("result")]
    public JsonElement? Result { get; init; }
}

/// <summary>
/// How the runtime admitted an input: <c>started</c>, <c>interrupted</c>, <c>joined</c>, <c>queued</c>,
/// <c>rejected</c>, <c>duplicate</c> or <c>noExecution</c>.
/// </summary>
public sealed class HpdAgentAdmission
{
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    /// <summary>The input's execution (<c>started</c>, <c>interrupted</c>), or the turn it joined (<c>joined</c>).</summary>
    [JsonPropertyName("threadExecutionId")]
    public string? ThreadExecutionId { get; init; }

    [JsonPropertyName("startedAt")]
    public string? StartedAt { get; init; }

    /// <summary>For <c>queued</c> and <c>rejected</c>: the execution that holds the thread.</summary>
    [JsonPropertyName("activeThreadExecutionId")]
    public string? ActiveThreadExecutionId { get; init; }

    /// <summary>For <c>interrupted</c>: the execution the input cancelled.</summary>
    [JsonPropertyName("cancelledThreadExecutionId")]
    public string? CancelledThreadExecutionId { get; init; }

    /// <summary>For <c>duplicate</c>: the client input id the session already received.</summary>
    [JsonPropertyName("clientInputId")]
    public string? ClientInputId { get; init; }

    /// <summary>Gets whether the input started an execution of its own, interrupting another or not.</summary>
    public bool IsStarted => Type is "started" or "interrupted";

    /// <summary>Gets whether the message joined the thread's running execution.</summary>
    public bool IsJoined => Type == "joined";

    /// <summary>Gets whether the input waits behind the active execution and starts after it.</summary>
    public bool IsQueued => Type == "queued";

    /// <summary>Gets whether the session already received this input, so it did nothing.</summary>
    public bool IsDuplicate => Type == "duplicate";
}
