using HPD.TUI.Views;
using HPD.TUI.Rendering;

namespace HPD.TUI.Tests;

public sealed class AnnotatedSourceViewTests
{
    [Fact]
    public void Render_MultipleAnnotationsUseOneAlignedGutter()
    {
        var rendered = Render(new(
            "Program.cs",
            "csharp",
            [
                new([
                    Line(17, "foreach (var price in prices)", []),
                    Line(18, "total += price;", [
                        new("▶", SourceAnnotationTone.Current),
                        new("●", SourceAnnotationTone.Success)
                    ], emphasis: SourceLineEmphasis.Current),
                    Line(19, "}", [])
                ])
            ]));

        Assert.Contains("17    foreach", rendered);
        Assert.Contains("18 ▶● total += price;", rendered);
        Assert.Contains("19    }", rendered);
    }

    [Fact]
    public void Render_TrailingConditionMovesToContinuationAtNarrowWidth()
    {
        var rendered = Render(new(
            "Program.cs",
            "csharp",
            [
                new([
                    Line(
                        27,
                        "total -= discount;",
                        [new("◆", SourceAnnotationTone.Information)],
                        "when price < 0")
                ])
            ]),
            width: 24);

        var lines = rendered.Split('\n');
        Assert.True(lines.Length > 1);
        Assert.Contains("27 ◆ total -= discount;", lines[0]);
        Assert.Contains("when price < 0", rendered);
        Assert.Equal(1, rendered.Count(static character => character == '◆'));
    }

    [Fact]
    public void Render_WideUnicodeWrapsWithoutRepeatingLineNumberOrMarker()
    {
        var rendered = Render(new(
            "unicode.cs",
            "csharp",
            [
                new([
                    Line(
                        120,
                        "var 結果 = \"非常に長い値\";",
                        [new("●", SourceAnnotationTone.Success)])
                ])
            ]),
            width: 20);

        Assert.Contains("120 ●", rendered);
        Assert.Equal(1, rendered.Count(static character => character == '●'));
        Assert.True(rendered.Split('\n').Length > 1);
    }

    [Fact]
    public void Render_ExpandsTabsAtStableFourColumnStops()
    {
        var rendered = Render(new(
            "Program.cs",
            "csharp",
            [
                new([
                    Line(22, "\tvar destination = value;", []),
                    Line(23, "\t\treturn destination;", [
                        new("●", SourceAnnotationTone.Success)
                    ], emphasis: SourceLineEmphasis.Subtle)
                ])
            ]));

        Assert.Contains("22       var destination = value;", rendered);
        Assert.Contains("23 ●         return destination;", rendered);
        Assert.DoesNotContain("\t", rendered);
    }

    [Fact]
    public void Render_WrappedAnnotationDoesNotExtendSourceHighlightBand()
    {
        var ansi = RenderAnsi(new(
            "Program.cs",
            "csharp",
            [
                new([
                    Line(
                        23,
                        "\tvar status = left.TryMul(",
                        [new("○", SourceAnnotationTone.Warning)],
                        "added · pending until debugging starts",
                        SourceLineEmphasis.Warning)
                ])
            ]),
            width: 34);

        var rows = ansi.Split('\n');
        Assert.True(rows.Length > 1);
        Assert.DoesNotContain("48;2;72;58;24", rows[^1]);
    }

    [Fact]
    public void Render_HighlightBandIncludesLineNumberAndMarkerGutter()
    {
        var row = RenderAnsi(new(
            "Program.cs",
            "csharp",
            [
                new([
                    Line(
                        21,
                        "        var value = 42;",
                        [new("●", SourceAnnotationTone.Success)],
                        emphasis: SourceLineEmphasis.Subtle)
                ])
            ])).Split('\n')[0];

        var background = row.IndexOf("48;2;32;34;40", StringComparison.Ordinal);
        var lineNumber = row.IndexOf("21", StringComparison.Ordinal);
        Assert.True(background >= 0);
        Assert.True(lineNumber > background);
    }

    [Fact]
    public void Render_TruncationIsExplicit()
    {
        var rendered = Render(new(
            "Program.cs",
            "csharp",
            [new([Line(18, "total += price;", [])])],
            Truncated: true,
            TruncationReason: "additional breakpoint context omitted"));

        Assert.Contains("⋮ additional breakpoint context omitted", rendered);
    }

    [Fact]
    public void Render_KnownLanguageHighlightsKeywordStringAndNumber()
    {
        var ansi = RenderAnsi(new(
            "Program.cs",
            "csharp",
            [
                new([
                    Line(1, "public int Count = 42; string Name = \"item\";", [])
                ])
            ]));

        Assert.Contains("38;2;120;170;255", ansi);
        Assert.Contains("38;2;210;175;95", ansi);
        Assert.Contains("38;2;120;190;140", ansi);
    }

    [Theory]
    [InlineData("Program.cs", "csharp")]
    [InlineData("worker.py", "python")]
    [InlineData("main.go", "go")]
    [InlineData("Cargo.toml", "toml")]
    [InlineData("README", null)]
    public void LanguageClassifier_UsesPathExtension(string path, string? expected)
        => Assert.Equal(expected, SourceLanguage.FromPath(path));

    private static AnnotatedSourceLine Line(
        int number,
        string text,
        IReadOnlyList<SourceAnnotation> annotations,
        string? trailing = null,
        SourceLineEmphasis emphasis = SourceLineEmphasis.None)
        => new(number, text, annotations, trailing, emphasis);

    private static string Render(
        AnnotatedSourceDocument document,
        int width = 80,
        int height = 30)
        => TuiCapture.RenderToString(
            new AnnotatedSourceView(document),
            width,
            height,
            trimTrailingBlankLines: true);

    private static string RenderAnsi(
        AnnotatedSourceDocument document,
        int width = 80,
        int height = 30)
        => TuiCapture.RenderToAnsi(
            new AnnotatedSourceView(document),
            width,
            height);
}
