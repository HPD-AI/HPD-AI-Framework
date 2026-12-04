using HPD.Agent;
using HPD.Agent.ToolHarness.Coding.Debugging;
using HPD.Events;
using HPD.Agent.Serialization;

namespace HPDOS.ToolHarnesses.Middleware;

public interface IDebugLifecycleEventPublisher
{
    ValueTask PublishAsync(AgentEvent @event, bool durable, CancellationToken cancellationToken = default);
}

/// <summary>
/// Every debugger event across the debug families. Match on this when all debugger activity matters.
/// </summary>
public interface IDebugEvent
{
    string EventId { get; }
    string DebugTreeId { get; }
    string DebugSessionId { get; }
    string AdapterId { get; }
    string? ToolCallId { get; }
}

/// <summary>Family of debug session events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("debug-session")]
public abstract record AgentDebugSessionEvent : AgentEvent, IDebugEvent
{
    public override EventKind Kind { get; init; } = EventKind.Lifecycle;
    public required string DebugTreeId { get; init; }
    public required string DebugSessionId { get; init; }
    public required string AdapterId { get; init; }
    /// <summary>
    /// Model-facing tool call that causally originated this semantic fact, when one exists.
    /// Tree-owned background events retain the originating start call.
    /// </summary>
    public string? ToolCallId { get; init; }
}

[DurableEvent]
[EventType("DEBUG_TREE_STARTED")]
public sealed record DebugTreeStartedEvent : AgentDebugSessionEvent
{
    public required string EnvironmentId { get; init; }
    public required DebugSemanticStartKind SemanticStartKind { get; init; }
    public required DebugAdapterStartMethod AdapterStartMethod { get; init; }
    public required string ExecutionPlannerId { get; init; }
}

/// <summary>Durable evidence that an inert semantic execution plan was selected.</summary>
[DurableEvent]
[EventType("DEBUG_EXECUTION_PLANNED")]
public sealed record DebugExecutionPlannedEvent : AgentDebugSessionEvent
{
    public required DebugSemanticStartKind SemanticStartKind { get; init; }
    public required DebugAdapterStartMethod AdapterStartMethod { get; init; }
    public required string ExecutionPlannerId { get; init; }
}

/// <summary>Durable evidence that tree-scoped activation has begun.</summary>
[DurableEvent]
[EventType("DEBUG_EXECUTION_ACTIVATING")]
public sealed record DebugExecutionActivatingEvent : AgentDebugSessionEvent
{
    public required DebugSemanticStartKind SemanticStartKind { get; init; }
    public required DebugAdapterStartMethod AdapterStartMethod { get; init; }
    public required string ExecutionPlannerId { get; init; }
}

/// <summary>Durable evidence that an HPD-owned prerequisite host started.</summary>
[DurableEvent]
[EventType("DEBUG_HOST_PROCESS_STARTED")]
public sealed record DebugHostProcessStartedEvent : AgentDebugSessionEvent
{
    public required string SafeProcessRole { get; init; }
}

/// <summary>Durable evidence that a hosted debuggee reported trusted readiness.</summary>
[DurableEvent]
[EventType("DEBUG_HOST_READY")]
public sealed record DebugHostReadyEvent : AgentDebugSessionEvent
{
    public required string SafeProcessRole { get; init; }
}

/// <summary>Durable evidence that an owned host exited before or after readiness.</summary>
[DurableEvent]
[EventType("DEBUG_HOST_PROCESS_EXITED")]
public sealed record DebugHostProcessExitedEvent : AgentDebugSessionEvent
{
    public required string SafeProcessRole { get; init; }
    public int? ExitCode { get; init; }
}

/// <summary>Durable classified failure from tree-scoped execution activation.</summary>
[DurableEvent]
[EventType("DEBUG_EXECUTION_ACTIVATION_FAILED")]
public sealed record DebugExecutionActivationFailedEvent : AgentDebugSessionEvent
{
    public DebugExecutionActivationFailedEvent() => CanInterrupt = false;
    public required string ExecutionPlannerId { get; init; }
    public required string SafeReasonCode { get; init; }
}

