using System.Text;
using HPD.TUI.Core;
using HPD.TUI.Transcript;
using HPD.TUI.Utilities;

namespace HPD.Agent.Harness.Coding.TUI;

/// <summary>A label line, then the body indented two columns under it; both after the entry's depth indent.</summary>
internal sealed class CodingLabeledView : Component
{
    private readonly string _label;
    private readonly string _indent;
    private readonly IComponent _body;
    private readonly CodingHarnessTuiTheme _theme;

    public CodingLabeledView(string label, string indent, IComponent body, CodingHarnessTuiTheme theme)
    {
        _label = label;
        _indent = indent;
        _theme = theme;
        _body = TranscriptRendering.Prefix(body, indent + "  ", indent + "  ");
    }

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
        => new(Math.Min(constraints.MaxWidth, 20), constraints.MaxWidth);

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (maxWidth <= 0)
            return;
        output.Write(_indent.AsSpan(), _theme.ResolveText(context.Theme));
        output.Write(_label.AsSpan(), _theme.ResolveLabel(context.Theme));
        output.WriteLineBreak();
        output.Render(_body, in context, maxWidth);
    }

    public override bool HandleInput(in TuiInputEvent input) => _body.HandleInput(in input);
}

/// <summary>Plain rows, each clipped to the width; the first after <c>firstPrefix</c>, later ones after spaces as wide.</summary>
internal sealed class CodingTextRowsView(
    IReadOnlyList<string> rows,
    CodingHarnessTuiTheme theme,
    string firstPrefix = "",
    Func<Theme, Style>? style = null) : Component
{
    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        var width = rows.Count == 0 ? 0 : Math.Min(maxWidth, rows.Max(static row => row.Length) + firstPrefix.Length);
        return new Measurement(width, Math.Max(width, maxWidth), Math.Max(1, rows.Count));
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        var textStyle = (style ?? theme.ResolveMuted)(context.Theme);
        var continuation = new string(' ', firstPrefix.Length);
        for (var index = 0; index < rows.Count; index++)
        {
            if (index > 0)
                output.WriteLineBreak();
            var prefix = index == 0 ? firstPrefix : continuation;
            output.Write(prefix.AsSpan(), theme.ResolvePrefix(context.Theme));
            CodingText.WriteClipped(rows[index], maxWidth - prefix.Length, textStyle, ref output);
        }
    }
}

/// <summary>Wrapping and clipping by display width.</summary>
internal static class CodingText
{
    /// <summary>Splits <paramref name="text"/> into rows at most <paramref name="width"/> columns wide.</summary>
    public static List<string> Wrap(string text, int width)
    {
        var rows = new List<string>();
        if (string.IsNullOrEmpty(text) || width <= 0)
        {
            rows.Add(text ?? "");
            return rows;
        }
        var current = new StringBuilder();
        var currentWidth = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeWidth = Math.Max(0, UnicodeWidth.GetWidth(rune));
            if (current.Length > 0 && currentWidth + runeWidth > width)
            {
                rows.Add(current.ToString());
                current.Clear();
                currentWidth = 0;
            }
            current.Append(rune.ToString());
            currentWidth += runeWidth;
        }
        rows.Add(current.ToString());
        return rows;
    }

    /// <summary>Writes <paramref name="text"/>, tabs as spaces, ending in "..." when wider than <paramref name="width"/>.</summary>
    public static void WriteClipped(string text, int width, Style style, ref DisplayListBuilder output)
    {
        if (width <= 0)
            return;
        var normalized = text.Replace('\t', ' ');
        if (normalized.Length <= width)
        {
            output.Write(normalized.AsSpan(), style);
            return;
        }
        if (width <= 3)
        {
            output.Write(new string('.', width).AsSpan(), style);
            return;
        }
        output.Write(normalized.AsSpan(0, width - 3), style);
        output.Write("...".AsSpan(), style);
    }

    /// <summary><paramref name="text"/> cut to <paramref name="width"/>, ending in "..." when cut.</summary>
    public static string Clip(string text, int width)
        => width <= 0 ? ""
            : text.Length <= width ? text
            : width <= 3 ? new string('.', width)
            : string.Concat(text.AsSpan(0, width - 3), "...");
}
