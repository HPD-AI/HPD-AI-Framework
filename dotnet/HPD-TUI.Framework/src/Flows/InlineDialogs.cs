using HPD.TUI.Core;
using HPD.TUI.Layout;

namespace HPD.TUI.Flows;

/// <summary>
/// Shows the inline dialogs a <see cref="DialogService"/> has open, oldest first, and nothing when none are open.
/// Place it anywhere in the layout; get it from <see cref="DialogService.InlineDialogs"/>. While none is open it is
/// hidden: it takes no row and no gap in a stack.
/// </summary>
public sealed class InlineDialogs : Component
{
    private readonly List<IComponent> _cards = [];

    internal InlineDialogs()
    {
    }

    public override ComponentDependencies Dependencies => ComponentDependencies.Static;

    /// <summary>The number of open inline dialogs.</summary>
    public int Count => _cards.Count;

    internal void Add(IComponent card)
    {
        AdoptChild(card);
        _cards.Add(card);
        InvalidateLayout();
    }

    internal void Remove(IComponent card)
    {
        if (!_cards.Remove(card))
            return;

        ReleaseChild(card);
        InvalidateLayout();
    }

    internal override bool IsShown(in RenderContext context) => _cards.Count > 0 && base.IsShown(in context);

    public override Measurement Measure(in RenderContext context, LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        if (_cards.Count == 0)
            return new Measurement(0, 0, 0);

        var min = 0;
        var max = 0;
        var height = 0;
        foreach (var card in _cards)
        {
            var measurement = MeasureChild(card, in context, LayoutConstraints.Loose(maxWidth, context.Height), 0, height);
            min = Math.Max(min, measurement.MinWidth);
            max = Math.Max(max, measurement.MaxWidth);
            height += measurement.Height;
        }

        return new Measurement(Math.Min(min, maxWidth), Math.Min(max, maxWidth), height);
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        for (var i = 0; i < _cards.Count; i++)
        {
            if (i > 0)
                output.WriteLineBreak();
            output.Render(_cards[i], in context, maxWidth);
        }
    }

    public override bool HandleInput(in TuiInputEvent key) => false;
}