/// <summary>Durable safe diagnostic for a failed owned-resource cleanup.</summary>
[DurableEvent]
[EventType("DEBUG_OWNED_RESOURCE_CLEANUP_FAILED")]
public sealed record DebugOwnedResourceCleanupFailedEvent : AgentDebugSessionEvent
{
    public DebugOwnedResourceCleanupFailedEvent() => CanInterrupt = false;
    public required string SafeResourceKind { get; init; }
    public required string SafeResourceIdentity { get; init; }
}

/// <summary>Durable evidence that bounded terminal-tree state was retained.</summary>
[DurableEvent]
[EventType("DEBUG_TERMINAL_RECORD_RETAINED")]
public sealed record DebugTerminalRecordRetainedEvent : AgentDebugSessionEvent
{
    public DebugTerminalRecordRetainedEvent() => CanInterrupt = false;
    public required string FinalStatus { get; init; }
}

/// <summary>Durable evidence that a bounded terminal record was evicted.</summary>
[DurableEvent]
[EventType("DEBUG_TERMINAL_RECORD_EVICTED")]
public sealed record DebugTerminalRecordEvictedEvent : AgentDebugSessionEvent
{
    public DebugTerminalRecordEvictedEvent() => CanInterrupt = false;
    public required string SafeReasonCode { get; init; }
}

[DurableEvent]
[EventType("DEBUG_SESSION_STATE_CHANGED")]
public sealed record DebugSessionStateChangedEvent : AgentDebugSessionEvent
{
    public required string Status { get; init; }
    public int? AdapterThreadId { get; init; }
    public string? Reason { get; init; }
    public long? SuspensionEpoch { get; init; }
}

[DurableEvent]
[EventType("DEBUG_SESSION_EXITED")]
public sealed record DebugSessionExitedEvent : AgentDebugSessionEvent
{
    public DebugSessionExitedEvent() => CanInterrupt = false;
    public required int ExitCode { get; init; }
}

[DurableEvent]
[EventType("DEBUG_SESSION_TERMINATED")]
public sealed record DebugSessionTerminatedEvent : AgentDebugSessionEvent
{
    public DebugSessionTerminatedEvent() => CanInterrupt = false;
    public bool RestartRequested { get; init; }
}

[DurableEvent]
[EventType("DEBUG_TREE_FAULTED")]
public sealed record DebugTreeFaultedEvent : AgentDebugSessionEvent
{
    public DebugTreeFaultedEvent() => CanInterrupt = false;
    public required string SafeReasonCode { get; init; }
}

[DurableEvent]
[EventType("DEBUG_SESSION_FAILED")]
public sealed record DebugSessionFailedEvent : AgentDebugSessionEvent
{
    public DebugSessionFailedEvent() => CanInterrupt = false;
    public required string SafeReasonCode { get; init; }
}

[DurableEvent]
[EventType("DEBUG_TREE_TERMINATED")]
public sealed record DebugTreeTerminatedEvent : AgentDebugSessionEvent
{
    public DebugTreeTerminatedEvent() => CanInterrupt = false;
    public required string SafeReasonCode { get; init; }
}

[DurableEvent]
[EventType("DEBUG_TREE_COMPLETED")]
public sealed record DebugTreeCompletedEvent : AgentDebugSessionEvent
{
    public DebugTreeCompletedEvent() => CanInterrupt = false;
    public required string FinalStatus { get; init; }
    public int? ExitCode { get; init; }
    public required long DurationMilliseconds { get; init; }
    public required int SessionCount { get; init; }
    public required int ChildSessionCount { get; init; }
    public required DebugBreakpointCounts Breakpoints { get; init; }
    public required int BreakpointStopCount { get; init; }
    public required long RetainedOutputBytes { get; init; }
    public required long DroppedOutputRecords { get; init; }
    public required long DroppedOutputBytes { get; init; }
    public required long ProjectionFailures { get; init; }
    public string? SafeReasonCode { get; init; }
}

