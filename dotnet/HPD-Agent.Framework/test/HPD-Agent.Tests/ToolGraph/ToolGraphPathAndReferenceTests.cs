using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

public sealed class ToolGraphPathAndReferenceTests
{
    private static ToolGraphPath Parse(string text)
    {
        Assert.True(ToolGraphPath.TryParse(text, out var path, out var issue), issue?.Message);
        return path!;
    }

    private static string Describe(ToolGraphPath path) =>
        path.Scope + "|" + string.Join(",", path.Segments.Select(static s => s.Quoted ? $"q:{s.Name}" : s.Name is null ? $"i:{s.Index}" : s.Index is { } i ? $"n/i:{s.Name}" : $"n:{s.Name}"));

    [Theory]
    [InlineData("found", "found|")]
    [InlineData("found.items.0.id", "found|n:items,n/i:0,n:id")]
    [InlineData("found.items[0].id", "found|n:items,i:0,n:id")]
    [InlineData("found[0]", "found|i:0")]
    [InlineData("found.items[2][3]", "found|n:items,i:2,i:3")]
    [InlineData("found.meta[\"content-type\"]", "found|n:meta,q:content-type")]
    [InlineData("found[\"a\"][\"b\"].c", "found|q:a,q:b,n:c")]
    [InlineData("found[\"a\\\"b\"]", "found|q:a\"b")]
    [InlineData("found[\"a\\\\b\"]", "found|q:a\\b")]
    [InlineData("found[\"a.b[0]\"]", "found|q:a.b[0]")]
    [InlineData("found[\"0\"]", "found|q:0")]
    [InlineData("item.x.y", "item|n:x,n:y")]
    [InlineData("[\"my-step\"].x", "my-step|n:x")]
    [InlineData("next_cursor.x-y", "next_cursor|n:x-y")]
    public void Parse_AcceptsTheSyntaxWithAnOpaqueFirstSegment(string text, string expected)
    {
        var path = Parse(text);
        Assert.Equal(text, path.Text);
        Assert.Equal(expected, Describe(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".a")]
    [InlineData("a.")]
    [InlineData("a..b")]
    [InlineData("a.[0]")]
    [InlineData("[0].a")]
    [InlineData("a[]")]
    [InlineData("a[x]")]
    [InlineData("a[-1]")]
    [InlineData("a[0")]
    [InlineData("a[0]b")]
    [InlineData("a[\"x]")]
    [InlineData("a[\"\"]")]
    [InlineData("a[\"x\"")]
    [InlineData("a[\"x\\n\"]")]
    [InlineData("a[\"x\"]y")]
    [InlineData("a]b")]
    [InlineData("a.b\"c")]
    [InlineData("a{b}")]
    [InlineData("a[99999999999]")]
    public void Parse_RejectsInvalidFormsWithAStableCode(string text)
    {
        Assert.False(ToolGraphPath.TryParse(text, out var path, out var issue));
        Assert.Null(path);
        Assert.Equal("invalid_path", issue!.Code);
        Assert.Contains(text.Length == 0 ? "must start" : "'" + text + "'", issue.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("items[0].url", "n:items,i:0,n:url")]
    [InlineData("[1].steps[0]", "i:1,n:steps,i:0")]
    [InlineData("items.0", "n:items,n/i:0")]
    [InlineData("a[\"x-y\"].b", "n:a,q:x-y,n:b")]
    public void ParseRelative_AllowsTheEmptyPathAndALeadingIndex(string text, string expected)
    {
        Assert.True(ToolGraphPath.TryParseRelative(text, out var path, out _));
        Assert.Equal("|" + expected, Describe(path!));
    }

    [Fact]
    public void ParseRelative_RejectsInvalidForms()
    {
        Assert.False(ToolGraphPath.TryParseRelative("items[x]", out _, out var issue));
        Assert.Equal("invalid_path", issue!.Code);
    }

    private static ToolGraphString ParseString(string text)
    {
        Assert.True(ToolGraphString.TryParse(text, out var value, out var issue), issue?.Message);
        return value!;
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("found.items")]
    [InlineData("found.items[0].id")]
    [InlineData("$")]
    [InlineData("$ {a}")]
    [InlineData("{a}")]
    [InlineData("cost: $5")]
    public void Strings_WithoutAReferenceAreLiterals(string text)
    {
        var literal = Assert.IsType<ToolGraphString.Literal>(ParseString(text));
        Assert.Equal(text, literal.Text);
        Assert.Empty(literal.Paths);
    }

    [Fact]
    public void ExactlyOneReference_IsAWholeReference()
    {
        var whole = Assert.IsType<ToolGraphString.WholeReference>(ParseString("${open.items[0].id}"));
        Assert.Equal("open", whole.Path.Scope);
        Assert.Equal(3, whole.Path.Segments.Count);
        Assert.Equal("open.items[0].id", Assert.Single(whole.Paths).Text);
        Assert.IsType<ToolGraphString.WholeReference>(ParseString("${item}"));
    }

    [Fact]
    public void ReferencesAmongText_AreATemplateWithEveryPath()
    {
        var template = Assert.IsType<ToolGraphString.Template>(ParseString("Found ${a.total} in ${b.name} and ${a.total}!"));
        Assert.Equal(
            ["Found ", "${a.total}", " in ", "${b.name}", " and ", "${a.total}", "!"],
            template.Parts.Select(static part => part.Text ?? "${" + part.Reference!.Text + "}"));
        Assert.Equal(["a.total", "b.name", "a.total"], template.Paths.Select(static path => path.Text));

        Assert.IsType<ToolGraphString.Template>(ParseString("${a.x}${b.y}"));
        Assert.IsType<ToolGraphString.Template>(ParseString(" ${a.x}"));
    }

    [Theory]
    [InlineData("$${a}", "${a}")]
    [InlineData("price $${x} and $${y}", "price ${x} and ${y}")]
    [InlineData("$${", "${")]
    [InlineData("$$${a}", "$${a}")]
    public void DollarDollarBrace_WritesALiteralBraceAndMakesNoReference(string text, string expected)
    {
        var literal = Assert.IsType<ToolGraphString.Literal>(ParseString(text));
        Assert.Equal(expected, literal.Text);
    }

    [Fact]
    public void EscapesAndReferencesMix()
    {
        var template = Assert.IsType<ToolGraphString.Template>(ParseString("$${a} is ${b.c}"));
        Assert.Equal("${a} is ", template.Parts[0].Text);
        Assert.Equal("b.c", template.Parts[1].Reference!.Text);
    }

    [Fact]
    public void BracesInsideAQuotedNameDoNotEndTheReference()
    {
        var whole = Assert.IsType<ToolGraphString.WholeReference>(ParseString("${a[\"}\"].b}"));
        Assert.Equal("}", whole.Path.Segments[0].Name);
    }

    [Theory]
    [InlineData("${a.b", "invalid_reference")]
    [InlineData("text ${", "invalid_reference")]
    [InlineData("${}", "invalid_reference")]
    [InlineData("${  }", "invalid_reference")]
    [InlineData("${a${b}}", "invalid_path")]
    [InlineData("${a..b}", "invalid_path")]
    [InlineData("${[0]}", "invalid_path")]
    [InlineData("${a[x]}", "invalid_path")]
    public void MalformedReferences_HaveStableCodes(string text, string code)
    {
        Assert.False(ToolGraphString.TryParse(text, out var value, out var issue));
        Assert.Null(value);
        Assert.Equal(code, issue!.Code);
    }
}
