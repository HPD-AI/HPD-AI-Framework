using HPD.Agent;
using HPD.Events;
using HPD.Agent.Serialization;

namespace HPDOS.ToolHarnesses.Middleware;

[HPD.Agent.Serialization.EventFamily("language-server")]
public abstract record AgentLanguageServerEvent : AgentEvent
{
    public override EventKind Kind { get; init; } = EventKind.Diagnostic;
    public required string Path { get; init; }
    public required string Uri { get; init; }
}

/// <summary>Authoritative snapshot of language-server processes observed by the current runtime.</summary>
[DurableEvent]
[EventType("LANGUAGE_SERVER_STATUS_SNAPSHOT")]
public sealed record LanguageServerStatusSnapshotEvent : AgentEvent
{
    public override EventKind Kind { get; init; } = EventKind.Diagnostic;
    public IReadOnlyList<LanguageServerStatusSnapshot> Servers { get; init; } = [];
}

/// <summary>Serializable status of one activated language server.</summary>
public sealed record LanguageServerStatusSnapshot
{
    public required string ServerId { get; init; }
    public required string Root { get; init; }
    public required LanguageServerStatusKind Status { get; init; }
    public string? Message { get; init; }
}

[DurableEvent]
[EventType("LANGUAGE_SERVER_DOCUMENT_OPENED")]
public sealed record LanguageServerDocumentOpenedEvent : AgentLanguageServerEvent
{
    public required string LanguageId { get; init; }
    public int DocumentVersion { get; init; }
}

[DurableEvent]
[EventType("LANGUAGE_SERVER_DOCUMENT_CHANGED")]
public sealed record LanguageServerDocumentChangedEvent : AgentLanguageServerEvent
{
    public required string LanguageId { get; init; }
    public int DocumentVersion { get; init; }
}

[DurableEvent]
[EventType("LANGUAGE_SERVER_DOCUMENT_CLOSED")]
public sealed record LanguageServerDocumentClosedEvent : AgentLanguageServerEvent;

[DurableEvent]
[EventType("LANGUAGE_SERVER_DOCUMENT_SAVED")]
public sealed record LanguageServerDocumentSavedEvent : AgentLanguageServerEvent;

[DurableEvent]
[EventType("LANGUAGE_SERVER_WATCHED_FILE_CHANGED")]
public sealed record LanguageServerWatchedFileChangedEvent : AgentLanguageServerEvent
{
    public required LanguageServerWatchedFileChangeKind ChangeKind { get; init; }
}

[DurableEvent]
[EventType("LANGUAGE_SERVER_DIAGNOSTICS_RECEIVED")]
public sealed record LanguageServerDiagnosticsReceivedEvent : AgentLanguageServerEvent
{
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public int InformationCount { get; init; }
    public int HintCount { get; init; }
    public int DiagnosticSetCount { get; init; }
    public IReadOnlyList<LanguageServerDiagnosticSummary> Diagnostics { get; init; } = [];
    public bool DiagnosticsTruncated { get; init; }
}

public sealed record LanguageServerDiagnosticSummary
{
    public required string Path { get; init; }
    public required string ServerId { get; init; }
    public required LanguageServerDiagnosticSource Source { get; init; }
    public required LanguageServerDiagnosticSeverity Severity { get; init; }
    public int Line { get; init; }
    public int Character { get; init; }
    public string? Code { get; init; }
    public required string Message { get; init; }
}
