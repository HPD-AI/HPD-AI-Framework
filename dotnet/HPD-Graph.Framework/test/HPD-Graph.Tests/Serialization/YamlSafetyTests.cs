using System.Text.Json;
using HPD.Serialization;
using Xunit;

namespace HPD.Graph.Tests.Serialization;

/// <summary>
/// A YAML file made to do harm is refused with an error. Without the checks each of these ends the process, which no
/// test can catch: a failure here shows as a crashed test run.
/// </summary>
public class YamlSafetyTests
{
    [Theory]
    [InlineData("a: &a [*a]")]
    [InlineData("a: &a\n  b: *a")]
    [InlineData("a: &a\n  b: [1, { c: *a }]")]
    [InlineData("? &a [*a]\n: 1")]
    public void AValueThatContainsItself_IsRefused(string yaml) =>
        Assert.Throws<JsonException>(() => HpdConfigSerializer.ParseYamlToJsonNode(yaml));

    [Fact]
    public void AliasesThatStandForMillionsOfValues_AreRefused()
    {
        var error = Assert.Throws<JsonException>(() => HpdConfigSerializer.ParseYamlToJsonNode(Aliases(levels: 9, uses: 10)));

        Assert.Contains("aliases", error.Message);
    }

    [Theory(Timeout = 20_000)]
    [InlineData("? *a19\n: 1")]
    [InlineData("? [*a19]\n: 1")]
    [InlineData("b:\n  - { x: 1, ? { y: *a19 } : 1 }")]
    public async Task AKeyThatStandsForMillionsOfValues_IsRefusedBeforeItIsLoaded(string yaml)
    {
        var error = await Task.Run(() => Assert.Throws<JsonException>(
            () => HpdConfigSerializer.ParseYamlToJsonNode(Aliases(levels: 19, uses: 10) + yaml)));

        Assert.Contains("keys must be", error.Message);
    }

    [Fact]
    public void AnAliasOfText_CanBeAKey()
    {
        var json = HpdConfigSerializer.ParseYamlToJsonNode("name: &n price\nof: { *n : 1, tax: [2, { *n : 3 }] }");

        Assert.Equal("""{"name":"price","of":{"price":1,"tax":[2,{"price":3}]}}""", json!.ToJsonString());
    }

    [Theory]
    [InlineData("a: 1\nb:\n  c: 2", HpdConfigFormat.Yaml, 3, 3)]
    [InlineData("{\"a\": 1,\n \"b\": {\n  \"c\": 2}}", HpdConfigFormat.Json, 3, 3)]
    public void Locations_CountFromOne(string text, HpdConfigFormat format, long line, long column) =>
        Assert.Equal(new HpdConfigSourceLocation(line, column), HpdConfigSerializer.ParseDocument(text, format).Locations["b.c"]);

    [Fact]
    public void AliasesNestedVeryDeep_AreRefused()
    {
        var error = Assert.Throws<JsonException>(() => HpdConfigSerializer.ParseYamlToJsonNode(Aliases(levels: 20_000, uses: 1)));

        Assert.Contains("nested", error.Message);
    }

    [Fact]
    public void BracketsNestedVeryDeep_AreRefused() =>
        Assert.ThrowsAny<Exception>(() => HpdConfigSerializer.ParseYamlToJsonNode(new string('[', 50_000) + new string(']', 50_000)));

    [Fact]
    public void OrdinaryAliases_AreWrittenOut()
    {
        var json = HpdConfigSerializer.ParseYamlToJsonNode("base: &base { retries: 3, tags: [a, b] }\nfirst: *base\nsecond: [*base, *base]");

        const string value = """{"retries":3,"tags":["a","b"]}""";
        Assert.Equal($$"""{"base":{{value}},"first":{{value}},"second":[{{value}},{{value}}]}""", json!.ToJsonString());
    }

    private static string Aliases(int levels, int uses)
    {
        var yaml = new System.Text.StringBuilder("a0: &a0 [x]\n");
        for (var level = 1; level <= levels; level++)
            yaml.Append($"a{level}: &a{level} [{string.Join(", ", Enumerable.Repeat($"*a{level - 1}", uses))}]\n");
        return yaml.ToString();
    }
}