[DurableEvent]
[EventType("DEBUG_RESTART_TRANSITION")]
public sealed record DebugRestartTransitionEvent : AgentDebugSessionEvent
{
    public required bool InPlace { get; init; }
}

[DurableEvent]
[EventType("DEBUG_CHILD_SESSION_STARTED")]
public sealed record DebugChildSessionStartedEvent : AgentDebugSessionEvent
{
    public required string ParentDebugSessionId { get; init; }
    public required DebugAdapterStartMethod AdapterStartMethod { get; init; }
    public string? OutputPresentation { get; init; }
}

[DurableEvent]
[EventType("DEBUG_BREAKPOINT_CHANGED")]
public sealed record DebugBreakpointChangedEvent : AgentDebugSessionEvent
{
    public required string ClientBreakpointId { get; init; }
    public required DebugBreakpointKind BreakpointKind { get; init; }
    public required DebugBreakpointChangeKind Change { get; init; }
    public required bool Acknowledged { get; init; }
    public required bool Verified { get; init; }
    public string? SafeMessage { get; init; }
    public string? DisplayPath { get; init; }
    public long? ResolvedLine { get; init; }
    public long? ResolvedColumn { get; init; }
    public string? InstructionReferenceToken { get; init; }
}

/// <summary>
/// Durable semantic evidence that one model-facing operation committed a
/// breakpoint selection.
/// </summary>
[DurableEvent]
[EventType("DEBUG_BREAKPOINT_SELECTION_APPLIED")]
public sealed record DebugBreakpointSelectionAppliedEvent : AgentDebugSessionEvent
{
    public new required string ToolCallId { get; init; }
    public required string Action { get; init; }
    public required DebugBreakpointKind BreakpointKind { get; init; }
    public required IReadOnlyList<DebugBreakpointSelectionEventItem> Before { get; init; }
    public required IReadOnlyList<DebugBreakpointSelectionEventItem> After { get; init; }
    public required IReadOnlyList<DebugBreakpointSelectionDelta> Changes { get; init; }
    public required DebugBreakpointCounts Counts { get; init; }
    public IReadOnlyList<DebugSourcePreview> SourcePreviews { get; init; } = [];
    public required bool DetailsTruncated { get; init; }
    public string? TruncationReason { get; init; }
}

/// <summary>A bounded, adapter-safe breakpoint selection item.</summary>
public sealed record DebugBreakpointSelectionEventItem
{
    public required string ClientBreakpointId { get; init; }
    public required DebugBreakpointKind Kind { get; init; }
    public string? DisplayPath { get; init; }
    public long? RequestedLine { get; init; }
    public long? RequestedColumn { get; init; }
    public long? ResolvedLine { get; init; }
    public long? ResolvedColumn { get; init; }
    public string? SafeDisplayName { get; init; }
    public string? Condition { get; init; }
    public string? HitCondition { get; init; }
    public string? LogMessage { get; init; }
    public required bool Acknowledged { get; init; }
    public required bool Verified { get; init; }
    public string? SafeMessage { get; init; }
}

/// <summary>One stable breakpoint identity transition.</summary>
public sealed record DebugBreakpointSelectionDelta(
    string ClientBreakpointId,
    DebugBreakpointSelectionDeltaKind Kind);

/// <summary>Describes how one stable breakpoint selection changed.</summary>
public enum DebugBreakpointSelectionDeltaKind
{
    /// <summary>The breakpoint was absent before the committed mutation.</summary>
    Added,
    /// <summary>The breakpoint was absent after the committed mutation.</summary>
    Removed,
    /// <summary>The breakpoint identity remained but its semantic presentation changed.</summary>
    Updated,
    /// <summary>The breakpoint identity and semantic presentation were retained.</summary>
    Unchanged
}

