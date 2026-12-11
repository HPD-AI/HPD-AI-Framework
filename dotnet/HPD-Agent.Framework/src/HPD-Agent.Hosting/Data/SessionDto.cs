using System.Text.Json;

namespace HPD.Agent.Hosting.Data;

/// <summary>
/// Data transfer object for Session metadata.
/// Transport-agnostic representation used by all hosting platforms.
/// </summary>
/// <param name="Id">Unique identifier for this session</param>
/// <param name="CreatedAt">When this session was created</param>
/// <param name="LastActivity">Last time any thread in this session was updated</param>
/// <param name="Metadata">Session-level metadata (optional)</param>
/// <param name="FirstThreadId">
/// The thread the session was created with, where a run that names no thread goes. It never changes; once that thread
/// is deleted, name the thread. Null for a session stored without one.
/// </param>
public record SessionDto(
    string Id,
    DateTime CreatedAt,
    DateTime LastActivity,
    Dictionary<string, object>? Metadata,
    string? FirstThreadId = null)
{
    /// <summary>The metadata key that holds a session's title.</summary>
    public const string TitleMetadataKey = "title";

    /// <summary>
    /// The session's title, or null when it has none. It is the <see cref="TitleMetadataKey"/> metadata value; set it
    /// with <see cref="CreateSessionRequest.Title"/> or <see cref="UpdateSessionRequest.Title"/>.
    /// </summary>
    public string? Title => Metadata is not null && Metadata.TryGetValue(TitleMetadataKey, out var value)
        ? value switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        }
        : null;
}
