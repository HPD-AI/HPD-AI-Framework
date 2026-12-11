namespace HPD.TUI.Models;

/// <summary>
/// A back stack of pages and dialogs above a home screen. The app decides what home and each page show; this model
/// only tracks where the user is and closes dialogs when they are left.
/// </summary>
public sealed class PageNavigation : TuiModel
{
    private readonly List<NavigationFrame> _frames = [NavigationFrame.Home()];

    /// <summary>The page shown, or null at home. Dialogs above a page do not change it.</summary>
    public string? ActivePageId
    {
        get
        {
            for (var i = _frames.Count - 1; i >= 0; i--)
            {
                if (_frames[i].Kind == NavigationFrameKind.Page)
                    return _frames[i].PageId;
            }

            return null;
        }
    }

    /// <summary>Whether no page is shown.</summary>
    public bool IsHome => ActivePageId is null;

    public bool CanGoBack => _frames.Count > 1;

    public NavigationFrame ActiveFrame => _frames[^1];

    /// <summary>Every frame, home first.</summary>
    public IReadOnlyList<NavigationFrame> Frames => _frames;

    /// <summary>Leaves every page and dialog, closing the dialogs.</summary>
    public void Home()
    {
        if (_frames.Count == 1) return;
        while (_frames.Count > 1)
        {
            var frame = _frames[^1];
            _frames.RemoveAt(_frames.Count - 1);
            frame.Close?.Invoke();
        }

        OnChanged();
    }

    /// <summary>Shows <paramref name="pageId"/> above the current frame; nothing when it is already shown.</summary>
    public void GoTo(string pageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pageId);
        if (ActiveFrame.Kind == NavigationFrameKind.Page &&
            string.Equals(ActiveFrame.PageId, pageId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _frames.Add(NavigationFrame.Page(pageId));
        OnChanged();
    }

    /// <summary>Records a dialog; <paramref name="close"/> runs when the user goes back past it. Returns its frame id.</summary>
    public string PushDialog(string title, Action close)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(close);

        var id = $"dialog-{Guid.NewGuid():N}";
        _frames.Add(NavigationFrame.Dialog(id, title, close));
        OnChanged();
        return id;
    }

    /// <summary>Removes a dialog that closed by itself, without running its close action.</summary>
    public bool RemoveDialog(string frameId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(frameId);
        for (var i = _frames.Count - 1; i >= 1; i--)
        {
            if (_frames[i].Kind == NavigationFrameKind.Dialog &&
                StringComparer.Ordinal.Equals(_frames[i].FrameId, frameId))
            {
                _frames.RemoveAt(i);
                OnChanged();
                return true;
            }
        }

        return false;
    }

    /// <summary>Leaves the top frame, closing it if it is a dialog; false at home.</summary>
    public bool Back()
    {
        if (_frames.Count <= 1)
            return false;

        var frame = _frames[^1];
        _frames.RemoveAt(_frames.Count - 1);
        frame.Close?.Invoke();
        OnChanged();
        return true;
    }
}

/// <summary>One entry of a <see cref="PageNavigation"/> back stack.</summary>
public sealed record NavigationFrame(
    NavigationFrameKind Kind,
    string FrameId,
    string? PageId,
    string Title,
    Action? Close)
{
    public static NavigationFrame Home() => new(NavigationFrameKind.Home, "home", null, "Home", null);

    public static NavigationFrame Page(string pageId) => new(NavigationFrameKind.Page, $"page:{pageId}", pageId, pageId, null);

    public static NavigationFrame Dialog(string frameId, string title, Action close)
        => new(NavigationFrameKind.Dialog, frameId, null, title, close);
}

public enum NavigationFrameKind
{
    Home,
    Page,
    Dialog
}
