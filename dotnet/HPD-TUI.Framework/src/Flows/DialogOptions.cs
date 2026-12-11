using HPD.TUI.Core;
using HPD.TUI.Models;

namespace HPD.TUI.Flows;

/// <summary>Where a <see cref="DialogService"/> shows a dialog.</summary>
public enum DialogPresentation
{
    /// <summary>A card centered over the app.</summary>
    Overlay,

    /// <summary>A card in the service's <see cref="InlineDialogs"/> component, wherever the app placed it.</summary>
    Inline
}

/// <summary>Settings for a <see cref="DialogService"/>.</summary>
public sealed class DialogServiceOptions
{
    /// <summary>Where dialogs are shown unless a dialog asks otherwise. Defaults to <see cref="DialogPresentation.Overlay"/>.</summary>
    public DialogPresentation Presentation { get; init; } = DialogPresentation.Overlay;

    /// <summary>Card width in columns; 0 sizes each card to its content.</summary>
    public int Width { get; init; }

    /// <summary>When set, each open dialog has a frame on this back stack; going back past it dismisses the dialog.</summary>
    public PageNavigation? Navigation { get; init; }

    /// <summary>
    /// When set, dialogs opened or closed off the UI thread are posted to this dispatcher so components and focus
    /// change only on the UI thread.
    /// </summary>
    public ITuiDispatcher? Dispatcher { get; init; }

    /// <summary>
    /// Whether <see cref="Dispatcher"/> is accepting work. While it returns false, changes run on the caller's thread
    /// (for example while the app is built before its loop starts). Null means always running.
    /// </summary>
    public Func<bool>? IsDispatcherRunning { get; init; }

    /// <summary>Called after a dialog opens, closes or changes outside of input handling.</summary>
    public Action? RequestRender { get; init; }
}

/// <summary>Settings for one dialog shown by a <see cref="DialogService"/>.</summary>
public sealed class DialogShowOptions
{
    /// <summary>Identifies the dialog for <see cref="DialogService.Close"/>; opening a second dialog with an open key throws.</summary>
    public string? Key { get; init; }

    /// <summary>The navigation frame title. Defaults to the key, then "Dialog".</summary>
    public string? Title { get; init; }

    /// <summary>Overrides the service's presentation for this dialog.</summary>
    public DialogPresentation? Presentation { get; init; }
}

/// <summary>Lets a dialog component finish its dialog.</summary>
public sealed class DialogContext<T>
{
    private readonly Action<PromptResult<T>> _complete;

    internal DialogContext(string? key, Action<PromptResult<T>> complete)
    {
        Key = key;
        _complete = complete;
    }

    /// <summary>The dialog's key, when it has one.</summary>
    public string? Key { get; }

    /// <summary>Closes the dialog with <paramref name="value"/>.</summary>
    public void Submit(T value) => _complete(PromptResult<T>.Submitted(value));

    /// <summary>Closes the dialog asking to go one step back.</summary>
    public void Back() => _complete(PromptResult<T>.Back());

    /// <summary>Closes the dialog abandoning the whole operation.</summary>
    public void Cancel() => _complete(PromptResult<T>.Canceled());
}
