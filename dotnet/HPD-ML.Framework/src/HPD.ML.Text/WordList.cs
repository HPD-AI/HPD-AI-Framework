namespace HPD.ML.Text;

using System.Globalization;
using System.Text;
using HPD.ML.Abstractions;

/// <summary>The words that <c>Words</c> has learned. 0 fills up short texts, 1 is a word that is not in the list, and the first word is 2.</summary>
public sealed class WordList : ILearnedParameters
{
    internal const int Unknown = 1, First = 2;

    private readonly Dictionary<string, int> _numbers;
    private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    internal WordList(string[] words)
    {
        Words = words;
        _numbers = words.Index().ToDictionary(w => w.Item, w => w.Index + First, StringComparer.Ordinal);
        _lookup = _numbers.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>The words, the most frequent first. The first has the number 2.</summary>
    public IReadOnlyList<string> Words { get; }

    internal int[] Read(string? text)
    {
        var numbers = new List<int>();
        foreach (var word in In(text))
            numbers.Add(_lookup.TryGetValue(word.Span, out int number) ? number : Unknown);
        return [.. numbers];
    }

    /// <summary>
    /// The words of a text in small letters. A word is letters and digits, with single apostrophes between them, as in "don't".
    /// </summary>
    internal static IEnumerable<ReadOnlyMemory<char>> In(string? text)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        // The same letter can be written in several ways, and there are two apostrophes.
        string clean = Normalized(text).ToLowerInvariant().Replace('\u2019', '\'');
        for (int at = 0; at < clean.Length;)
        {
            int length = PartOfWord(clean, at);
            if (length == 0)
            {
                at++;
                continue;
            }
            int end = at + length;
            while (end < clean.Length)
            {
                int more = PartOfWord(clean, end);
                if (more == 0 && clean[end] == '\'' && end + 1 < clean.Length && PartOfWord(clean, end + 1) is > 0 and var after)
                    more = 1 + after;
                if (more == 0)
                    break;
                end += more;
            }
            yield return clean.AsMemory(at, end - at);
            at = end;
        }
    }

    private static string Normalized(string text)
    {
        Accents.Check(text, whole: false);
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException) // half a character, for example where a text was cut off
        {
            return text;
        }
    }

    /// <summary>How many chars the letter, digit or accent here has, or 0 if it is something else.</summary>
    private static int PartOfWord(string text, int at)
        => CharUnicodeInfo.GetUnicodeCategory(text, at) switch
        {
            <= UnicodeCategory.OtherNumber => char.IsSurrogatePair(text, at) ? 2 : 1, // letters, accents and digits
            _ => 0
        };
}

/// <summary>Letters with accents can be one sign, or a letter and signs after it. .NET changes one into the other.</summary>
internal static class Accents
{
    // With the setting InvariantGlobalization, .NET leaves the text as it is and gives no error.
    private static readonly bool Work = "e\u0301".Normalize(NormalizationForm.FormC).Length == 1;

    /// <summary>Gives an error where this program would silently get other numbers than one with the usual settings.</summary>
    /// <param name="whole">Whether letters that are one sign with their accent matter too, because the accent is taken off.</param>
    public static void Check(string text, bool whole)
    {
        if (!Work && text.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) == UnicodeCategory.NonSpacingMark
                || r.Value is >= 0x1100 and < 0x1200 // parts of Korean letters
                || (whole && r.Value is (>= 0xC0 and < 0x2000) or (>= 0xAC00 and < 0xD7B0))))
            throw new InvalidOperationException(
                "A text has letters with accents, or letters that are written in parts. This program cannot change them as it should, because it " +
                "runs with InvariantGlobalization, so it would find other words. Switch that setting off, and install ICU if the computer does not have it.");
    }
}
