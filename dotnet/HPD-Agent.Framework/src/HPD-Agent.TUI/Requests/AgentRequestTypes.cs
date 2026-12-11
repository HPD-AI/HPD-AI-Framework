using HPD.TUI.Flows;

namespace HPD.Agent.TUI;

/// <summary>How <see cref="AgentThread.ShowRequestsWith"/> shows requests.</summary>
public sealed record AgentRequestOptions
{
    /// <summary>Builds the text of the permission dialog; null shows the reason, the function, the target and the risk.</summary>
    public Func<PermissionRequestEvent, string>? PermissionTitle { get; init; }

    /// <summary>Where request dialogs are shown; null uses the dialog service's default.</summary>
    public DialogPresentation? Presentation { get; init; }
}

/// <summary>What a request handler gets besides the request.</summary>
public sealed class AgentRequestContext
{
    internal AgentRequestContext(DialogService dialogs, string requestId, ThreadKey asker, bool isRestored, DialogPresentation? presentation)
    {
        Dialogs = dialogs;
        RequestId = requestId;
        Asker = asker;
        IsRestored = isRestored;
        Presentation = presentation;
    }

    /// <summary>The dialog service to ask with.</summary>
    public DialogService Dialogs { get; }

    /// <summary>The request's id. Use it as the dialog key so the dialog closes when the request ends.</summary>
    public string RequestId { get; }

    /// <summary>The thread that raised the request; the answer goes to it.</summary>
    public ThreadKey Asker { get; }

    /// <summary>Whether the request was pending when the thread was opened or reconnected, rather than raised live.</summary>
    public bool IsRestored { get; }

    /// <summary>Where request dialogs are shown; null uses the dialog service's default.</summary>
    public DialogPresentation? Presentation { get; }

    internal bool IsMinimized { get; private set; }

    /// <summary>
    /// Keeps the request pending without an answer and lists it in <see cref="AgentRequests.Minimized"/>; return
    /// null from the handler after calling it.
    /// </summary>
    public void Minimize() => IsMinimized = true;

    /// <summary>Dialog options keyed by <see cref="RequestId"/>, so the dialog closes when the request ends.</summary>
    /// <param name="title">The dialog's navigation title.</param>
    public DialogShowOptions DialogOptions(string? title = null)
        => new() { Key = RequestId, Title = title, Presentation = Presentation };
}
