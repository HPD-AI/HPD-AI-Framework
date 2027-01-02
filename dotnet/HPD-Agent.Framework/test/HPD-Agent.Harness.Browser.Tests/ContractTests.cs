using Microsoft.Extensions.AI;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Serialization;
using HPD.Agent.ToolHarness;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>What the model is shown and may send, and what comes back: the contract, without a browser.</summary>
public class ContractTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>As an agent has it that says nothing of the browser.</summary>
    internal static readonly IConfig<BrowserHarnessConfig> Settled = new Defaults();

    private sealed class Defaults : IConfig<BrowserHarnessConfig>
    {
        public BrowserHarnessConfig AgentDefaults => new();
        public BrowserHarnessConfig For(IConfigContext context) => AgentDefaults;
        public TConfig Middleware<TConfig>(IConfigContext context, string identity) where TConfig : class => throw new NotSupportedException();
    }

    private static readonly IReadOnlyList<HPDAIFunctionFactory.HPDAIFunction> Functions = Build();

    private static IReadOnlyList<HPDAIFunctionFactory.HPDAIFunction> Build()
    {
        var config = new AgentConfig { Name = "browser" }.WithToolHarness<BrowserToolHarness>();
        var runtime = new AgentRuntimeBuilder().BuildAsync().GetAwaiter().GetResult();
        var build = new AgentInstanceBuilder(config, runtime, "browser", sourceDirectory: null);
        build.ResolveConfigToolHarnesses();
        return [.. build._selectedToolHarnessFactories.Single(static f => f.Name == nameof(BrowserToolHarness)).CreateFunctions(new BrowserToolHarness(Settled), null, null).Cast<HPDAIFunctionFactory.HPDAIFunction>()];
    }

    internal static HPDAIFunctionFactory.HPDAIFunction Function(string name) => Functions.Single(f => f.Name == name);

    /// <summary>Steps as a model writes them.</summary>
    internal static IReadOnlyList<BrowserStep> Steps(string json)
    {
        var read = Function("BrowserAct").ArgumentBinder!(JsonDocument.Parse($$"""{"steps":[{{json}}]}""").RootElement);
        return read.Errors is [var wrong, ..] ? throw new ArgumentException($"{wrong.Property}: {wrong.ErrorMessage}") : (IReadOnlyList<BrowserStep>)read.Value!.GetType().GetProperty("steps")!.GetValue(read.Value)!;
    }

    /// <summary>A call as a model writes it, read by the harness's own reading of it.</summary>
    private static async Task<JsonElement> CallAsync(string name, string json)
    {
        var read = Function(name).ArgumentBinder!(JsonDocument.Parse(json).RootElement);
        if (read.Errors is [var refused, ..]) throw new ArgumentException($"{refused.Property}: {refused.ErrorCode} {refused.ErrorMessage}");
        var given = read.Value!;
        T Get<T>(string member) => (T)given.GetType().GetProperty(member)!.GetValue(given)!;
        var harness = new BrowserToolHarness(Settled);
        return name switch
        {
            // What is right needs a browser.
            "BrowserAct" when Get<IReadOnlyList<BrowserStep>>("steps") is { Count: > 0 } steps && StepChecks.Of(steps).Count == 0 =>
                JsonSerializer.SerializeToElement(new BrowserActResult { Ok = true, Steps = [.. steps.Select(static s => new StepAnswer { Step = BrowserToolHarness.NameOf(s), Effect = Effects.NotRun })] }, HpdAgentJsonUtilities.DefaultOptions),
            "BrowserAct" => JsonSerializer.SerializeToElement(await harness.BrowserActAsync(Get<IReadOnlyList<BrowserStep>>("steps")), HpdAgentJsonUtilities.DefaultOptions),
            // What is right needs a browser.
            "BrowserObserve" => JsonSerializer.SerializeToElement(StepChecks.Of(Get<BrowserLook>("look")) is null ? new() { Ok = true } : await harness.BrowserObserveAsync(Get<BrowserLook>("look")), HpdAgentJsonUtilities.DefaultOptions),
            _ => JsonDocument.Parse((await harness.BrowserCaptureAsync(Get<string?>("tab"), Get<On?>("on"), Get<bool>("whole"), Get<bool>("labels"))).OfType<TextContent>().Single().Text).RootElement,
        };
    }

    [Fact]
    public void There_are_three_and_two_of_them_change_nothing()
    {
        Functions.Select(static f => f.Name).Should().BeEquivalentTo("BrowserAct", "BrowserObserve", "BrowserCapture");
        Function("BrowserAct").ReadOnly.Should().BeFalse();
        Function("BrowserAct").Replay.Should().Be(ReplayPolicy.Never);
        foreach (var name in new[] { "BrowserObserve", "BrowserCapture" })
        {
            Function(name).ReadOnly.Should().BeTrue(name);
            Function(name).Replay.Should().Be(ReplayPolicy.Idempotent, name);
        }

        foreach (var f in Functions) f.InvocationModePolicy.Should().Be(AgentInvocationModePolicy.SynchronousOnly, "nothing is wrapped for a rare long wait");
    }

    /// <summary>Another step, look or member is a choice to make, and no accident: the contract is settled.</summary>
    [Fact]
    public void The_steps_and_looks_are_these()
    {
        Names("BrowserAct", "step").Should().Equal("navigate", "click", "fill", "type", "hover", "drag", "scroll", "wait", "collect", "closeTab", "answerDialog", "handOver", "script", "send");
        Names("BrowserObserve", "action").Should().Equal("tree", "find", "text", "table", "behind");
        Members(typeof(BrowserActResult)).Should().Equal("Ok", "Steps", "Error", "Page", "Tabs", "Notes", "Picture", "View");
        Members(typeof(StepAnswer)).Should().Equal("Step", "On", "Effect", "Got", "Total", "Next", "Error");
        Members(typeof(BrowserLookResult)).Should().Equal("Ok", "Error", "Page", "Tabs", "Got", "Total", "Next", "Unread", "Notes");

        static IEnumerable<string> Members(Type type) => type.GetProperties().Where(static p => p.Name != "EqualityContract" && !p.IsDefined(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false)).Select(static p => p.Name);
        static List<string> Names(string function, string discriminator)
        {
            var found = new List<string>();
            Walk(JsonNode.Parse(Function(function).JsonSchema.GetRawText())!);
            return found;
            void Walk(JsonNode? node)
            {
                if (node is JsonArray array) foreach (var n in array) Walk(n);
                if (node is not JsonObject o) return;
                if (o["properties"]?[discriminator]?["const"] is { } name) found.Add(name.GetValue<string>());
                foreach (var (_, n) in o) Walk(n);
            }
        }
    }

    [Theory]
    [InlineData("BrowserAct", 14_000, 7_000)]
    [InlineData("BrowserObserve", 6_000, 4_000)]
    [InlineData("BrowserCapture", 3_000, 2_500)]
    public void What_it_costs_on_every_request(string name, int full, int compact)
    {
        var schema = Function(name).JsonSchema;
        output.WriteLine($"{name}: {(InputSchemaText.DescribedOnce(schema) ?? schema).GetRawText().Length} and {InputSchemaText.Shown(schema, InputSchemaMode.Compact)!.Value.GetRawText().Length}");
        (InputSchemaText.DescribedOnce(schema) ?? schema).GetRawText().Length.Should().BeInRange(1, full);
        InputSchemaText.Shown(schema, InputSchemaMode.Compact)!.Value.GetRawText().Length.Should().BeInRange(1, compact);
    }

    /// <summary>The examples of the contract's document, each as it stands there.</summary>
    [Theory]
    [InlineData("""{"step":"navigate","to":"https://shop.example"}""")]
    [InlineData("""{"step":"navigate","tab":"new","to":"https://shop.example","size":{"width":390,"height":844,"phone":true}}""")]
    [InlineData("""{"step":"navigate","to":"back"}""")]
    [InlineData("""{"step":"click","on":{"ref":"b6"}}""")]
    [InlineData("""{"step":"click","on":{"role":"button","name":"Add to cart","in":{"text":"Blue mug"}}}""")]
    [InlineData("""{"step":"click","on":{"capture":"cap-3","x":210,"y":88},"count":2,"modifiers":["primary"]}""")]
    [InlineData("""{"step":"fill","fields":[{"on":{"name":"Email"},"value":"ada@example.com"},{"on":{"name":"Gift"},"checked":true},{"on":{"name":"Colours"},"values":["Red","Blue"]},{"on":{"name":"CV"},"files":["cv.pdf"]},{"on":{"name":"Password"},"secret":"shop"}]}""")]
    [InlineData("""{"step":"type","on":{"name":"Search"},"text":"blue mug","keys":"enter"}""")]
    [InlineData("""{"step":"type","keys":"ctrl++"}""")]
    [InlineData("""{"step":"type","on":{"name":"Search"},"text":"red mug","keys":"enter","replace":true}""")]
    [InlineData("""{"step":"navigate","size":{"width":390,"height":844}}""")]
    [InlineData("""{"step":"click","on":{"ref":"b3","role":"button","name":"Pay","capture":"cap-4","x":3,"y":4}}""")]
    [InlineData("""{"step":"click","on":{"ref":"b3"},"modifiers":["Shift"]}""")]
    [InlineData("""{"step":"scroll","on":{"capture":"cap-3","x":210,"y":88},"down":-1,"modifiers":["ctrl"]}""")]
    [InlineData("""{"step":"script","on":{"ref":"b12"},"code":"return it.value"}""")]
    [InlineData("""{"step":"drag","on":{"text":"Dear"},"to":{"text":"regards"}}""")]
    [InlineData("""{"step":"scroll","down":1.5}""")]
    [InlineData("""{"step":"wait","on":{"ref":"b14","state":"disabled"},"gone":true}""")]
    [InlineData("""{"step":"wait"}""")]
    [InlineData("""{"step":"collect","on":{"ref":"b9"},"more":{"name":"Next"},"links":true,"limit":200}""")]
    [InlineData("""{"step":"closeTab","tab":"t2"}""")]
    [InlineData("""{"step":"answerDialog","accept":true}""")]
    [InlineData("""{"step":"handOver","why":"The site asks for a code from your phone."}""")]
    [InlineData("""{"step":"script","code":"return 1"}""")]
    [InlineData("""{"step":"send","method":"Emulation.setGeolocationOverride","params":{"latitude":5.6}}""")]
    public async Task A_step_as_the_contract_writes_it_is_understood(string step)
    {
        var answer = await CallAsync("BrowserAct", $$"""{"steps":[{{step}}]}""");
        answer.GetProperty("steps")[0].GetProperty("effect").GetString().Should().Be("not_run", answer.GetRawText());
        answer.GetProperty("steps")[0].GetProperty("step").GetString().Should().Be(JsonDocument.Parse(step).RootElement.GetProperty("step").GetString());
        answer.GetProperty("ok").GetBoolean().Should().BeTrue("no mistake is found in it");
    }

    [Theory]
    [InlineData("""{"step":"click","on":{}}""", "says nothing")]
    [InlineData("""{"step":"click","on":{"in":{"text":"Blue mug"}}}""", "not what")]
    [InlineData("""{"step":"click","on":{"ref":"Pay"}}""", "no ref")]
    [InlineData("""{"step":"click","on":{"capture":"cap-3","x":210}}""", "x and y")]
    [InlineData("""{"step":"click","on":{"x":1,"y":1}}""", "no picture")]
    [InlineData("""{"step":"drag","on":{"capture":"cap-3","x":1,"y":1},"to":{"capture":"cap-4","x":1,"y":1}}""", "two pictures")]
    [InlineData("""{"step":"wait","on":{"ref":"b14","state":"greyed out"},"gone":true}""", "States are")]
    [InlineData("""{"step":"wait","on":{"role":"buton"}}""", "nearest are button")]
    [InlineData("""{"step":"click","on":{"name":""}}""", "on.name is empty")]
    [InlineData("""{"step":"wait","address":""}""", "address is empty")]
    [InlineData("""{"step":"navigate"}""", "where to")]
    [InlineData("""{"step":"navigate","to":"refresh"}""", "back, forward or reload")]
    [InlineData("""{"step":"type","text":"a","replace":true}""", "replace needs on")]
    [InlineData("""{"step":"fill","fields":[{"on":{"name":"CV"},"files":[""]}]}""", "no name of a file")]
    [InlineData("""{"step":"fill","fields":[{"on":{"capture":"cap-3","x":1,"y":1},"value":"a"}]}""", "fields[0].on")]
    [InlineData("""{"step":"fill","fields":[]}""", "no fields")]
    [InlineData("""{"step":"click","on":{"ref":"b1"},"button":"back"}""", "left, right, middle")]
    [InlineData("""{"step":"click","on":{"ref":"b1"},"modifiers":["hyper"]}""", "hyper")]
    [InlineData("""{"step":"click","tab":"new","on":{"ref":"b1"}}""", "Only navigate")]
    [InlineData("""{"step":"click","tab":"2","on":{"ref":"b1"}}""", "no name of a tab")]
    [InlineData("""{"step":"navigate","to":"file:///etc/passwd"}""", "https://example.com")]
    [InlineData("""{"step":"navigate","tab":"new","to":"back"}""", "cannot go back")]
    [InlineData("""{"step":"navigate","to":"https://a.example","browser":"firefox"}""", "new tab only")]
    [InlineData("""{"step":"type"}""", "nothing to type")]
    [InlineData("""{"step":"type","keys":"delete"}""", "two keys")]
    [InlineData("""{"step":"type","keys":"a+b"}""", "One is pressed at a time")]
    [InlineData("""{"step":"type","keys":"hello"}""", "no key 'hello'")]
    [InlineData("""{"step":"scroll"}""", "either to something")]
    [InlineData("""{"step":"scroll","to":{"ref":"b1"},"down":1}""", "either to something")]
    [InlineData("""{"step":"wait","gone":true}""", "what shall be gone")]
    [InlineData("""{"step":"wait","on":{"text":"a"},"address":"/b"}""", "one thing at a time")]
    [InlineData("""{"step":"send","method":"Page.enable","params":[1]}""", "an object")]
    [InlineData("""{"step":"collect","on":{"ref":"b1"},"limit":0}""", "from 1 to")]
    public async Task A_mistake_is_refused_in_words_and_nothing_else_is_done(string step, string says)
    {
        var answer = await CallAsync("BrowserAct", $$"""{"steps":[{"step":"wait"},{{step}},{"step":"closeTab"}]}""");
        answer.GetProperty("ok").GetBoolean().Should().BeFalse();
        answer.GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("effect").GetString()).Should().Equal("not_run", "refused", "not_run");
        var error = answer.GetProperty("steps")[1].GetProperty("error");
        (error.GetProperty("message").GetString() + " " + (error.TryGetProperty("hint", out var hint) ? hint.GetString() : "")).Should().Contain(says);
    }

    /// <summary>Left unnoticed, a member nobody knows makes a step do something else than was asked.</summary>
    [Theory]
    [InlineData("""{"step":"click","target":"b7"}""")]
    [InlineData("""{"step":"press","on":{"ref":"b7"}}""")]
    [InlineData("""{"step":"click","on":"b7"}""")]
    [InlineData("""{"step":"fill","fields":[{"on":{"name":"Email"},"value":"a","checked":true}]}""")]
    [InlineData("""{"step":"fill","fields":[{"on":{"name":"Email"}}]}""")]
    public async Task What_is_no_part_of_the_contract_is_refused_before_anything_runs(string step)
    {
        var act = () => CallAsync("BrowserAct", $$"""{"steps":[{{step}}]}""");
        string said;
        try { said = (await act()).GetRawText(); } catch (Exception e) { said = e.Message; }
        said.Should().NotContain("not built").And.MatchRegex("(?i)unknown|required|expected|exactly|discriminator|must|match");
    }

    [Theory]
    [InlineData("""{"action":"tree"}""", null)]
    [InlineData("""{"action":"tree","on":{"ref":"b33"},"from":40}""", null)]
    [InlineData("""{"action":"find","on":{"role":"link","text":"pdf"},"links":true,"limit":100}""", null)]
    [InlineData("""{"action":"find","pattern":"\\$\\d+"}""", null)]
    [InlineData("""{"action":"text"}""", null)]
    [InlineData("""{"action":"table","on":{"ref":"b9"},"columns":["Name"],"limit":50}""", null)]
    [InlineData("""{"action":"behind"}""", null)]
    [InlineData("""{"action":"find"}""", "what to look for")]
    [InlineData("""{"action":"find","on":{"ref":"b3"}}""", "by words")]
    [InlineData("""{"action":"find","pattern":"(a"}""", "cannot be used")]
    [InlineData("""{"action":"tree","maxDepth":0}""", "from 1 to")]
    public async Task A_look(string look, string? says)
    {
        var answer = await CallAsync("BrowserObserve", $$"""{"look":{{look}}}""");
        answer.GetProperty("ok").GetBoolean().Should().Be(says is null);
        if (says is null) return;
        var error = answer.GetProperty("error");
        (error.GetProperty("message").GetString() + " " + (error.TryGetProperty("hint", out var hint) ? hint.GetString() : "")).Should().Contain(says);
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("""{"on":{"ref":"b12"}}""", null)]
    [InlineData("""{"on":{"capture":"cap-3","x":10,"y":10,"width":190,"height":110}}""", null)]
    [InlineData("""{"whole":true,"labels":true}""", null)]
    [InlineData("""{"on":{"ref":"b12"},"whole":true}""", "one thing or of the whole")]
    [InlineData("""{"on":{"capture":"cap-3","x":10,"y":10}}""", "width and height")]
    public async Task A_picture(string request, string? says)
    {
        // What is right needs a browser, and here is not even a call.
        if (says is null) await FluentActions.Awaiting(() => CallAsync("BrowserCapture", request)).Should().ThrowAsync<ArgumentNullException>();
        else (await CallAsync("BrowserCapture", request)).GetProperty("error").GetProperty("message").GetString().Should().Contain(says);
    }

    /// <summary>What comes out can be put in: a thing of an answer is the thing of the next step.</summary>
    [Fact]
    public void An_answer_is_written_as_the_contract_says()
    {
        var pay = new On { Ref = "b6", Role = "button", Name = "Pay" };
        var result = new BrowserActResult
        {
            Ok = false,
            Steps =
            [
                new() { Step = "fill", Effect = Effects.Confirmed },
                new() { Step = "click", On = pay, Effect = Effects.Refused, Error = new(Refusal.ElementCovered.Token(), "Something lies over it.", "Close that first.", [new() { Ref = "b10", Role = "button", Name = "Accept" }]) },
                new() { Step = "wait", Effect = Effects.NotRun },
            ],
            Page = new("t1", "https://shop.example/pay", "Payment", 1, 2.5),
            Notes = [new(NoteKinds.RequestFailed, "POST /orders: 500")],
            View = "...",
        };
        JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult).Should().Be(
            """{"ok":false,"steps":[{"step":"fill","effect":"confirmed"},{"step":"click","on":{"ref":"b6","role":"button","name":"Pay"},"effect":"refused","error":{"code":"element_covered","message":"Something lies over it.","hint":"Close that first.","things":[{"ref":"b10","role":"button","name":"Accept"}]}},{"step":"wait","effect":"not_run"}],"page":{"tab":"t1","address":"https://shop.example/pay","title":"Payment","screen":1,"screens":2.5},"notes":[{"kind":"request_failed","text":"POST /orders: 500"}],"view":"..."}""");
        result.Completed.Should().Be(1);
        result.InputEmitted.Should().BeTrue();
        StepChecks.Of(new ClickStep { On = JsonSerializer.Deserialize(JsonSerializer.Serialize(pay, BrowserJson.Default.On), BrowserJson.Default.On)! }).Should().BeNull();
    }

    [Theory]
    [InlineData("enter", 0, "enter")]
    [InlineData("ctrl+shift+z", 2 | 8, "Z")]
    [InlineData("shift+Z", 8, "Z")]
    [InlineData("A", 8, "A")]
    [InlineData("shift+/", 8, "?")]
    [InlineData("shift+1", 8, "!")]
    [InlineData("ctrl+shift+Z", 2 | 8, "Z")]
    [InlineData("ctrl++", 2 | 8, "+")]
    [InlineData("+", 8, "+")]
    [InlineData("Alt+F4", 1, "f4")]
    public void Keys(string chord, int held, string name)
    {
        var parsed = KeyChord.Parse(chord);
        ((int)parsed.Held, parsed.Name).Should().Be((held, name));
        foreach (var (written, meant) in new[] { ("ArrowDown", "down"), ("Return", "enter"), ("Esc", "escape"), ("Control+a", "ctrl+a"), ("cmd+c", "meta+c") }) KeyChord.Parse(written).Should().Be(KeyChord.Parse(meant));
        KeyChord.Parse("primary+a").On(mac: true).Should().Be(KeyModifiers.Meta);
        KeyChord.Parse("primary+a").On(mac: false).Should().Be(KeyModifiers.Ctrl);
    }

    /// <summary>What is no part of the schema is told with what that place takes, so that the next try is right.</summary>
    [Theory]
    [InlineData("""{"steps":[{"step":"fill","fields":[{"ref":"b3","value":"a"}]}]}""", "steps[0].fields[0].ref", "on:")]
    [InlineData("""{"steps":[{"action":"click","on":{"ref":"b3"}}]}""", "steps[0].step", "\"navigate\" | \"click\"")]
    public void What_a_place_takes_is_said(string arguments, string path, string says) =>
        InputSchemaText.Expected(Function("BrowserAct").JsonSchema, JsonDocument.Parse(arguments).RootElement, path).Should().Contain(says);
}
