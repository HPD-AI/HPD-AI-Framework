namespace HPD.ML.DataSources;

/// <summary>
/// The records of a text that are not comments. A record is a line, or several if there are line breaks inside quotes.
/// </summary>
internal ref struct CsvRecords(ReadOnlySpan<char> text, CsvOptions options)
{
    private ReadOnlySpan<char> _rest = text;

    public ReadOnlySpan<char> Current { get; private set; }

    public bool MoveNext()
    {
        while (_rest.Length > 0)
        {
            if (!TryFindEnd(_rest, options, isAll: true, out int length, out int next))
                throw NeverClosed(_rest, options);
            Current = _rest[..length];
            _rest = _rest[next..];
            if (!IsComment(Current, options))
                return true;
        }
        return false;
    }

    public static bool IsComment(ReadOnlySpan<char> record, CsvOptions options)
        => options.CommentPrefix is { } prefix && record.Length > 0 && record[0] == prefix;

    /// <summary>Finds the end of the record that a text starts with. It must agree with <see cref="CsvFields"/>.</summary>
    /// <param name="isAll">Whether nothing comes after the text.</param>
    /// <param name="length">The length without the line break after it.</param>
    /// <param name="next">Where the next record starts.</param>
    /// <returns>False if the end is not in the text.</returns>
    public static bool TryFindEnd(ReadOnlySpan<char> text, CsvOptions options, bool isAll, out int length, out int next)
        => TryFindEnd(text, options.Quote, options.Separator, '\r', '\n', IsComment(text, options), isAll, out length, out next);

    /// <summary>The same for characters or for the bytes of UTF-8.</summary>
    public static bool TryFindEnd<T>(ReadOnlySpan<T> text, T quote, T separator, T cr, T lf, bool isComment, bool isAll,
        out int length, out int next) where T : unmanaged, IEquatable<T>
    {
        length = text.IndexOfAny(cr, lf) is >= 0 and var first ? first : text.Length;
        if (text[..length].Contains(quote) && !isComment)
        {
            int at = 0;
            while (at < text.Length)
            {
                if (text[at].Equals(quote))
                {
                    // What comes after the quote that closes it is read like a field without quotes.
                    int close = CsvFields.Closing(text[++at..], quote, out _);
                    at += close + 1;
                    if (at > text.Length || (at == text.Length && !isAll)) // it may be the first of two quotes
                    {
                        next = 0;
                        return false;
                    }
                }

                int end = text[at..].IndexOfAny(separator, cr, lf);
                if (end < 0)
                {
                    at = text.Length;
                    break;
                }
                at += end;
                if (!text[at].Equals(separator))
                    break;
                at++;
            }
            length = at;
        }

        next = length;
        if (next == text.Length)
            return isAll;
        if (text[next++].Equals(cr))
        {
            if (next == text.Length)
                return isAll; // a \n may follow
            if (text[next].Equals(lf))
                next++;
        }
        return true;
    }

    /// <summary>The place just after the last record that ends in the text, or 0 if none does.</summary>
    public static int EndOfLast(ReadOnlySpan<char> text, CsvOptions options)
    {
        if (text.IsEmpty)
            return 0;
        if (!text.Contains(options.Quote))
        {
            // Every line is a record. A \r at the very end may be half of a \r\n.
            return text[^1] == '\n' ? text.Length : text[..^1].LastIndexOfAny('\r', '\n') + 1;
        }

        int end = 0;
        while (end < text.Length && TryFindEnd(text[end..], options, isAll: false, out _, out int next))
            end += next;
        return end;
    }

    public static InvalidOperationException NeverClosed(ReadOnlySpan<char> record, CsvOptions options)
    {
        var line = record[..LineLength(record)];
        return new($"A quote ({options.Quote}) is opened in the CSV file and never closed, in the row that starts with " +
            $"'{(line.Length > 80 ? $"{line[..80]}…" : line)}'. A quote inside a quoted field is written as two.");
    }

    private static int LineLength(ReadOnlySpan<char> text) => text.IndexOfAny('\r', '\n') is >= 0 and var end ? end : text.Length;
}
