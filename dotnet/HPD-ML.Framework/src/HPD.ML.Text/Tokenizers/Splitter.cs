using System.Globalization;
using System.Text;

namespace HPD.ML.Text;

/// <summary>
/// The regular expressions of tiktoken's <c>openai_public.py</c> and of Llama 3, written out by hand: .NET's regex looks
/// at UTF-16 units, so to it a letter above U+FFFF is not a letter. Each method below names the alternatives it stands for,
/// in the order the expression tries them; the first that matches makes the piece.
/// </summary>
internal static class Splitter
{
    /// <summary>What the expressions ask of a character. <see cref="None"/> is the end of the text.</summary>
    [Flags]
    private enum Kind
    {
        None = 0,
        /// <summary><c>\p{Lu}</c> and <c>\p{Lt}</c>.</summary>
        Upper = 1,
        /// <summary><c>\p{Ll}</c>.</summary>
        Lower = 2,
        /// <summary><c>\p{Lm}</c> and <c>\p{Lo}</c>.</summary>
        Caseless = 4,
        /// <summary><c>\p{M}</c>.</summary>
        Mark = 8,
        /// <summary><c>\p{N}</c>.</summary>
        Number = 16,
        /// <summary><c>\s</c>, all of which is below U+FFFF.</summary>
        Space = 32,
        Other = 64,

        /// <summary><c>\p{L}</c>.</summary>
        Letter = Upper | Lower | Caseless,
        /// <summary><c>[^\s\p{L}\p{N}]</c>.</summary>
        Punctuation = Mark | Other,
        /// <summary>What a word of GPT-4o starts with: <c>[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]</c>.</summary>
        Head = Upper | Caseless | Mark,
        /// <summary>What it goes on with: <c>[\p{Ll}\p{Lm}\p{Lo}\p{M}]</c>.</summary>
        Tail = Lower | Caseless | Mark
    }

    /// <summary>
    /// Adds the pieces of a text, in order and covering all of it, as the regular expression of the rule would over code
    /// points. Half of a surrogate pair on its own counts as U+FFFD.
    /// </summary>
    public static void Cut(ReadOnlySpan<char> text, Split rule, List<Range> pieces)
    {
        if (rule is < Split.Gpt2 or > Split.Llama3)
            throw new ArgumentOutOfRangeException(nameof(rule));

        for (int start = 0, end; start < text.Length; start = end)
            pieces.Add(start..(end = End(text, start, rule)));
    }

    /// <summary>Where the piece that starts here ends. The rule must be one of <see cref="Split"/>.</summary>
    public static int End(ReadOnlySpan<char> text, int start, Split rule) => rule switch
    {
        Split.Gpt2 => Gpt2(text, start),
        Split.O200k => O200k(text, start),
        _ => Cl100k(text, start, rule)
    };

    // '(?:[sdmt]|ll|ve|re)| ?\p{L}++| ?\p{N}++| ?[^\s\p{L}\p{N}]++|\s++$|\s+(?!\S)|\s
    private static int Gpt2(ReadOnlySpan<char> text, int start)
    {
        var contraction = Contraction(text, start, ignoreCase: false);
        if (contraction > 0)
            return start + contraction;

        var first = text[start] == ' ' ? start + 1 : start;
        var (kind, _) = At(text, first);
        if ((kind & Kind.Letter) != 0)
            return Run(text, first, Kind.Letter);
        if (kind == Kind.Number)
            return Run(text, first, Kind.Number);
        if ((kind & Kind.Punctuation) != 0)
            return Run(text, first, Kind.Punctuation);

        var end = Run(text, start, Kind.Space);
        return end == text.Length ? end : LeavingLast(start, end);
    }

    // cl100k: '(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?+\p{L}++|\p{N}{1,3}+| ?[^\s\p{L}\p{N}]++[\r\n]*+|\s++$|\s*[\r\n]|
    //         \s+(?!\S)|\s
    // Llama 3: (?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|
    //          \s+(?!\S)|\s+
    // They differ only in white space at the end of the text, which cl100k keeps whole.
    private static int Cl100k(ReadOnlySpan<char> text, int start, Split rule)
    {
        var contraction = Contraction(text, start, ignoreCase: true);
        if (contraction > 0)
            return start + contraction;

        var (kind, length) = At(text, start);
        if ((kind & Kind.Letter) != 0)
            return Run(text, start, Kind.Letter);
        if (kind != Kind.Number && text[start] is not ('\r' or '\n') && (At(text, start + length).Kind & Kind.Letter) != 0)
            return Run(text, start + length, Kind.Letter);
        if (kind == Kind.Number)
            return Digits(text, start);

        var first = text[start] == ' ' ? start + 1 : start;
        if ((At(text, first).Kind & Kind.Punctuation) != 0)
        {
            var after = Run(text, first, Kind.Punctuation);
            while (after < text.Length && text[after] is '\r' or '\n')
                after++;
            return after;
        }

        var end = Run(text, start, Kind.Space);
        return rule == Split.Cl100k && end == text.Length ? end : Spaces(text, start, end);
    }

