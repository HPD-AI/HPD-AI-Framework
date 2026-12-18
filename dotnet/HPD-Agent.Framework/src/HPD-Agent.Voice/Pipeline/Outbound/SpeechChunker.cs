using System.Globalization;
using System.Text;

namespace HPD.Agent.Voice.Pipeline.Outbound;

/// <summary>
/// Cuts one message's streamed text into pieces for text-to-speech, per <see cref="VoiceOutputSettings"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A piece ends at a sentence end (<c>. ! ?</c> and <c>…</c> followed by a space, CJK <c>。！？</c>) or a line
/// break; with <see cref="VoiceTextChunking.Phrase"/> also at <c>, ; :</c> followed by a space. A sentence is released at
/// its end mark (decision D20 (d)), with no minimum length and without waiting for the next sentence: <c>! ?</c> after a
/// word and CJK marks at once, even as the last character received; <c>.</c>, <c>…</c> and phrase marks once the next
/// character (a space) or <see cref="Complete"/> shows they end something, since <c>3.5</c>, <c>Dr.</c> and <c>1,000</c>
/// do not. Closing quotes or brackets that arrive after a released end mark belong to its sentence and are not spoken
/// again.</item>
/// <item>Not a sentence end: an ellipsis, a common abbreviation (<c>Dr.</c>, <c>e.g.</c>), an initial (<c>J.</c>), a
/// list number at a line's start (<c>1.</c>), anything inside a code block, a link, or a table row.</item>
/// <item>No piece is longer than <see cref="VoiceOutputSettings.MaxChunkCharacters"/> characters of the message's text: a
/// longer sentence is cut at its last phrase mark, else its last space, else at the limit.</item>
/// <item>With <see cref="VoiceOutputSettings.StripMarkdown"/>, code blocks, table rows, horizontal rules, headings,
/// quote and bullet markers, emphasis, inline-code ticks, HTML tags and emoji are dropped, links keep their text and bare
/// URLs are shortened to their host. Whitespace is always collapsed. A piece with nothing left to say is skipped.</item>
/// </list>
/// </remarks>
internal sealed class SpeechChunker : ISpeechChunker
{
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "mr", "mrs", "ms", "dr", "prof", "sr", "jr", "st", "vs", "etc", "e.g", "i.e", "approx", "inc", "ltd", "fig", "no"
    };

    private readonly VoiceOutputSettings _config;
    private readonly StringBuilder _raw = new();
    private int _cut;
    private int _next;
    private bool _complete;

    public SpeechChunker(VoiceOutputSettings config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    public string Text => _raw.ToString();

    public IReadOnlyList<SpeechChunk> Append(string delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (_complete || delta.Length == 0)
            return [];
        _raw.Append(delta);
        return Drain(final: false);
    }

    public IReadOnlyList<SpeechChunk> Complete()
    {
        if (_complete)
            return [];
        _complete = true;
        return Drain(final: true);
    }

    public IReadOnlyList<SpeechChunk> Rewind(string text, int from, int nextIndex)
    {
        ArgumentNullException.ThrowIfNull(text);
        _raw.Clear().Append(text);
        _cut = Math.Clamp(from, 0, text.Length);
        _next = Math.Max(0, nextIndex);
        _complete = false;
        return Drain(final: false);
    }

    private List<SpeechChunk> Drain(bool final)
    {
        var chunks = new List<SpeechChunk>();
        while (_cut < _raw.Length)
        {
            var text = _raw.ToString();
            SkipClosersOfReleasedSentence(text);
            if (_cut >= text.Length)
                break;
            var end = FindCut(text, final);
            if (end <= _cut)
                break;
            var start = _cut;
            _cut = end;
            var (spoken, map) = Strip(text, start, end, _config.StripMarkdown);
            if (spoken.Length > 0)
                chunks.Add(new SpeechChunk(_next++, spoken, start, end, map));
        }
        return chunks;
    }

    // The end (exclusive) of the next piece, or _cut when no piece is ready.
    private int FindCut(string text, bool final)
    {
        var start = _cut;
        var max = Math.Max(1, _config.MaxChunkCharacters);
        var scan = new Scanner(text, start, InFenceAt(text, start));
        for (var i = start; i < text.Length; i++)
        {
            if (!scan.Step(i))
                continue;
            if (!TryBoundary(text, i, final, out var end))
                continue;
            if (end - start > max)
                break;
            return end;
        }

        if (text.Length - start > max)
            return FallbackCut(text, start, max);
        return final ? text.Length : start;
    }

    // A sentence released at its end mark as the last character received ("Sure!") may get its closing quote or a second
    // mark in the next delta ('"', "?!"): those belong to the sentence already cut, and are not a piece of their own.
    private void SkipClosersOfReleasedSentence(string text)
    {
        if (_cut == 0 || text[_cut - 1] is not ('!' or '?'))
            return;
        while (_cut < text.Length && text[_cut] is '!' or '?' or '"' or '\'' or '”' or '’' or ')' or ']' or '»')
            _cut++;
    }

    // A boundary at i: its end (exclusive), past closing quotes and brackets.
    private bool TryBoundary(string text, int i, bool final, out int end)
    {
        end = i + 1;
        var c = text[i];
        if (c == '\n')
            return true;
        if (c is '。' or '！' or '？')
            return true;
        // "!" or "?" after a word ends its sentence as soon as it arrives: nothing that follows can make it not one.
        if (c is '!' or '?' && i + 1 == text.Length && !final && EndsAWord(text, i))
            return true;

        var phrase = _config.Chunking == VoiceTextChunking.Phrase && c is ',' or ';' or ':';
        if (c is not ('.' or '!' or '?' or '…') && !phrase)
            return false;

        var j = i + 1;
        while (j < text.Length && text[j] is '"' or '\'' or '”' or '’' or ')' or ']' or '»')
            j++;
        // A sentence end needs to see what follows: whitespace, or the end of the complete text.
        if (j < text.Length ? !char.IsWhiteSpace(text[j]) : !final)
            return false;
        end = j;
        return phrase || !IsProtected(text, i);
    }

    // Whether the mark at i follows a word (not a URL, a markdown image or a lone mark), so it ends a sentence.
    private static bool EndsAWord(string text, int i)
    {
        if (i == 0 || !(char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '"' or '\'' or '”' or '’' or ')'))
            return false;
        var tokenStart = i;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]))
            tokenStart--;
        var token = text.AsSpan(tokenStart, i - tokenStart);
        return token.IndexOfAny("/@=&") < 0;
    }

    private static bool IsProtected(string text, int i)
    {
        if (text[i] != '.')
            return false;
        // An ellipsis.
        if ((i > 0 && text[i - 1] == '.') || (i + 1 < text.Length && text[i + 1] == '.'))
            return true;

        var tokenStart = i;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]))
            tokenStart--;
        var token = text[tokenStart..i].TrimStart('(', '"', '\'', '*', '_');
        if (token.Length == 0)
            return false;
        if (Abbreviations.Contains(token))
            return true;
        // An initial: "J. Smith".
        if (token.Length == 1 && char.IsUpper(token[0]))
            return true;
        // A list number at the start of a line: "1. First".
        if (token.All(char.IsDigit))
        {
            var lineStart = tokenStart;
            while (lineStart > 0 && text[lineStart - 1] is ' ' or '\t')
                lineStart--;
            return lineStart == 0 || text[lineStart - 1] == '\n';
        }
        return false;
    }

    // A piece too long for any boundary: its last phrase mark, else its last space, else the limit.
    private static int FallbackCut(string text, int start, int max)
    {
        var limit = start + max;
        for (var i = limit - 2; i > start; i--)
        {
            if (text[i] is ',' or ';' or ':' && char.IsWhiteSpace(text[i + 1]))
                return i + 2;
        }
        for (var i = limit - 1; i > start; i--)
        {
            if (char.IsWhiteSpace(text[i]))
                return i + 1;
        }
        return limit;
    }

    // Whether offset is inside a fenced code block.
    private static bool InFenceAt(string text, int offset)
    {
        var inFence = false;
        var lineStart = 0;
        while (lineStart < offset)
        {
            if (IsFenceLine(text, lineStart))
                inFence = !inFence;
            var newline = text.IndexOf('\n', lineStart);
            if (newline < 0)
                break;
            lineStart = newline + 1;
        }
        return inFence;
    }

    private static bool IsFenceLine(string text, int lineStart)
    {
        var i = lineStart;
        while (i < text.Length && text[i] is ' ' or '\t')
            i++;
        return string.CompareOrdinal(text, i, "```", 0, 3) == 0 || string.CompareOrdinal(text, i, "~~~", 0, 3) == 0;
    }

    private static bool IsTableLine(string text, int lineStart)
    {
        var i = lineStart;
        while (i < text.Length && text[i] is ' ' or '\t')
            i++;
        return i < text.Length && text[i] == '|';
    }

    private static bool IsRuleLine(string text, int lineStart)
    {
        var end = text.IndexOf('\n', lineStart);
        if (end < 0)
            end = text.Length;
        var line = text.AsSpan(lineStart, end - lineStart).Trim();
        if (line.Length < 3)
            return false;
        var mark = line[0];
        if (mark is not ('-' or '*' or '_'))
            return false;
        foreach (var c in line)
        {
            if (c != mark && c != ' ')
                return false;
        }
        return true;
    }

    private static bool IsLineStart(string text, int i) => i == 0 || text[i - 1] == '\n';

    /// <summary>
    /// The speakable text of <paramref name="text"/>[<paramref name="start"/>..<paramref name="end"/>), and for each of its
    /// characters the offset it came from.
    /// </summary>
    internal static (string Text, int[] Map) Strip(string text, int start, int end, bool markdown)
    {
        var builder = new StringBuilder(end - start);
        var map = new List<int>(end - start);
        var inFence = markdown && InFenceAt(text, start);
        var linkClose = -1;
        var linkResume = -1;
        var lineHandled = -1;

        void Emit(char c, int source)
        {
            if (char.IsWhiteSpace(c))
            {
                if (builder.Length == 0 || builder[^1] == ' ')
                    return;
                c = ' ';
            }
            else if (c is '!' or '?' && builder.Length > 0 && builder[^1] == c)
            {
                return;
            }
            builder.Append(c);
            map.Add(source);
        }

        static int LineEnd(string text, int i, int end)
        {
            var newline = text.IndexOf('\n', i);
            return newline < 0 || newline >= end ? end : newline;
        }

        var i = start;
        while (i < end)
        {
            var c = text[i];
            if (!markdown)
            {
                Emit(c, i);
                i++;
                continue;
            }

            if (IsLineStart(text, i) && i != lineHandled)
            {
                lineHandled = i;
                linkClose = linkResume = -1;
                if (IsFenceLine(text, i))
                {
                    inFence = !inFence;
                    i = LineEnd(text, i, end);
                    continue;
                }
                if (inFence || IsTableLine(text, i) || IsRuleLine(text, i))
                {
                    i = LineEnd(text, i, end);
                    continue;
                }
                // Line markers: indentation, headings, quotes, bullets.
                while (i < end && text[i] is ' ' or '\t' or '#' or '>')
                    i++;
                if (i + 1 < end && text[i] is '-' or '*' or '+' && text[i + 1] == ' ')
                    i += 2;
                continue;
            }
            if (inFence)
            {
                i = Math.Max(i + 1, LineEnd(text, i, end));
                continue;
            }

            if (i == linkClose)
            {
                i = linkResume;
                linkClose = linkResume = -1;
                continue;
            }

            switch (c)
            {
                case '*' or '~' or '`':
                    i++;
                    continue;
                case '_' when IsWordEdge(text, i):
                    i++;
                    continue;
                case '!' when i + 1 < end && text[i + 1] == '[':
                    i++;
                    continue;
                case '[' when TryLink(text, i, end, out var close, out var resume):
                    linkClose = close;
                    linkResume = resume;
                    i++;
                    continue;
                case '<' when TryTag(text, i, end, out var tagEnd):
                    i = tagEnd;
                    continue;
                case 'h' when IsTokenStart(text, i) && TryUrl(text, i, end, out var hostStart, out var hostEnd, out var urlEnd):
                    for (var h = hostStart; h < hostEnd; h++)
                        Emit(text[h], h);
                    // Keep punctuation that ends the sentence after the URL.
                    var tail = urlEnd;
                    while (tail > hostEnd && text[tail - 1] is '.' or ',' or '!' or '?' or ';' or ':' or ')')
                        tail--;
                    for (var p = tail; p < urlEnd; p++)
                    {
                        if (text[p] != ')')
                            Emit(text[p], p);
                    }
                    i = urlEnd;
                    continue;
            }

            if (char.IsSurrogate(c))
            {
                i++;
                continue;
            }
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category is UnicodeCategory.OtherSymbol or UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)
            {
                i++;
                continue;
            }

            Emit(c, i);
            i++;
        }

        if (builder.Length > 0 && builder[^1] == ' ')
        {
            builder.Length--;
            map.RemoveAt(map.Count - 1);
        }
        return (builder.ToString(), [.. map]);
    }

    private static bool IsWordEdge(string text, int i)
    {
        var before = i > 0 && char.IsLetterOrDigit(text[i - 1]);
        var after = i + 1 < text.Length && char.IsLetterOrDigit(text[i + 1]);
        return !(before && after);
    }

    private static bool IsTokenStart(string text, int i) => i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '"';

    // [text](url): speaks text, skips "](url)".
    private static bool TryLink(string text, int open, int end, out int close, out int resume)
    {
        close = resume = -1;
        var bracket = text.IndexOf(']', open + 1);
        if (bracket < 0 || bracket + 1 >= end || text[bracket + 1] != '(')
            return false;
        var paren = text.IndexOf(')', bracket + 2);
        if (paren < 0 || paren >= end)
            return false;
        close = bracket;
        resume = paren + 1;
        return true;
    }

    private static bool TryTag(string text, int open, int end, out int tagEnd)
    {
        tagEnd = -1;
        if (open + 1 >= end || !(char.IsLetter(text[open + 1]) || text[open + 1] == '/'))
            return false;
        var close = text.IndexOf('>', open + 1);
        if (close < 0 || close >= end || text.AsSpan(open, close - open).Contains('\n'))
            return false;
        tagEnd = close + 1;
        return true;
    }

    private static bool TryUrl(string text, int i, int end, out int hostStart, out int hostEnd, out int urlEnd)
    {
        hostStart = hostEnd = urlEnd = -1;
        int scheme;
        if (string.CompareOrdinal(text, i, "https://", 0, 8) == 0)
            scheme = 8;
        else if (string.CompareOrdinal(text, i, "http://", 0, 7) == 0)
            scheme = 7;
        else
            return false;
        urlEnd = i + scheme;
        while (urlEnd < end && !char.IsWhiteSpace(text[urlEnd]))
            urlEnd++;
        hostStart = i + scheme;
        if (string.CompareOrdinal(text, hostStart, "www.", 0, 4) == 0)
            hostStart += 4;
        hostEnd = hostStart;
        while (hostEnd < urlEnd && text[hostEnd] is not ('/' or '?' or '#' or ':'))
            hostEnd++;
        while (hostEnd > hostStart && text[hostEnd - 1] is '.' or ',' or '!' or '?' or ';' or ')')
            hostEnd--;
        return hostEnd > hostStart;
    }

    // Tracks code fences, table rows and open links while looking for a boundary.
    private struct Scanner(string text, int start, bool inFence)
    {
        private bool _inFence = inFence;
        private bool _inTable = !IsLineStart(text, start) && IsTableLine(text, LineStartOf(text, start));
        private int _link; // 0 none, 1 in [text], 2 after ], 3 in (url)

        /// <summary>Advances over text[i]; true when a boundary at i may count.</summary>
        public bool Step(int i)
        {
            var c = text[i];
            if (IsLineStart(text, i))
            {
                _link = 0;
                _inTable = IsTableLine(text, i);
                if (IsFenceLine(text, i))
                    _inFence = !_inFence;
            }
            if (_inFence || _inTable)
                return false;

            switch (_link)
            {
                case 0 when c == '[':
                    _link = 1;
                    return false;
                case 1:
                    if (c == ']')
                        _link = 2;
                    return c == '\n';
                case 2:
                    _link = c == '(' ? 3 : 0;
                    return _link == 0;
                case 3:
                    if (c == ')')
                        _link = 0;
                    return false;
            }
            return true;
        }

        private static int LineStartOf(string text, int i)
        {
            var newline = i == 0 ? -1 : text.LastIndexOf('\n', i - 1);
            return newline + 1;
        }
    }
}
