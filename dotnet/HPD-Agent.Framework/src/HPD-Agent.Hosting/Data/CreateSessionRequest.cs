namespace HPD.Agent.Hosting.Data;

/// <summary>
/// Request to create a new session.
/// </summary>
/// <param name="SessionId">Optional custom session ID (auto-generated if not provided)</param>
/// <param name="Metadata">Optional session metadata</param>
/// <param name="Title">
/// Optional title, stored as the session's <see cref="SessionDto.TitleMetadataKey"/> metadata. Set it here or under
/// that key in <paramref name="Metadata"/>, not both.
/// </param>
public record CreateSessionRequest(
    string? SessionId = null,
    Dictionary<string, object>? Metadata = null,
    string? Title = null);
