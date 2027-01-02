using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>The steps of HPD's own actions: filled in, each must be a command its protocol accepts.</summary>
public class StepTests
{
    /// <summary>A value of the kind the harness will have, for every name the steps use.</summary>
    private static readonly Dictionary<string, object?> Values = new()
    {
        ["url"] = "https://example.com/", ["tab"] = "T1", ["frame"] = "F1", ["dialog_frame"] = "F1", ["target"] = "T1", ["context"] = "C1", ["entry"] = 3, ["event"] = "log.entryAdded",
        ["x"] = 10, ["y"] = 20, ["at_x"] = 11, ["at_y"] = 21, ["to_x"] = 30, ["to_y"] = 40, ["dx"] = 0, ["dy"] = 300, ["width"] = 50, ["height"] = 40, ["n"] = 2,
        ["scale"] = 1, ["mobile"] = false, ["duration"] = 100, ["modifiers"] = 2, ["value"] = "ada", ["text"] = "a", ["character"] = "é", ["key"] = "a", ["code"] = "KeyA", ["vk"] = 65,
        ["location"] = 0, ["commands"] = new[] { "selectAll" }, ["files"] = new[] { "/work/a.txt" }, ["accept"] = true, ["function"] = "() => 1", ["world"] = 4, ["page_world"] = 5,
        ["whole"] = true, ["folder"] = "/work", ["origin"] = "viewport", ["element"] = "E1", ["node"] = 7, ["object"] = "O1", ["format"] = "png", ["type"] = "image/png", ["carried"] = System.Text.Json.JsonDocument.Parse("""{"items":[],"dragOperationsMask":1}""").RootElement, ["request"] = "R1", ["collector"] = "K1", ["intercept"] = "I1",
    };

    private static Dictionary<string, object?> For(BrowserProtocol protocol, SendStep step)
    {
        var cdp = protocol == BrowserProtocol.Cdp;
        // Buttons and arguments are written differently in the two protocols.
        return new(Values)
        {
            ["button"] = cdp ? "left" : 0,
            ["arguments"] = Json(cdp ? """[{"value":"{}"}]""" : """[{"type":"string","value":"{}"}]"""),
            ["code"] = step.Method is "Runtime.evaluate" or "script.evaluate" ? "1 + 1" : "KeyA",
        };
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    public static TheoryData<string, string, string, string> Sends()
    {
        var data = new TheoryData<string, string, string, string>();
        foreach (var protocol in Enum.GetValues<BrowserProtocol>())
        {
            void Add(string from, IEnumerable<Step> steps)
            {
                foreach (var s in steps.OfType<SendStep>()) data.Add(protocol.ToString(), from, s.Method, s.Params);
            }
            foreach (var a in Enum.GetValues<BrowserAction>()) foreach (var r in BrowserActions.For(a).Routes) Add(a.Token(), r.Steps(protocol));
            foreach (var w in Enum.GetValues<SessionWork>()) Add(w.Token(), BrowserActions.For(w, protocol));
        }
        return data;
    }

    [Theory, MemberData(nameof(Sends))]
    public void Every_step_is_a_command_its_protocol_accepts(string protocol, string from, string method, string template)
    {
        var p = Enum.Parse<BrowserProtocol>(protocol);
        var catalog = CommandCatalog.For(p);
        var step = new SendStep(method, template, StepTarget.Tab);
        var command = catalog.Find(method);
        command.Should().NotBeNull($"{from} sends it");

        foreach (var optional in new[] { true, false })       // with all values, and with only those it needs
        {
            var values = For(p, step);
            if (!optional)
            {
                var needs = StepTemplate.Needs(template).ToHashSet();
                foreach (var name in values.Keys.Where(k => !needs.Contains(k)).ToArray()) values.Remove(name);
            }
            var filled = Json(Encoding.UTF8.GetString(StepTemplate.Fill(template, values)));
            filled.GetRawText().Should().NotContain("$").And.NotContain("?\"");
            // The harness's own steps use commands a raw one may not; their form is checked all the same.
            var problems = catalog.CheckForm(command!, filled);
            problems.Should().BeEmpty($"{from}: {filled.GetRawText()}");
        }
    }

    [Fact]
    public void Every_action_has_steps_or_another_action_in_both_protocols()
    {
        foreach (var a in Enum.GetValues<BrowserAction>())
        {
            var rule = BrowserActions.For(a);
            rule.Routes.Should().NotBeEmpty();
            rule.Routes.Count(r => r.Css is null).Should().Be(1, $"one route of {a} is for what no other is for");
            foreach (var r in rule.Routes)
                if (r.Uses is null) { r.Cdp.Should().NotBeEmpty(); r.Bidi.Should().NotBeEmpty(); }
        }
    }

    [Fact]
    public void A_value_of_any_kind_is_filled_in()
    {
        var filled = StepTemplate.Fill("""{"a":"$a","b":["$b",1,"text"],"c":{"d":"$c"}}""", new Dictionary<string, object?> { ["a"] = true, ["b"] = 1.5, ["c"] = new[] { "x" } });
        Encoding.UTF8.GetString(filled).Should().Be("""{"a":true,"b":[1.5,1,"text"],"c":{"d":["x"]}}""");
    }

    [Fact]
    public void What_has_no_value_is_left_out_or_refused()
    {
        var none = new Dictionary<string, object?>();
        Encoding.UTF8.GetString(StepTemplate.Fill("""{"a":1,"b":"$b?","clip?":{"x":"$x","y":2}}""", none)).Should().Be("""{"a":1}""");
        Encoding.UTF8.GetString(StepTemplate.Fill("""{"clip?":{"x":"$x","y":2}}""", new Dictionary<string, object?> { ["x"] = 5 })).Should().Be("""{"clip":{"x":5,"y":2}}""");
        var fill = () => StepTemplate.Fill("""{"b":"$b"}""", none);
        fill.Should().Throw<KeyNotFoundException>().WithMessage("*'b'*");
    }

    [Fact]
    public void A_text_that_looks_like_a_name_is_not_filled_in_again() =>
        Encoding.UTF8.GetString(StepTemplate.Fill("""{"a":"$a"}""", new Dictionary<string, object?> { ["a"] = "$b" })).Should().Be("""{"a":"$b"}""");
}
