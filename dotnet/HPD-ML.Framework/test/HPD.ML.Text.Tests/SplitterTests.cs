namespace HPD.ML.Text.Tests;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

public class SplitterTests
{
    private static List<Range> Ranges(string text, Split rule)
    {
        var pieces = new List<Range>();
        Splitter.Cut(text, rule, pieces);
        return pieces;
    }

    private static string[] Pieces(string text, Split rule) => [.. Ranges(text, rule).Select(piece => text[piece])];

    /// <summary>
    /// What Python's <c>regex</c> gives for the four expressions over many hard texts; <c>Data/make_split_golden.py</c>
    /// wrote the file.
    /// </summary>
    [Theory]
    [InlineData(Split.Gpt2, 1)]
    [InlineData(Split.Cl100k, 2)]
    [InlineData(Split.O200k, 3)]
    [InlineData(Split.Llama3, 4)]
    public void CutsAsTheRegularExpressionDoes(Split rule, int field)
    {
        var cases = 0;
        foreach (var line in File.ReadLines(Golden()))
        {
            var fields = line.Split('\t');
            var text = Regex.Replace(fields[0], @"\\u([0-9A-F]{4})",
                escape => ((char)int.Parse(escape.Groups[1].Value, NumberStyles.HexNumber)).ToString());
            var lengths = Ranges(text, rule).Select(piece => piece.GetOffsetAndLength(text.Length).Length);
            var got = string.Join(',', lengths);
            Assert.True(fields[field] == got, $"Case {cases + 1}, {fields[0]}: expected {fields[field]}, got {got}.");
            Assert.Equal(text, string.Concat(Pieces(text, rule)));
            cases++;
        }
        Assert.True(cases > 500);
    }

    private static string Golden([CallerFilePath] string here = "")
        => Path.Combine(Path.GetDirectoryName(here)!, "Data", "split_golden.txt");

    [Theory]
    [InlineData(Split.Gpt2)]
    [InlineData(Split.Cl100k)]
    [InlineData(Split.O200k)]
    [InlineData(Split.Llama3)]
    public void LettersAboveTheBasicPlane_AreLetters(Split rule)
        => Assert.Equal(["ab\U00020000\U00020001", "!?", " cd"], Pieces("ab\U00020000\U00020001!? cd", rule));

    [Fact]
    public void Contractions_IgnoreCaseExceptInGpt2()
    {
        Assert.Equal(["IT", "'", "S"], Pieces("IT'S", Split.Gpt2));
        Assert.Equal(["IT", "'S"], Pieces("IT'S", Split.Cl100k));
        Assert.Equal(["'\u017f", " x"], Pieces("'\u017f x", Split.Llama3)); // The long s counts as an s.
        Assert.Equal(["IT'S"], Pieces("IT'S", Split.O200k)); // There it stays with its word.
    }

    [Fact]
    public void WhiteSpaceAtTheEnd_IsCutAsEachRuleDoes()
    {
        Assert.Equal(["a", "\n  "], Pieces("a\n  ", Split.Gpt2));
        Assert.Equal(["a", "\n  "], Pieces("a\n  ", Split.Cl100k));
        Assert.Equal(["a", "\n", "  "], Pieces("a\n  ", Split.O200k));
        Assert.Equal(["a", "\n", "  "], Pieces("a\n  ", Split.Llama3));
    }

    [Fact]
    public void AnUnknownRule_IsRefused()
        => Assert.Throws<ArgumentOutOfRangeException>(() => Ranges("a", (Split)4));
}
