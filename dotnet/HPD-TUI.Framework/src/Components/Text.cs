using HPD.TUI.Core;
using HPD.TUI.Utilities;

namespace HPD.TUI.Components;

public sealed class Text : Component
{
    private string _value;
    private Style _style;

    public Text(string value, Style? style = null)
    {
        _value = value ?? throw new ArgumentNullException(nameof(value));
        _style = style ?? Style.Default;
    }

    public string Value => _value;

    public Style Style => _style;

    /// <inheritdoc />
    public override ComponentDependencies Dependencies =>
        new(RenderContextFields.Width, RenderContextFields.None);

    public void SetText(string value)
    {
        SetLayout(ref _value, value ?? throw new ArgumentNullException(nameof(value)));
    }

    public void SetStyle(Style style)
    {
        SetPaint(ref _style, style);
    }

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        if (maxWidth <= 0)
        {
            return new Measurement(0, 0);
        }

        var maxLine = 0;
        var currentLine = 0;
        var maxWord = 0;
        var currentWord = 0;
        var height = 1;

        var enumerator = new RuneEnumerator(_value);
        while (enumerator.MoveNext())
        {
            var rune = enumerator.Current;
            if (rune.Value is '\r')
            {
                continue;
            }

            if (rune.Value is '\n')
            {
                maxLine = Math.Max(maxLine, currentLine);
                maxWord = Math.Max(maxWord, currentWord);
                currentLine = 0;
                currentWord = 0;
                height++;
                continue;
            }

            var width = UnicodeWidth.GetWidth(rune);
            currentLine += width;
            if (maxWidth > 0 && lineWidthWouldWrap(currentLine, width, maxWidth))
            {
                maxLine = Math.Max(maxLine, currentLine - width);
                height++;
                currentLine = width;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                maxWord = Math.Max(maxWord, currentWord);
                currentWord = 0;
            }
            else
            {
                currentWord += width;
            }
        }

        maxLine = Math.Max(maxLine, currentLine);
        maxWord = Math.Max(maxWord, currentWord);

        var minMeasuredWidth = Math.Min(maxWidth, maxWord);
        var maxMeasuredWidth = Math.Min(maxWidth, Math.Max(maxLine, maxWord));
        return new Measurement(minMeasuredWidth, maxMeasuredWidth, height);

        static bool lineWidthWouldWrap(int currentLine, int width, int maxWidth)
            => currentLine > width && currentLine > maxWidth;
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (maxWidth <= 0)
        {
            return;
        }

        var lineStart = 0;
        var lineWidth = 0;
        var pos = 0;

        var enumerator = new RuneEnumerator(_value);
        while (enumerator.MoveNext())
        {
            var rune = enumerator.Current;
            var runeLength = rune.Utf16SequenceLength;

            if (rune.Value is '\r')
            {
                pos += runeLength;
                continue;
            }

            if (rune.Value is '\n')
            {
                if (pos > lineStart)
                {
                    output.Write(_value.AsSpan(lineStart, pos - lineStart), _style);
                }

                output.WriteLineBreak();
                pos += runeLength;
                lineStart = pos;
                lineWidth = 0;
                continue;
            }

            var width = UnicodeWidth.GetWidth(rune);
            if (lineWidth > 0 && lineWidth + width > maxWidth)
            {
                output.Write(_value.AsSpan(lineStart, pos - lineStart), _style);
                output.WriteLineBreak();
                lineStart = pos;
                lineWidth = 0;
            }

            lineWidth += width;
            pos += runeLength;
        }

        if (pos > lineStart)
        {
            output.Write(_value.AsSpan(lineStart, pos - lineStart), _style);
        }
    }

    public override bool HandleInput(in TuiInputEvent key)
    {
        return false;
    }
}
