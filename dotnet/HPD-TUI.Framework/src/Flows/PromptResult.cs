namespace HPD.TUI.Flows;

public readonly record struct PromptResult<T>(PromptResultStatus Status, T? Value, string? Error = null)
{
    public bool IsSubmitted => Status == PromptResultStatus.Submitted;

    public bool IsCanceled => Status == PromptResultStatus.Canceled;

    /// <summary>Whether the user asked to go one step back.</summary>
    public bool IsBack => Status == PromptResultStatus.Back;

    /// <summary>Whether the dialog was closed from outside, for example by Escape or by navigating away.</summary>
    public bool IsDismissed => Status == PromptResultStatus.Dismissed;

    public static PromptResult<T> Submitted(T value) => new(PromptResultStatus.Submitted, value);

    public static PromptResult<T> Canceled() => new(PromptResultStatus.Canceled, default);

    public static PromptResult<T> Failed(string error) => new(PromptResultStatus.Failed, default, error);

    /// <summary>A result asking to go one step back.</summary>
    public static PromptResult<T> Back() => new(PromptResultStatus.Back, default);

    /// <summary>A result for a dialog closed from outside.</summary>
    public static PromptResult<T> Dismissed() => new(PromptResultStatus.Dismissed, default);

    /// <summary>
    /// What a multi-step flow does next: submitted moves on, back and dismissed go one step back, canceled and failed
    /// abandon the flow.
    /// </summary>
    public FlowStep ToStep() => Status switch
    {
        PromptResultStatus.Submitted => FlowStep.Next,
        PromptResultStatus.Back or PromptResultStatus.Dismissed => FlowStep.Back,
        _ => FlowStep.Cancel
    };
}

public enum PromptResultStatus
{
    /// <summary>A value was submitted.</summary>
    Submitted,

    /// <summary>The whole operation was abandoned.</summary>
    Canceled,

    /// <summary>The prompt failed.</summary>
    Failed,

    /// <summary>The user asked to go one step back.</summary>
    Back,

    /// <summary>The dialog was closed from outside: Escape handled by the host, a close call, or navigation.</summary>
    Dismissed
}
