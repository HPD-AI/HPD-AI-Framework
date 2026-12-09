namespace HPD.Agent.Voice.Pipeline.Outbound;

/// <summary>
/// How much of a run of synthesized speech was heard after some of its audio played (decision D14 (c)). With the
/// provider's word timings, a word counts once its middle has played. Without them, the run is paced by syllables, as
/// LiveKit Agents' <c>TranscriptSynchronizer</c> does: at 3.83 syllables a second until the run's audio is complete, then
/// at the run's own rate, its syllables over its audio's length; a word counts once half its syllables have played.
/// </summary>
internal static class HeardTextEstimator
{
    /// <summary>Syllables a second of typical speech (LiveKit Agents' <c>STANDARD_SPEECH_RATE</c>).</summary>
    public const double StandardSyllablesPerSecond = 3.83;

    /// <summary>
    /// The length of the start of <paramref name="text"/> heard after <paramref name="played"/> of its audio, ending at a
    /// word's end.
    /// </summary>
    /// <param name="text">The run's spoken text.</param>
    /// <param name="words">The provider's word timings for the run, when given.</param>
    /// <param name="played">How much of the run's audio played.</param>
    /// <param name="duration">How much audio the run has so far.</param>
    /// <param name="complete">Whether the run's audio is complete, so <paramref name="duration"/> is its length.</param>
    /// <param name="speed">The voice's speaking-rate multiplier, for the standard rate.</param>
    public static int HeardLength(
        string text,
        IReadOnlyList<SpeechWordTiming>? words,
        TimeSpan played,
        TimeSpan duration,
        bool complete,
        double speed = 1.0)
    {
        if (text.Length == 0 || played <= TimeSpan.Zero)
            return 0;
        if (complete && played >= duration)
            return text.Length;

        if (words is { Count: > 0 })
        {
            var heard = 0;
            foreach (var word in words)
            {
                var middle = word.Start + (word.End - word.Start) / 2;
                if (middle > played)
                    break;
                heard = Math.Max(heard, Math.Min(text.Length, word.TextStart + word.TextLength));
            }
            return ExtendOverPunctuation(text, heard);
        }

        var tokens = Words(text);
        var total = tokens.Sum(token => token.Syllables);
        var rate = complete && duration > TimeSpan.Zero && total > 0
            ? total / duration.TotalSeconds
            : StandardSyllablesPerSecond * (speed > 0 ? speed : 1.0);
        var target = played.TotalSeconds * rate;
        var length = 0;
        double before = 0;
        foreach (var (start, end, syllables) in tokens)
        {
            if (before + syllables / 2.0 > target)
                break;
            before += syllables;
            length = end;
        }
        return length;
    }

    /// <summary>The words of <paramref name="text"/>: whitespace-separated, punctuation attached, with their syllables.</summary>
    internal static List<(int Start, int End, int Syllables)> Words(string text)
    {
        var words = new List<(int, int, int)>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
                i++;
            if (i > start)
                words.Add((start, i, Syllables(text.AsSpan(start, i - start))));
        }
        return words;
    }

    /// <summary>
    /// A rough syllable count: vowel groups in Latin words (a silent final <c>e</c> dropped), one a digit, one a CJK or
    /// other non-Latin letter, at least one for any word with a letter or digit.
    /// </summary>
    internal static int Syllables(ReadOnlySpan<char> word)
    {
        var count = 0;
        var latin = 0;
        var previousVowel = false;
        var any = false;
        char last = '\0', beforeLast = '\0';
        foreach (var raw in word)
        {
            var c = char.ToLowerInvariant(raw);
            if (char.IsDigit(c))
            {
                count++;
                any = true;
                previousVowel = false;
                continue;
            }
            if (!char.IsLetter(c))
            {
                previousVowel = false;
                continue;
            }
            any = true;
            if (c > 'ÿ')
            {
                count++;
                previousVowel = false;
                continue;
            }
            var vowel = c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y' or 'à' or 'á' or 'â' or 'ä' or 'è' or 'é' or 'ê' or 'ë'
                or 'ì' or 'í' or 'î' or 'ï' or 'ò' or 'ó' or 'ô' or 'ö' or 'ù' or 'ú' or 'û' or 'ü';
            if (vowel && !previousVowel)
                latin++;
            previousVowel = vowel;
            beforeLast = last;
            last = c;
        }
        if (latin > 1 && last == 'e' && beforeLast != 'l')
            latin--;
        count += latin;
        return any ? Math.Max(1, count) : 0;
    }

    // Punctuation glued to the last heard word is heard with it.
    private static int ExtendOverPunctuation(string text, int length)
    {
        while (length > 0 && length < text.Length && !char.IsWhiteSpace(text[length]) && !char.IsLetterOrDigit(text[length]))
            length++;
        return length;
    }
}
