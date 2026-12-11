using HPD.TUI.Core;

namespace HPD.TUI.Models;

public sealed class PromptModel : TuiModel
{
    private readonly List<PromptPart> _parts = [];
    private int _cursor;
    private int _selectionStart = -1;
    private int _selectionLength;
    private string _placeholder = "";
    private string _prefix = "";
    private bool _isMultiline;
    private char? _maskCharacter;
    private bool _showVisualCursor;
    private char _visualCursorCharacter = '|';
    private Style? _textStyle;
    private Style? _prefixStyle;
    private Style? _placeholderStyle;
    private Style? _visualCursorStyle;
    private Style? _fillStyle;
    private bool _expandToWidth;
    private int _paddingTop;
    private int _paddingBottom;

    /// <summary>The text. Call <see cref="TuiModel.NotifyChanged"/> after changing it directly; the mutators of this model report their own changes.</summary>
    public StringBuilder Text { get; } = new();

    public int Cursor
    {
        get => _cursor;
        set => Set(ref _cursor, value, ModelChange.Paint);
    }

    public int SelectionStart
    {
        get => _selectionStart;
        set => Set(ref _selectionStart, value, ModelChange.Paint);
    }

    public int SelectionLength
    {
        get => _selectionLength;
        set => Set(ref _selectionLength, value, ModelChange.Paint);
    }

    public IReadOnlyList<PromptPart> Parts => _parts;

    public string Placeholder
    {
        get => _placeholder;
        set => Set(ref _placeholder, value);
    }

    public string Prefix
    {
        get => _prefix;
        set => Set(ref _prefix, value);
    }

    public bool IsMultiline
    {
        get => _isMultiline;
        set => Set(ref _isMultiline, value);
    }

    public char? MaskCharacter
    {
        get => _maskCharacter;
        set => Set(ref _maskCharacter, value);
    }

    public bool ShowVisualCursor
    {
        get => _showVisualCursor;
        set => Set(ref _showVisualCursor, value, ModelChange.Paint);
    }

    public char VisualCursorCharacter
    {
        get => _visualCursorCharacter;
        set => Set(ref _visualCursorCharacter, value, ModelChange.Paint);
    }

    public Style? TextStyle
    {
        get => _textStyle;
        set => Set(ref _textStyle, value, ModelChange.Paint);
    }

    public Style? PrefixStyle
    {
        get => _prefixStyle;
        set => Set(ref _prefixStyle, value, ModelChange.Paint);
    }

    public Style? PlaceholderStyle
    {
        get => _placeholderStyle;
        set => Set(ref _placeholderStyle, value, ModelChange.Paint);
    }

    public Style? VisualCursorStyle
    {
        get => _visualCursorStyle;
        set => Set(ref _visualCursorStyle, value, ModelChange.Paint);
    }

    public Style? FillStyle
    {
        get => _fillStyle;
        set => Set(ref _fillStyle, value, ModelChange.Paint);
    }

    public bool ExpandToWidth
    {
        get => _expandToWidth;
        set => Set(ref _expandToWidth, value);
    }

    public int PaddingTop
    {
        get => _paddingTop;
        set => Set(ref _paddingTop, value);
    }

    public int PaddingBottom
    {
        get => _paddingBottom;
        set => Set(ref _paddingBottom, value);
    }

    public string Value => Text.ToString();

    public string SubmittedValue
    {
        get
        {
            if (_parts.Count == 0)
            {
                return Value;
            }

            var builder = new StringBuilder();
            var offset = 0;
            foreach (var part in _parts)
            {
                if (part.Start < offset || part.Start > Text.Length)
                {
                    continue;
                }

                builder.Append(Text, offset, part.Start - offset);
                builder.Append(part.Value ?? Text.ToString(part.Start, Math.Min(part.Length, Text.Length - part.Start)));
                offset = Math.Min(Text.Length, part.Start + part.Length);
            }

            builder.Append(Text, offset, Text.Length - offset);
            return builder.ToString();
        }
    }

    public void SetText(string value)
    {
        Text.Clear();
        Text.Append(value);
        Cursor = Text.Length;
        ClearParts();
        OnChanged();
    }

    public void AddPart(PromptPart part)
    {
        AddPartSorted(part);
        OnChanged();
    }

    public void InsertPart(int start, string displayText, PromptPartKind kind, string? value = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (start > Text.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(start));
        }

        Text.Insert(start, displayText);
        AdjustPartsForInsertion(start, displayText.Length);
        AddPartSorted(new PromptPart(kind, start, displayText.Length, value));
        Cursor = start + displayText.Length;
        OnChanged();
    }

    public void InsertText(int start, ReadOnlySpan<char> text)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        if (start > Text.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(start));
        }

        Text.Insert(start, text);
        AdjustPartsForInsertion(start, text.Length);
        Cursor = start + text.Length;
        OnChanged();
    }

    public void RemoveText(int start, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (start > Text.Length || length > Text.Length - start)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        Text.Remove(start, length);
        AdjustPartsForRemoval(start, length);
        Cursor = Math.Min(Cursor, Text.Length);
        OnChanged();
    }

    public void ClearParts()
    {
        _parts.Clear();
        OnChanged();
    }

    private void AdjustPartsForInsertion(int start, int length)
    {
        if (length <= 0)
        {
            return;
        }

        for (var i = _parts.Count - 1; i >= 0; i--)
        {
            var part = _parts[i];
            if (start <= part.Start)
            {
                _parts[i] = part with { Start = part.Start + length };
            }
            else if (start < part.Start + part.Length)
            {
                _parts.RemoveAt(i);
            }
        }
    }

    private void AdjustPartsForRemoval(int start, int length)
    {
        if (length <= 0)
        {
            return;
        }

        var end = start + length;
        for (var i = _parts.Count - 1; i >= 0; i--)
        {
            var part = _parts[i];
            var partEnd = part.Start + part.Length;
            if (partEnd <= start)
            {
                continue;
            }

            if (part.Start >= end)
            {
                _parts[i] = part with { Start = part.Start - length };
                continue;
            }

            _parts.RemoveAt(i);
        }
    }

    private void AddPartSorted(PromptPart part)
    {
        var index = _parts.Count;
        while (index > 0 && _parts[index - 1].Start > part.Start)
        {
            index--;
        }

        _parts.Insert(index, part);
    }
}

public readonly record struct PromptPart(PromptPartKind Kind, int Start, int Length, string? Value = null);

public enum PromptPartKind
{
    Text = 0,
    FileMention = 1,
    AgentMention = 2,
    PastedBlock = 3,
    CodeBlock = 4,
    Attachment = 5
}
