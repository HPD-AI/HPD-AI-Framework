using System.Text.Json;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>A model is shown what its agent can do, and no more: what it sees and is refused, it tries.</summary>
public sealed class OfferedTests(ITestOutputHelper output)
{
    private static readonly OfferedInput All = new(true, true, true, true, ["shop", "code"], ["chrome", "firefox"]), None = new(false, false, false, false, [], []);

    private static string Shown(OfferedInput offered, string tool = "BrowserAct", InputSchemaMode mode = InputSchemaMode.Full) =>
        ((Microsoft.Extensions.AI.AIFunctionDeclaration)new ModelFacingTools().Apply(new() { Tools = [offered.Of(ContractTests.Function(tool))] }, new() { ToolInputs = new ToolInputSettings().Use(mode, tool) }, null).Tools![0]).JsonSchema.GetRawText();

    [Fact]
    public void Everything_is_shown_to_who_can_do_everything()
    {
        var schema = Shown(All);
        foreach (var name in new[] { "script", "handOver", "files", "secret", "capture", "browser" }) schema.Should().Contain($"\"{name}\"");
        schema.Should().Contain("""["shop","code"]""").And.Contain("""["chrome","firefox"]""");
    }

    [Theory]
    [InlineData(InputSchemaMode.Full)]
    [InlineData(InputSchemaMode.Compact)]
    public void What_an_agent_cannot_do_is_not_shown(InputSchemaMode mode)
    {
        var (all, none) = (Shown(All, mode: mode), Shown(None, mode: mode));
        output.WriteLine($"{all.Length} and {none.Length}\n{none}");
        none.Should().NotMatchRegex(@"\b(script|handOver|files|secret|capture|browser\??:)\b");
        foreach (var still in new[] { "navigate", "click", "fill", "value", "checked", "collect", "answerDialog", "send" }) none.Should().Contain(still);
        none.Length.Should().BeLessThan(all.Length);
    }

    [Theory]
    [InlineData("script")]
    [InlineData("handOver")]
    [InlineData("files")]
    [InlineData("secret")]
    public void Each_is_shown_by_itself(string name)
    {
        var one = None with { Scripts = name == "script", HandOver = name == "handOver", Files = name == "files", Secrets = name == "secret" ? ["shop"] : [] };
        foreach (var other in new[] { "script", "handOver", "files", "secret" }) Shown(one).Contains($"\"{other}\"").Should().Be(other == name, other);
    }

    [Fact]
    public void It_is_the_same_tool_each_time()
    {
        var act = ContractTests.Function("BrowserAct");
        None.Of(act).Should().BeSameAs(new OfferedInput(false, false, false, false, [], []).Of(act)).And.BeSameAs(None.Of(None.Of(act)));
        // And takes what it took.
        None.Of(act).ArgumentBinder!(JsonDocument.Parse("""{"steps":[{"step":"script","code":"1"}]}""").RootElement).Errors.Should().BeEmpty();
    }
}