/// <summary>Trusted bounded source text captured for presentation and replay.</summary>
public sealed record DebugSourcePreview
{
    public required string DisplayPath { get; init; }
    public string? Language { get; init; }
    public string? ContentHash { get; init; }
    public string? SourceVersion { get; init; }
    public required IReadOnlyList<DebugSourcePreviewHunk> Hunks { get; init; }
    public required bool Truncated { get; init; }
    public string? UnavailableReason { get; init; }
}

/// <summary>A contiguous, one-based range of bounded source-preview lines.</summary>
public sealed record DebugSourcePreviewHunk(
    int StartLine,
    IReadOnlyList<string> Lines);

[DurableEvent]
[EventType("DEBUG_SESSION_STOPPED")]
public sealed record DebugSessionStoppedEvent : AgentDebugSessionEvent
{
    public int? AdapterThreadId { get; init; }
    public required string Reason { get; init; }
    public string? Description { get; init; }
    public long? SuspensionEpoch { get; init; }
}

/// <summary>Bounded semantic projection of the one primary stop for a suspension.</summary>
[DurableEvent]
[EventType("DEBUG_PRIMARY_STOP_AVAILABLE")]
public sealed record DebugPrimaryStopAvailableEvent : AgentDebugSessionEvent
{
    public required int AdapterThreadId { get; init; }
    public required long SuspensionEpoch { get; init; }
    public required string Reason { get; init; }
    public string? Description { get; init; }
    public string? FrameName { get; init; }
    public string? DisplayPath { get; init; }
    public long? Line { get; init; }
    public long? Column { get; init; }
    public DebugSourcePreview? SourcePreview { get; init; }
    public required bool InspectionSucceeded { get; init; }
    public string? SafeFailureCode { get; init; }
    public IReadOnlyList<string> HitBreakpointClientIds { get; init; } = [];
    public required bool HitBreakpointIdentityUnknown { get; init; }
}

[DurableEvent]
[EventType("DEBUG_SESSION_CONTINUED")]
public sealed record DebugSessionContinuedEvent : AgentDebugSessionEvent
{
    public required int AdapterThreadId { get; init; }
    public bool AllThreadsContinued { get; init; }
}

/// <summary>One successfully applied model-facing execution command.</summary>
[DurableEvent]
[EventType("DEBUG_EXECUTION_COMMAND_APPLIED")]
public sealed record DebugExecutionCommandAppliedEvent : AgentDebugSessionEvent
{
    public required DebugExecutionCommand Command { get; init; }
    public int? AdapterThreadId { get; init; }
}

public enum DebugExecutionCommand
{
    Continue,
    Pause,
    StepOver,
    StepIn,
    StepOut,
    StepBack,
    ReverseContinue,
    RestartFrame,
    Goto,
    TerminateThreads
}

/// <summary>One successfully applied model-facing mutation of debuggee state.</summary>
[DurableEvent]
[EventType("DEBUG_STATE_MUTATION_APPLIED")]
public sealed record DebugStateMutationAppliedEvent : AgentDebugSessionEvent
{
    public required DebugStateMutationKind MutationKind { get; init; }
    public string? SafeTargetName { get; init; }
    public string? SafeNewValue { get; init; }
    public long? ByteCount { get; init; }
}

public enum DebugStateMutationKind
{
    Variable,
    Expression,
    Memory
}

/// <summary>Family of debugger state events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("debug-state")]
public abstract record AgentDebugStateEvent : AgentEvent, IDebugEvent
{
    public override EventKind Kind { get; init; } = EventKind.Diagnostic;
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
    public required string DebugTreeId { get; init; }
    public required string DebugSessionId { get; init; }
    public required string AdapterId { get; init; }
    /// <summary>
    /// Model-facing tool call that causally originated this semantic fact, when one exists.
    /// Tree-owned background events retain the originating start call.
    /// </summary>
    public string? ToolCallId { get; init; }
}

[DurableEvent]
[EventType("DEBUG_PROCESS_CHANGED")]
public sealed record DebugProcessChangedEvent : AgentDebugStateEvent
{
    public required string Name { get; init; }
    public int? SystemProcessId { get; init; }
    public bool? IsLocalProcess { get; init; }
    public string? StartMethod { get; init; }
}

