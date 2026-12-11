using HPD.TUI.Core;

namespace HPD.TUI.Controllers;

/// <summary>
/// Holds the focused component, a stack of focus scopes for dialogs, and an optional focus order per scope.
/// </summary>
/// <remarks>
/// No key moves focus by default; bind <see cref="MoveNext"/> and <see cref="MovePrevious"/> to keys of the app's
/// choosing (Tab is used by prompts for completion). <see cref="PushFocus"/> starts a scope with no order and
/// <see cref="PopFocus"/> restores the previous scope with its order.
/// </remarks>
public sealed class FocusManager
{
    private readonly Stack<(IComponent? Focused, IComponent[] Order)> _stack = new();
    private IComponent? _focused;
    private IComponent[] _order = [];

    public IComponent? Focused => _focused;

    /// <summary>The focus order of the current scope.</summary>
    public IReadOnlyList<IComponent> Order => _order;

    public void SetFocus(IComponent? component)
    {
        if (ReferenceEquals(_focused, component))
        {
            return;
        }

        SetFocusedCore(component);
    }

    /// <summary>Sets the order <see cref="MoveNext"/> and <see cref="MovePrevious"/> follow in the current scope.</summary>
    public void SetOrder(params IComponent[] order)
    {
        ArgumentNullException.ThrowIfNull(order);
        foreach (var component in order)
            ArgumentNullException.ThrowIfNull(component, nameof(order));
        _order = [.. order];
    }

    /// <summary>Focuses the next shown component in the order, wrapping; false when none is shown.</summary>
    public bool MoveNext() => Move(1);

    /// <summary>Focuses the previous shown component in the order, wrapping; false when none is shown.</summary>
    public bool MovePrevious() => Move(-1);

    public void PushFocus(IComponent? component)
    {
        _stack.Push((_focused, _order));
        _order = [];
        SetFocusedCore(component);
    }

    public bool PopFocus()
    {
        if (_stack.Count == 0)
        {
            return false;
        }

        var (focused, order) = _stack.Pop();
        _order = order;
        SetFocusedCore(focused);
        return true;
    }

    public void Clear()
    {
        _stack.Clear();
        _order = [];
        SetFocusedCore(null);
    }

    /// <summary>
    /// Sends input to the focused component. If it was hidden since it was focused and it is in the order, focus
    /// moves on to the next shown component first.
    /// </summary>
    public bool HandleInput(in TuiInputEvent key)
    {
        if (_focused is not null && !IsShown(_focused) && Array.IndexOf(_order, _focused) >= 0)
            MoveNext();

        if (_focused is null || !IsShown(_focused))
        {
            return false;
        }

        return _focused.HandleInput(in key);
    }

    private bool Move(int step)
    {
        if (_order.Length == 0) return false;
        var start = _focused is null ? -1 : Array.IndexOf(_order, _focused);
        if (start < 0) start = step > 0 ? -1 : 0;
        for (var offset = 1; offset <= _order.Length; offset++)
        {
            var index = ((start + step * offset) % _order.Length + _order.Length) % _order.Length;
            var candidate = _order[index];
            if (!IsShown(candidate)) continue;
            SetFocus(candidate);
            return true;
        }

        return false;
    }

    private static bool IsShown(IComponent component) =>
        component is not Component shown || shown.IsShownWithOwners;

    private void SetFocusedCore(IComponent? component)
    {
        if (_focused is IFocusable oldFocus)
        {
            oldFocus.IsFocused = false;
        }

        _focused = component;

        if (_focused is IFocusable newFocus)
        {
            newFocus.IsFocused = true;
        }
    }
}
