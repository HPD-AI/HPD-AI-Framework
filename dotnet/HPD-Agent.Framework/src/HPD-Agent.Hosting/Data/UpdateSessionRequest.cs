namespace HPD.Agent.Hosting.Data;

/// <summary>
/// Request to update a session (PATCH semantics): what it leaves out is unchanged.
/// </summary>
/// <param name="Metadata">
/// Metadata fields to update. Provided keys are added or overwritten; unmentioned keys are preserved. Set a key to
/// null to remove it. Null changes no metadata.
/// </param>
/// <param name="Title">
/// The session's new title, stored as its <see cref="SessionDto.TitleMetadataKey"/> metadata; an empty title removes
/// it. Null leaves the title unchanged. Set the title here or under that key in <paramref name="Metadata"/>, not both.
/// </param>
public record UpdateSessionRequest(
    Dictionary<string, object?>? Metadata = null,
    string? Title = null);
