namespace HPD.TUI.Models;

/// <summary>What a model change affects in the views that show it.</summary>
public enum ModelChange
{
    /// <summary>Only what is drawn changed; sizes are unchanged.</summary>
    Paint,

    /// <summary>Sizes or structure may have changed; views measure again.</summary>
    Layout
}

/// <summary>
/// Base for models that views show. A model raises <see cref="Changed"/> when a public setter or mutator changes it,
/// and views that show it redraw: app code changes the model, not the view.
/// </summary>
/// <remarks>
/// Change a model on the application's dispatcher, like a component. A view observing the model invalidates itself
/// from <see cref="Changed"/>, and that throws off the dispatcher. A view that is not attached does not listen;
/// it compares <see cref="Version"/> when it is attached again.
/// </remarks>
public abstract class TuiModel
{
    private ulong _version = 1;

    /// <summary>Raised after the model changed.</summary>
    public event Action<ModelChange>? Changed;

    /// <summary>Advances on every change; a view that missed changes while detached compares it.</summary>
    public ulong Version => _version;

    /// <summary>
    /// Reports a change made in place that the model cannot see, such as a row object mutated after it was added,
    /// or children added to a tree node.
    /// </summary>
    public void NotifyChanged(ModelChange change = ModelChange.Layout) => OnChanged(change);

    /// <summary>Sets a field and reports a change when the value differs.</summary>
    protected bool Set<T>(ref T field, T value, ModelChange change = ModelChange.Layout)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnChanged(change);
        return true;
    }

    /// <summary>Advances <see cref="Version"/> and raises <see cref="Changed"/>.</summary>
    protected void OnChanged(ModelChange change = ModelChange.Layout)
    {
        _version = _version == ulong.MaxValue ? 1 : _version + 1;
        Changed?.Invoke(change);
    }
}