[DurableEvent]
[EventType("DEBUG_THREAD_CHANGED")]
public sealed record DebugThreadChangedEvent : AgentDebugStateEvent
{
    public required string Reason { get; init; }
    public required int AdapterThreadId { get; init; }
}

[DurableEvent]
[EventType("DEBUG_MODULE_CHANGED")]
public sealed record DebugModuleChangedEvent : AgentDebugStateEvent
{
    public required string Reason { get; init; }
    public required string OpaqueModuleId { get; init; }
    public required string Name { get; init; }
    public string? Path { get; init; }
}

[DurableEvent]
[EventType("DEBUG_LOADED_SOURCE_CHANGED")]
public sealed record DebugLoadedSourceChangedEvent : AgentDebugStateEvent
{
    public required string Reason { get; init; }
    public string? Name { get; init; }
    public string? Path { get; init; }
    public int? SourceReference { get; init; }
}

[DurableEvent]
[EventType("DEBUG_CAPABILITIES_CHANGED")]
public sealed record DebugCapabilitiesChangedEvent : AgentDebugStateEvent
{
    public required IReadOnlyList<string> Enabled { get; init; }
    public required IReadOnlyList<string> Disabled { get; init; }
}

[DurableEvent]
[EventType("DEBUG_STATE_INVALIDATED")]
public sealed record DebugStateInvalidatedEvent : AgentDebugStateEvent
{
    public required IReadOnlyList<string> Areas { get; init; }
    public int? AdapterThreadId { get; init; }
    public int? StackFrameId { get; init; }
}

[DurableEvent]
[EventType("DEBUG_MEMORY_CHANGED")]
public sealed record DebugMemoryChangedEvent : AgentDebugStateEvent
{
    public required string MemoryReferenceToken { get; init; }
    public required long Offset { get; init; }
    public required long Count { get; init; }
    public int InvalidatedRanges { get; init; }
}

[DurableEvent]
[EventType("DEBUG_OUTPUT_AVAILABLE")]
public sealed record DebugOutputAvailableEvent : AgentDebugStateEvent
{
    public override EventKind Kind { get; init; } = EventKind.Content;
    public required long FirstSequence { get; init; }
    public required long LastSequence { get; init; }
    public required string Category { get; init; }
    public string? InlineText { get; init; }
    public string? ContentScope { get; init; }
    public string? ContentId { get; init; }
    public string? ContentVersion { get; init; }
    public long DroppedRecords { get; init; }
    public long DroppedBytes { get; init; }
}

/// <summary>Family of debugger progress events. Subscribe to it to receive every member.</summary>
[HPD.Agent.Serialization.EventFamily("debug-progress")]
public abstract record AgentDebugProgressEvent : AgentEvent, IDebugEvent
{
    public override EventKind Kind { get; init; } = EventKind.Diagnostic;
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
    public required string ProgressId { get; init; }
    public string? Message { get; init; }
    public double? Percentage { get; init; }
    public required string DebugTreeId { get; init; }
    public required string DebugSessionId { get; init; }
    public required string AdapterId { get; init; }
    /// <summary>
    /// Model-facing tool call that causally originated this semantic fact, when one exists.
    /// Tree-owned background events retain the originating start call.
    /// </summary>
    public string? ToolCallId { get; init; }
}

[DurableEvent]
[EventType("DEBUG_PROGRESS_STARTED")]
public sealed record DebugProgressStartedEvent : AgentDebugProgressEvent
{
    public required string Title { get; init; }
    public bool Cancellable { get; init; }
}

[DurableEvent]
[EventType("DEBUG_PROGRESS_UPDATED")]
public sealed record DebugProgressUpdatedEvent : AgentDebugProgressEvent;

[DurableEvent]
[EventType("DEBUG_PROGRESS_COMPLETED")]
public sealed record DebugProgressCompletedEvent : AgentDebugProgressEvent;
