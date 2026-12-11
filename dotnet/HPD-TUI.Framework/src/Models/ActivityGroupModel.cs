namespace HPD.TUI.Models;

public sealed class ActivityGroupModel : TuiModel
{
    private readonly List<ActivityModel> _activities = [];
    private string? _title;
    private bool _hideCompleted;
    private bool _autoClearCompleted;

    public string? Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    public bool HideCompleted
    {
        get => _hideCompleted;
        set => Set(ref _hideCompleted, value);
    }

    /// <summary>Removes an activity from the group as soon as it is completed.</summary>
    public bool AutoClearCompleted
    {
        get => _autoClearCompleted;
        set
        {
            if (!Set(ref _autoClearCompleted, value) || !value) return;
            ClearCompleted();
        }
    }

    public IReadOnlyList<ActivityModel> Activities => _activities;

    public ActivityGroupModel Add(ActivityModel activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        _activities.Add(activity);
        activity.Changed += OnActivityChanged;
        OnChanged();
        if (_autoClearCompleted && activity.State is ActivityState.Completed)
            ClearCompleted();
        return this;
    }

    public ActivityModel Add(string label)
    {
        var activity = new ActivityModel(label);
        Add(activity);
        return activity;
    }

    public void ClearCompleted()
    {
        var removed = false;
        for (var index = _activities.Count - 1; index >= 0; index--)
        {
            if (_activities[index].State is not ActivityState.Completed) continue;
            _activities[index].Changed -= OnActivityChanged;
            _activities.RemoveAt(index);
            removed = true;
        }
        if (removed) OnChanged();
    }

    /// <summary>The activities to show: all of them, or those not completed when <see cref="HideCompleted"/> is set.</summary>
    public IReadOnlyList<ActivityModel> GetVisibleActivities()
    {
        if (!_hideCompleted)
            return _activities;

        var visible = new List<ActivityModel>();
        foreach (var activity in _activities)
        {
            if (activity.State != ActivityState.Completed)
                visible.Add(activity);
        }

        return visible;
    }

    private void OnActivityChanged(ModelChange change)
    {
        OnChanged(change);
        if (_autoClearCompleted) ClearCompleted();
    }

    internal ActivityGroupCheckpoint CaptureCheckpoint()
        => new(
            Title,
            HideCompleted,
            AutoClearCompleted,
            _activities.Select(static activity => activity.Clone()).ToArray());

    internal void RestoreCheckpoint(ActivityGroupCheckpoint checkpoint)
    {
        foreach (var activity in _activities)
            activity.Changed -= OnActivityChanged;
        _activities.Clear();
        _title = checkpoint.Title;
        _hideCompleted = checkpoint.HideCompleted;
        _autoClearCompleted = checkpoint.AutoClearCompleted;
        foreach (var activity in checkpoint.Activities)
        {
            var copy = activity.Clone();
            copy.Changed += OnActivityChanged;
            _activities.Add(copy);
        }
        OnChanged();
    }
}

internal sealed record ActivityGroupCheckpoint(
    string? Title,
    bool HideCompleted,
    bool AutoClearCompleted,
    IReadOnlyList<ActivityModel> Activities);
