namespace HPD.Agent.TUI.Threads;

/// <summary>Reads a <see cref="ThreadProjection"/> for views.</summary>
public static class ThreadSelectors
{
    /// <summary>The timeline, filtered.</summary>
    /// <param name="projection">The projection.</param>
    /// <param name="options">Which items; null for all.</param>
    public static IReadOnlyList<ThreadTimelineItem> GetTimeline(this ThreadProjection projection, ThreadTimelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        options ??= new ThreadTimelineOptions();
        return projection.Timeline
            .Where(item => options.IncludeRequests || item is not ThreadRequestItem)
            .Where(item => item is not ThreadWorkItem { Work.Status: not ThreadWorkStatus.Working } ||
                options.CompletedWork != CompletedWorkDisplay.Hidden)
            .ToArray();
    }

    /// <summary>The work groups, filtered.</summary>
    /// <param name="projection">The projection.</param>
    /// <param name="options">Which groups; null for all.</param>
    public static IReadOnlyList<ThreadWorkGroup> GetWorkGroups(this ThreadProjection projection, ThreadTimelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        options ??= new ThreadTimelineOptions();
        return projection.WorkGroups
            .Where(work => work.Status == ThreadWorkStatus.Working || options.CompletedWork != CompletedWorkDisplay.Hidden)
            .ToArray();
    }

    /// <summary>The latest transcript message.</summary>
    /// <param name="projection">The projection.</param>
    public static ThreadMessage? GetLatestMessage(this ThreadProjection projection)
        => projection.Transcript.Count > 0 ? projection.Transcript[^1] : null;

    /// <summary>The latest transcript message from the user.</summary>
    /// <param name="projection">The projection.</param>
    public static ThreadMessage? GetLastUserMessage(this ThreadProjection projection)
        => projection.Transcript.LastOrDefault(static message => message.Role == "user");

    /// <summary>The latest transcript message from the assistant.</summary>
    /// <param name="projection">The projection.</param>
    public static ThreadMessage? GetLastAssistantMessage(this ThreadProjection projection)
        => projection.Transcript.LastOrDefault(static message => message.Role == "assistant");

    /// <summary>The latest error, if any.</summary>
    /// <param name="projection">The projection.</param>
    public static ThreadErrorInfo? GetLatestError(this ThreadProjection projection)
        => projection.Errors.Count > 0 ? projection.Errors[^1] : null;

    /// <summary>Whether the thread works or waits for an answer.</summary>
    /// <param name="projection">The projection.</param>
    public static bool IsBusy(this ThreadProjection projection) => projection.Activity.IsBusy;

    internal static IReadOnlyList<ThreadErrorInfo> CollectErrors(ThreadProjection projection)
    {
        var errors = new List<ThreadErrorInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(ThreadErrorInfo error)
        {
            if (string.IsNullOrWhiteSpace(error.Message))
                return;
            if (seen.Add($"{error.Kind}:{error.Id}:{error.Message}"))
                errors.Add(error);
        }

        void AddTool(ToolCall tool)
        {
            if (tool.Status == ToolCallStatus.Failed && tool.Error is { } message)
            {
                Add(new ThreadErrorInfo($"tool:{tool.CallId}", ThreadErrorKind.Tool, message, Source: tool.Name,
                    ExecutionId: tool.ExecutionId, TurnId: tool.TurnId, ToolCallId: tool.CallId));
            }
        }

        if (projection.Execution is { Status: ThreadExecutionViewStatus.Failed, ErrorMessage: { } executionError } execution)
        {
            Add(new ThreadErrorInfo($"execution:{execution.ThreadExecutionId}", ThreadErrorKind.Execution, executionError,
                execution.ErrorType, ExecutionId: execution.ThreadExecutionId));
        }

        foreach (var work in projection.WorkGroups)
        {
            if (work is { Status: ThreadWorkStatus.Failed, Error: { } workError })
            {
                Add(new ThreadErrorInfo($"work:{work.Id}", ThreadErrorKind.Work, workError, ExecutionId: work.ExecutionId,
                    TurnId: work.TurnId));
            }
            foreach (var part in work.Parts)
            {
                if (part is ThreadToolPart tool)
                    AddTool(tool.Tool);
                else if (part is ThreadToolGroupPart group)
                {
                    foreach (var grouped in group.Group.Tools)
                        AddTool(grouped);
                }
            }
        }

        foreach (var tool in projection.ActiveTools)
            AddTool(tool);

        if (projection.Error is { } threadError)
        {
            Add(new ThreadErrorInfo("thread:error", ThreadErrorKind.Thread, threadError,
                ExecutionId: projection.CurrentExecutionId, TurnId: projection.CurrentTurnId));
        }
        return errors;
    }
}
