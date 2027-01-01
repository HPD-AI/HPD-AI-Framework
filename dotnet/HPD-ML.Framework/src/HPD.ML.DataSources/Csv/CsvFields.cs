namespace HPD.ML.DataSources;

/// <summary>The fields of one record, which <see cref="CsvRecords"/> finds, one after another</summary>
internal ref struct CsvFields(ReadOnlySpan<char> line, char separator, char quote)
{
    private readonly ReadOnlySpan<char> _line = line;
    private int _next;
    private bool _ended;

    /// <summary>Where the field is in the line, unless it has a <see cref="Text"/> of its own.</summary>
    public int Start { get; private set; }
    public int Length { get; private set; }

    /// <summary>The field, if it is not one piece of the line: a quote inside is written as two, or text follows the closing quote. Otherwise null.</summary>
    public string? Text { get; private set; }

    /// <summary>Whether the field starts with a quote. If so, the spaces in a text count.</summary>
    public bool IsQuoted { get; private set; }

    public readonly ReadOnlySpan<char> Current => Text is null ? _line.Slice(Start, Length) : Text;

    public bool MoveNext()
    {
        (Text, IsQuoted) = (null, false);
        if (_next >= _line.Length)
        {
            // A separator at the end means one more empty field.
            if (_ended || _line.Length == 0 || _line[^1] != separator)
                return false;
            _ended = true;
            (Start, Length) = (_line.Length, 0);
            return true;
        }

        if (_line[_next] == quote)
        {
            Start = ++_next;
            IsQuoted = true;
            int close = Closing(_line[_next..], quote, out bool hasQuotes);
            Length = close;
            if (hasQuotes)
                Text = _line.Slice(Start, close).ToString().Replace(new string(quote, 2), quote.ToString());
            _next = Math.Min(_next + close + 1, _line.Length);

            // Spaces between the closing quote and the separator mean nothing. Any other text belongs to the field, as in
            // Excel and pandas: "a"b is ab.
            var after = _line[_next..];
            if (after.IndexOf(separator) is >= 0 and var end)
                after = after[..end];
            if (!after.IsWhiteSpace())
                Text = string.Concat(Current, after);
            _next += after.Length + 1;
            return true;
        }

        Start = _next;
        int length = _line[_next..].IndexOf(separator);
        Length = length < 0 ? _line.Length - _next : length;
        _next += Length + 1;
        return true;
    }

    /// <summary>The place of the quote that ends the field, or the length if there is none.</summary>
    public static int Closing<T>(ReadOnlySpan<T> text, T quote, out bool hasQuotes) where T : unmanaged, IEquatable<T>
    {
        hasQuotes = false;
        for (int at = 0; ; at += 2)
        {
            int found = text[at..].IndexOf(quote);
            if (found < 0)
                return text.Length;
            at += found;
            if (at + 1 >= text.Length || !text[at + 1].Equals(quote))
                return at;
            hasQuotes = true;
        }
    }
}