    // [^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?|
    // [^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?|
    // \p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n/]*|\s*[\r\n]+|\s+(?!\S)|\s+
    private static int O200k(ReadOnlySpan<char> text, int start)
    {
        var (kind, length) = At(text, start);

        // Where a word would start after the one character that may come before it. A mark can be that character or the
        // start of the word itself, so both are tried.
        var prefixed = (kind & (Kind.Letter | Kind.Number)) == 0 && text[start] is not ('\r' or '\n') ? start + length : -1;

        var word = prefixed >= 0 ? WordWithTail(text, prefixed) : -1;
        if (word < 0)
            word = WordWithTail(text, start);
        // The second expression. It is reached only when no tail follows, so the word is its head alone.
        if (word < 0 && prefixed >= 0 && (At(text, prefixed).Kind & Kind.Head) != 0)
            word = Run(text, prefixed, Kind.Head);
        if (word < 0 && (kind & Kind.Head) != 0)
            word = Run(text, start, Kind.Head);
        if (word >= 0)
            return word + Contraction(text, word, ignoreCase: true);

        if (kind == Kind.Number)
            return Digits(text, start);

        var first = text[start] == ' ' ? start + 1 : start;
        if ((At(text, first).Kind & Kind.Punctuation) != 0)
        {
            var after = Run(text, first, Kind.Punctuation);
            while (after < text.Length && text[after] is '\r' or '\n' or '/')
                after++;
            return after;
        }

        return Spaces(text, start, Run(text, start, Kind.Space));
    }

    /// <summary>
    /// The end of <c>Head*Tail+</c> from a place, or -1. The head takes all it can and then gives back until a tail can
    /// follow: a lower-case letter right after it, or else its own last character that is also a tail.
    /// </summary>
    private static int WordWithTail(ReadOnlySpan<char> text, int at)
    {
        var last = -1;
        var (kind, length) = At(text, at);
        while ((kind & Kind.Head) != 0)
        {
            at += length;
            if ((kind & Kind.Tail) != 0)
                last = at;
            (kind, length) = At(text, at);
        }
        return kind == Kind.Lower ? Run(text, at, Kind.Tail) : last;
    }

    /// <summary><c>\s*[\r\n]+|\s+(?!\S)|\s+</c>, given where the white space starting here ends.</summary>
    private static int Spaces(ReadOnlySpan<char> text, int start, int end)
    {
        var newline = text[start..end].LastIndexOfAny('\r', '\n');
        if (newline >= 0)
            return start + newline + 1;
        return end == text.Length ? end : LeavingLast(start, end);
    }

    /// <summary>
    /// <c>\s+(?!\S)</c> before something else: all the white space but the last character, which goes with what follows. A
    /// single one is a piece of its own.
    /// </summary>
    private static int LeavingLast(int start, int end) => end - start > 1 ? end - 1 : end;

    /// <summary><c>\p{N}{1,3}</c>.</summary>
    private static int Digits(ReadOnlySpan<char> text, int at)
    {
        for (var count = 0; count < 3; count++)
        {
            var (kind, length) = At(text, at);
            if (kind != Kind.Number)
                break;
            at += length;
        }
        return at;
    }

    /// <summary>The length of <c>'s</c>, <c>'ll</c> and the like at a place, or 0.</summary>
    private static int Contraction(ReadOnlySpan<char> text, int at, bool ignoreCase)
    {
        if (at + 1 >= text.Length || text[at] != '\'')
            return 0;

        var first = text[at + 1];
        var second = at + 2 < text.Length ? text[at + 2] : '\0';
        if (ignoreCase)
            (first, second) = (Fold(first), Fold(second));

        if (first is 's' or 'd' or 'm' or 't')
            return 2;
        return (first, second) is ('l', 'l') or ('v', 'e') or ('r', 'e') ? 3 : 0;
    }

    /// <summary>
    /// The small letter a letter of a contraction matches without regard to case. Unicode's case folding also makes the
    /// long s, U+017F, an s; none of the other letters here has such a second form.
    /// </summary>
    private static char Fold(char c) => c == '\u017F' ? 's' : char.IsAsciiLetterUpper(c) ? (char)(c | 0x20) : c;

    /// <summary>Where the run of characters of these kinds starting at a place ends.</summary>
    private static int Run(ReadOnlySpan<char> text, int at, Kind kinds)
    {
        while (true)
        {
            var (kind, length) = At(text, at);
            if ((kind & kinds) == 0)
                return at;
            at += length;
        }
    }

    /// <summary>The kind of the code point at a place, and how many UTF-16 units it takes.</summary>
    private static (Kind Kind, int Length) At(ReadOnlySpan<char> text, int at)
    {
        if (at >= text.Length)
            return (Kind.None, 0);

        // Half a pair gives U+FFFD and a length of 1.
        Rune.DecodeFromUtf16(text[at..], out var rune, out var length);

        // Rune's white space is Unicode's White_Space, which is what \s is to tiktoken's regex.
        if (Rune.IsWhiteSpace(rune))
            return (Kind.Space, length);

        var kind = Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.TitlecaseLetter => Kind.Upper,
            UnicodeCategory.LowercaseLetter => Kind.Lower,
            UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter => Kind.Caseless,
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark => Kind.Mark,
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber => Kind.Number,
            _ => Kind.Other
        };
        return (kind, length);
    }
}
