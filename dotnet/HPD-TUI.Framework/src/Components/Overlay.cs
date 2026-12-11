using HPD.TUI.Core;

namespace HPD.TUI.Components;

public sealed class Overlay : Component
{
    public override ComponentDependencies Dependencies => ComponentDependencies.Static;
    private readonly IComponent _child;
    private int _x;
    private int _y;
    private int _width;
    private int? _height;
    private OverlayVerticalPlacement _verticalPlacement;
    private OverlayHorizontalPlacement _horizontalPlacement;
    private int? _maxWidth;
    private int? _maxHeight;
    private bool _clearBackground;

    public Overlay(
        IComponent child,
        int x,
        int y,
        int width,
        int? height = null,
        OverlayVerticalPlacement verticalPlacement = OverlayVerticalPlacement.Absolute,
        bool clearBackground = false)
    {
        _child = child ?? throw new ArgumentNullException(nameof(child));
        AdoptChild(_child);
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        if (height is { } value)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        }

        _x = x;
        _y = y;
        _width = width;
        _height = height;
        _verticalPlacement = verticalPlacement;
        _clearBackground = clearBackground;
    }

    /// <summary>Gets or sets the horizontal placement.</summary>
    public int X { get => _x; set { ArgumentOutOfRangeException.ThrowIfNegative(value); SetLayout(ref _x, value); } }

    /// <summary>Gets or sets the vertical placement offset.</summary>
    public int Y { get => _y; set { ArgumentOutOfRangeException.ThrowIfNegative(value); SetLayout(ref _y, value); } }

    /// <summary>Gets or sets the overlay width.</summary>
    public int Width { get => _width; set { ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value); SetLayout(ref _width, value); } }

    /// <summary>Gets or sets the optional overlay height.</summary>
    public int? Height { get => _height; set { if (value is { } height) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height); SetLayout(ref _height, value); } }

    /// <summary>Gets or sets how the vertical offset is interpreted.</summary>
    public OverlayVerticalPlacement VerticalPlacement { get => _verticalPlacement; set => SetLayout(ref _verticalPlacement, value); }

    /// <summary>Gets or sets whether the overlay clears its rectangle before painting.</summary>
    /// <summary>Where the overlay sits horizontally; <see cref="OverlayHorizontalPlacement.Center"/> ignores <see cref="X"/>.</summary>
    public OverlayHorizontalPlacement HorizontalPlacement { get => _horizontalPlacement; set => SetLayout(ref _horizontalPlacement, value); }

    /// <summary>
    /// Caps the width. When set, or when centered horizontally, the overlay is as wide as its child measures, up to
    /// <see cref="Width"/>, this cap and the terminal.
    /// </summary>
    public int? MaxWidth { get => _maxWidth; set { if (value is { } width) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width); SetLayout(ref _maxWidth, value); } }

    /// <summary>
    /// Caps the height. When set, or when centered vertically, the overlay is as tall as its child measures, up to
    /// <see cref="Height"/>, this cap and the terminal.
    /// </summary>
    public int? MaxHeight { get => _maxHeight; set { if (value is { } height) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height); SetLayout(ref _maxHeight, value); } }

    public bool ClearBackground { get => _clearBackground; set => SetPaint(ref _clearBackground, value); }

    /// <summary>
    /// An overlay centered in the terminal, sized to <paramref name="child"/> and at most <paramref name="maxWidth"/>
    /// columns wide (and <paramref name="maxHeight"/> rows tall, when given). It stays centered on resize.
    /// </summary>
    public static Overlay Centered(IComponent child, int maxWidth = 80, int? maxHeight = null, bool clearBackground = true) =>
        new(child, 0, 0, maxWidth, verticalPlacement: OverlayVerticalPlacement.Center, clearBackground: clearBackground)
        {
            HorizontalPlacement = OverlayHorizontalPlacement.Center,
            MaxHeight = maxHeight
        };

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        return MeasureChild(_child, in context, Math.Min(maxWidth, WidthCap));
    }

    private int WidthCap => Math.Min(Width, MaxWidth ?? Width);

    private bool SizesWidthToChild => HorizontalPlacement == OverlayHorizontalPlacement.Center || MaxWidth is not null;

    private bool SizesHeightToChild => VerticalPlacement == OverlayVerticalPlacement.Center || MaxHeight is not null;

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        var width = Math.Min(Math.Min(maxWidth, WidthCap), context.Width);
        Measurement? measured = null;
        if (SizesWidthToChild || (SizesHeightToChild && Height is null))
            measured = MeasureChild(_child, in context,
                HPD.TUI.Layout.LayoutConstraints.Loose(Math.Max(1, width), context.Height));
        if (SizesWidthToChild && measured is { } byWidth)
            width = Math.Clamp(byWidth.MaxWidth, 1, Math.Max(1, width));
        var height = Height ?? (SizesHeightToChild && measured is { } byHeight ? byHeight.Height : context.Height);
        height = Math.Clamp(Math.Min(height, MaxHeight ?? height), 1, context.Height);
        var x = ResolveX(context.Width, width);
        var y = ResolveY(context.Height, height);
        var childContext = new RenderContext(
            Math.Max(1, Math.Min(context.Width, width)),
            height,
            context.Theme,
            context.ColorSystem,
            context.Elapsed);

        if (ClearBackground)
        {
            ClearRectangle(in context, x, width, height, y, ref output);
        }

        var lineStart = output.LineStart;
        output.SetLineStart(x);
        output.MoveTo(x, y);
        output.Render(_child, in childContext, width);
        output.SetLineStart(lineStart);
    }

    public override bool HandleInput(in TuiInputEvent key)
    {
        return _child.HandleInput(in key);
    }

    private int ResolveY(
        int contextHeight,
        int height)
        => VerticalPlacement switch
        {
            OverlayVerticalPlacement.Bottom => Math.Max(0, contextHeight - height - Y),
            OverlayVerticalPlacement.Center => Math.Max(0, (contextHeight - height) / 2),
            _ => Y
        };

    private int ResolveX(int contextWidth, int width)
        => HorizontalPlacement == OverlayHorizontalPlacement.Center
            ? Math.Max(0, (contextWidth - width) / 2)
            : X;

    private static void ClearRectangle(
        in RenderContext context,
        int x,
        int width,
        int height,
        int y,
        ref DisplayListBuilder output)
    {
        if (x >= context.Width || y >= context.Height)
        {
            return;
        }

        var clearWidth = Math.Max(0, Math.Min(width, context.Width - x));
        var clearHeight = Math.Max(0, Math.Min(height, context.Height - y));
        if (clearWidth == 0 || clearHeight == 0)
        {
            return;
        }

        for (var row = 0; row < clearHeight; row++)
        {
            output.MoveTo(x, y + row);
            output.WriteRepeated(' ', clearWidth, context.Theme.Text);
        }
    }
}

public enum OverlayVerticalPlacement
{
    Absolute,
    Bottom,

    /// <summary>Centered in the terminal's height.</summary>
    Center
}

/// <summary>Where an <see cref="Overlay"/> sits horizontally.</summary>
public enum OverlayHorizontalPlacement
{
    /// <summary>At <see cref="Overlay.X"/>.</summary>
    Absolute,

    /// <summary>Centered in the terminal's width.</summary>
    Center
}
