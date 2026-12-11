namespace HPD.Agent.Harness.Coding.TUI.Threads;

/// <summary>
/// The output of one command, kept within bounds: the last 400 lines, at most 64 KB, each line at most 4 KB. Lines are
/// kept as written; the views wrap them to their width.
/// </summary>
internal sealed class CodingCommandOutputBuffer
{
    internal const int MaxBufferedLines = 400;
    internal const int MaxBufferedCharacters = 64 * 1024;
    internal const int MaxLineCharacters = 4 * 1024;
    private const string ClipMarker = " ... [line clipped] ... ";

    private readonly Queue<CodingCommandOutputLine> _lines = new();
    private CodingCommandOutputStream _pendingStream;
    private string _pending = "";
    private int _discardedLineCount;
    private int _discardedCharacterCount;
    private int _bufferedCharacterCount;

    public bool Suppressed { get; private set; }

    public bool Binary { get; private set; }

    public bool Truncated { get; private set; }

    public int BufferedLineCount => _lines.Count;

    public int TotalLineCount => _discardedLineCount + _lines.Count + (_pending.Length == 0 ? 0 : 1);

    public void Append(CodingCommandOutputStream stream, string text, bool suppressed, bool binary, bool truncated)
    {
        Suppressed |= suppressed;
        Binary |= binary;
        Truncated |= truncated;
        if (suppressed || binary || string.IsNullOrEmpty(text))
            return;

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var endsWithBreak = normalized.EndsWith('\n');
        var parts = normalized.Split('\n');
        if (_pending.Length > 0 && _pendingStream != stream)
        {
            // A partial line from the other stream ends where this stream's output begins.
            AddLine(_pendingStream, _pending);
            _pending = "";
        }

        parts[0] = _pending + parts[0];
        _pending = "";
        for (var i = 0; i < parts.Length; i++)
        {
            var isLast = i == parts.Length - 1;
            if (isLast && endsWithBreak)
                break;
            var line = ClipLine(parts[i]);
            if (isLast)
            {
                _pending = line;
                _pendingStream = stream;
                break;
            }
            AddLine(stream, line);
        }
    }

    /// <summary>The first <paramref name="headRows"/> and last <paramref name="tailRows"/> lines, blank lines at either end dropped.</summary>
    public (IReadOnlyList<CodingCommandOutputLine> Lines, CodingCommandOutputWindow Window) CreateWindow(int headRows, int tailRows)
    {
        var lines = new List<CodingCommandOutputLine>(_lines.Count + 1);
        lines.AddRange(_lines);
        if (_pending.Length > 0)
            lines.Add(new CodingCommandOutputLine(_pendingStream, _pending));

        var start = 0;
        while (start < lines.Count && string.IsNullOrWhiteSpace(lines[start].Text))
            start++;
        var end = lines.Count;
        while (end > start && string.IsNullOrWhiteSpace(lines[end - 1].Text))
            end--;
        var count = end - start;
        var maxVisible = headRows + tailRows;
        if (count <= maxVisible)
        {
            var all = lines.GetRange(start, count);
            return (all, new CodingCommandOutputWindow(all.Count, _discardedLineCount, Truncated, Suppressed, Binary));
        }

        var visible = new List<CodingCommandOutputLine>(maxVisible);
        visible.AddRange(lines.GetRange(start, headRows));
        visible.AddRange(lines.GetRange(end - tailRows, tailRows));
        var omitted = count - visible.Count + _discardedLineCount;
        if (_discardedCharacterCount > 0 && omitted == 0)
            omitted = 1;
        return (visible, new CodingCommandOutputWindow(headRows, omitted, Truncated: true, Suppressed, Binary));
    }

    private void AddLine(CodingCommandOutputStream stream, string text)
    {
        _lines.Enqueue(new CodingCommandOutputLine(stream, text));
        _bufferedCharacterCount += text.Length;
        while (_lines.Count > MaxBufferedLines || (_bufferedCharacterCount > MaxBufferedCharacters && _lines.Count > 0))
        {
            var removed = _lines.Dequeue();
            _discardedCharacterCount += removed.Text.Length;
            _bufferedCharacterCount -= removed.Text.Length;
            _discardedLineCount++;
            Truncated = true;
        }
    }

    private string ClipLine(string text)
    {
        if (text.Length <= MaxLineCharacters)
            return text;

        Truncated = true;
        _discardedCharacterCount += text.Length - MaxLineCharacters;
        var keep = MaxLineCharacters - ClipMarker.Length;
        var head = Math.Min(48, keep / 2);
        var tail = keep - head;
        return string.Concat(text.AsSpan(0, head), ClipMarker, text.AsSpan(text.Length - tail, tail));
    }
}
