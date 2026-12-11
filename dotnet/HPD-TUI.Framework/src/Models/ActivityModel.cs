namespace HPD.TUI.Models;

public sealed class ActivityModel : TuiModel
{
    private string _label;
    private ActivityState _state = ActivityState.Running;
    private ActivitySeverity _severity = ActivitySeverity.Info;
    private double? _progress;

    public ActivityModel(string label)
    {
        _label = label ?? throw new ArgumentNullException(nameof(label));
    }

    public string Label
    {
        get => _label;
        set => Set(ref _label, value);
    }

    public ActivityState State
    {
        get => _state;
        set => Set(ref _state, value);
    }

    public ActivitySeverity Severity
    {
        get => _severity;
        set => Set(ref _severity, value);
    }

    public double? Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public bool IsIndeterminate => Progress is null && State == ActivityState.Running;

    internal ActivityModel Clone()
        => new(Label)
        {
            State = State,
            Severity = Severity,
            Progress = Progress
        };
}

public enum ActivityState
{
    Pending,
    Running,
    Completed,
    Failed,
    Cancelled
}

public enum ActivitySeverity
{
    Info,
    Success,
    Warning,
    Error
}
