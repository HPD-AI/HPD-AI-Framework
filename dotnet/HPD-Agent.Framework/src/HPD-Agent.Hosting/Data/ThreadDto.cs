namespace HPD.Agent.Hosting.Data;

/// <summary>
/// Data transfer object for Thread metadata.
/// Represents a conversation path within a session.
/// </summary>
/// <param name="Id">Unique identifier for this thread</param>
/// <param name="SessionId">Parent session ID</param>
/// <param name="Name">Display name for this thread</param>
/// <param name="Description">Optional user-friendly description</param>
/// <param name="ForkedFrom">Source thread ID if this was forked (null for original threads)</param>
/// <param name="ForkedAtMessageId">Message id where fork occurred (null for original threads)</param>
/// <param name="ForkedAtMessageIndex">Resolved message index where fork occurred (diagnostic; null for original threads)</param>
/// <param name="CreatedAt">When this thread was created</param>
/// <param name="LastActivity">Last time this thread was updated</param>
/// <param name="MessageCount">Number of messages in this thread</param>
/// <param name="Tags">Optional tags for categorizing threads</param>
/// <param name="Metadata">Arbitrary thread-level metadata (optional)</param>
/// <param name="ParentSessionId">Session of the thread that created this thread, when one did</param>
/// <param name="ParentThreadId">The thread that created this thread, when one did</param>
/// <param name="Ancestors">Full ancestry chain for multi-level fork tracking</param>
/// <param name="TotalForks">Count of direct child threads</param>
public record ThreadDto(
    string Id,
    string SessionId,
    string Name,
    string? Description,
    string? ForkedFrom,
    string? ForkedAtMessageId,
    int? ForkedAtMessageIndex,
    DateTime CreatedAt,
    DateTime LastActivity,
    int MessageCount,
    List<string>? Tags,
    Dictionary<string, string>? Ancestors,
    int TotalForks,
    Dictionary<string, object>? Metadata = null,
    string? ParentSessionId = null,
    string? ParentThreadId = null);

/// <summary>
/// Session-level thread graph for branch navigation.
/// </summary>
/// <param name="Threads">All thread metadata in the session.</param>
/// <param name="ForkGroups">Fork-point groups derived from thread lineage.</param>
public record ThreadGraphDto(
    IReadOnlyList<ThreadDto> Threads,
    IReadOnlyList<ThreadForkGroupDto> ForkGroups);

/// <summary>Registry-backed durable subagent summary scoped to one parent thread.</summary>
public sealed record SubAgentDto(
    string LocalId,
    string Role,
    string AgentId,
    string SessionId,
    string ThreadId,
    string? Status,
    int MessageCount,
    string? ProviderKey,
    string? ModelName);

/// <summary>
/// A set of branch choices that diverge from the same semantic fork point.
/// </summary>
/// <param name="Id">Stable graph-local id for this fork group.</param>
/// <param name="SourceThreadId">Canonical visible thread that owns the shared context.</param>
/// <param name="ForkedAtMessageId">Last shared message id before divergence.</param>
/// <param name="ForkedAtMessageIndex">Resolved index of the last shared message.</param>
/// <param name="ChoiceMessageIndex">Transcript message index where users choose between this group's branches.</param>
/// <param name="Members">Source thread followed by forks in stable display order.</param>
public record ThreadForkGroupDto(
    string Id,
    string SourceThreadId,
    string? ForkedAtMessageId,
    int? ForkedAtMessageIndex,
    int ChoiceMessageIndex,
    IReadOnlyList<ThreadForkGroupMemberDto> Members);

/// <summary>
/// Lightweight member metadata for branch navigation UI.
/// </summary>
/// <param name="ThreadId">Thread id to select when this member is chosen.</param>
/// <param name="Name">Display name for this thread.</param>
/// <param name="Index">Position within this fork group.</param>
/// <param name="IsSource">True when this member is the source thread.</param>
/// <param name="ChoiceMessageId">Message row in this member where the branch control belongs.</param>
/// <param name="ChoiceMessageIndex">Transcript index in this member where the branch control belongs.</param>
/// <param name="MessageCount">Number of messages in the thread.</param>
/// <param name="CreatedAt">When this thread was created.</param>
/// <param name="LastActivity">Last time this thread was updated.</param>
public record ThreadForkGroupMemberDto(
    string ThreadId,
    string Name,
    int Index,
    bool IsSource,
    string? ChoiceMessageId,
    int? ChoiceMessageIndex,
    int MessageCount,
    DateTime CreatedAt,
    DateTime LastActivity);
