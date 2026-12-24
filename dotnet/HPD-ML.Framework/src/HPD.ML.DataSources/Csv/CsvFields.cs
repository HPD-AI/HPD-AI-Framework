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

    /// <summary>The field, if it has a quote inside, which is written as two in the line. Otherwise null.</summary>
    public string? Text { get; private set; }

    /// <summary>Whether the field is in quotes. If so, a text is exactly what is between them.</summary>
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
            if (_next < _line.Length && _line[_next] == separator)
                _next++;
            return true;
        }

        Start = _next;
        int length = _line[_next..].IndexOf(separator);
        Length = length < 0 ? _line.Length - _next : length;
        _next += Length + 1;
        return true;
    }

    /// <summary>The place of the quote that ends the field, or the length if there is none.</summary>
    public static int Closing(ReadOnlySpan<char> text, char quote, out bool hasQuotes)
    {
        hasQuotes = false;
        for (int at = 0; ; at += 2)
        {
            int found = text[at..].IndexOf(quote);
            if (found < 0)
                return text.Length;
            at += found;
            if (at + 1 >= text.Length || text[at + 1] != quote)
                return at;
            hasQuotes = true;
        }
    }
}
