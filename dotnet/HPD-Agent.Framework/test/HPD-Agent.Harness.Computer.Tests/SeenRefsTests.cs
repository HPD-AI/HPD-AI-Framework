using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>New refs are numbered past those the conversation shows, so an old ref is never read as another element.</summary>
public sealed class SeenRefsTests
{
    private static ElementIdentity Element(string native) => new(new WindowId("w"), native, new Dictionary<string, string>());

    [Theory]
    [InlineData("- button e12 \"Save\"", "", "12")]
    [InlineData("click e7, then e31 in w4.", "4", "7 31")]
    [InlineData("{\"outline\":\"w2 Orders\\n- list\\ne45 row\\te46\"}", "2", "45 46")]
    [InlineData("\\u0022e19\\u0022", "", "19")]
    [InlineData("line9 the12 phase2 value3 _e8 e9x w5_a E77 e", "", "")]
    [InlineData("e99999999999999999999 e12345678 e3", "", "12345678 3")]
    [InlineData("", "", "")]
    public void Refs_are_found_as_whole_words(string text, string windows, string elements)
    {
        HashSet<long> w = [], e = [];
        SeenRefs.Scan(text, w, e);
        (string.Join(' ', w), string.Join(' ', e)).Should().Be((windows, elements));
    }

    [Fact]
    public void Every_part_of_a_message_is_read()
    {
        static string In(AIContent c)
        {
            var (w, e) = SeenRefs.In([new ChatMessage(ChatRole.Tool, [c])]);
            return string.Join(' ', w.Select(n => "w" + n).Concat(e.Select(n => "e" + n)));
        }
        In(new TextContent("e3")).Should().Be("e3");
        In(new FunctionResultContent("c", "w2 e4")).Should().Be("w2 e4");
        In(new FunctionResultContent("c", JsonDocument.Parse("""{"windows":[{"ref":"w5"}],"tree":{"outline":"x\ne6"}}""").RootElement)).Should().Be("w5 e6");
        In(new FunctionResultContent("c", new List<AIContent> { new TextContent("e7") })).Should().Be("e7");
        In(new FunctionCallContent("c", "Act", new Dictionary<string, object?> { ["steps"] = JsonDocument.Parse("""[{"ref":"e8"}]""").RootElement, ["window"] = "w9" })).Should().Be("w9 e8");
        In(new DataContent(new byte[] { 1, 2 }, "image/png")).Should().BeEmpty();
    }

    [Fact]
    public void Text_on_a_screen_uses_up_only_the_numbers_it_names()
    {
        var numbers = new RefNumbers();
        var refs = new RefTable(numbers);
        refs.Element(Element("a")).Should().Be("e1");
        var (w, e) = SeenRefs.In([new ChatMessage(ChatRole.Tool, "e9999999 e2 e3 e5 w1 w900000000000")]);
        numbers.Skip(w, e);

        refs.Preview(Element("b")).Should().Be("e4");
        refs.Element(Element("b")).Should().Be("e4");
        refs.Element(Element("c")).Should().Be("e6");
        refs.Window(new WindowId("x")).Should().Be("w2");
        refs.LookUp("e5", out _).Should().Be(RefLookup.Expired, "someone else gave it");
        refs.LookUp("e7", out _).Should().Be(RefLookup.Unknown);
        numbers.Elements.Should().Be(6, "the saved number is the last one given, not one a page named");
    }

    [Fact]
    public async Task After_the_app_restarts_an_old_ref_is_refused_and_its_number_is_not_given_again()
    {
        var session = new SandboxBindingTests.FakeSession(SandboxBindingTests.MacSession);
        string w, e;
        await using (var before = Desktops(new RefNumbers()))
        {
            var refs = (await before.GetSessionAsync(session)).Refs;
            (w, e) = (refs.Window(new WindowId("w")), refs.Element(Element("save")));
        }

        await using var after = Desktops(new RefNumbers());            // a new process: its numbers start at 1 again
        after.Seen([new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", $"{w} Orders\n- button {e} Save")])]);
        var resumed = (await after.GetSessionAsync(session)).Refs;
        resumed.LookUp(e, out _).Should().Be(RefLookup.Expired);
        resumed.TryWindow(w, out _).Should().BeFalse();
        resumed.Element(Element("delete")).Should().NotBe(e);
        resumed.Window(new WindowId("other")).Should().NotBe(w);
    }

    [Fact]
    public async Task Two_agents_on_one_desktop_never_give_the_same_ref()
    {
        var session = new SandboxBindingTests.FakeSession(SandboxBindingTests.MacSession);
        await using var one = Desktops(null);
        await using var two = Desktops(null);
        var e = (await one.GetSessionAsync(session)).Refs.Element(Element("save"));
        var other = (await two.GetSessionAsync(session)).Refs;
        other.LookUp(e, out _).Should().Be(RefLookup.Expired, "the other agent gave it: this one says so, and acts on nothing");
        other.Element(Element("delete")).Should().NotBe(e);
    }

    [Fact]
    public async Task A_running_agent_skips_the_numbers_in_its_conversation()
    {
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent("computer", new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>().WithChatClient(new Quiet()))
            .BuildAsync();
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var named = RefNumbers.Shared.Elements + 1_000_000;
        await runtime.RunAsync($"The other agent said to press e{named} in w3.", session);

        new RefTable(RefNumbers.Shared).LookUp($"e{named}", out _).Should().Be(RefLookup.Expired);
        RefNumbers.Shared.Elements.Should().BeLessThan(named, "one number is skipped, the counter is not moved");
    }

    [Fact]
    public async Task The_last_numbers_are_saved_with_the_session_and_read_back_when_it_is_resumed()
    {
        var root = Directory.CreateTempSubdirectory("hpd-refs-");
        try
        {
            string session;
            RefNumbers.Shared.NextElement();
            await using (var first = await Resumable(root.FullName))
            {
                session = (await first.CreateSessionAsync()).SessionId;
                await first.RunAsync("Go.", session);
            }

            // What the next process finds. This process is past the saved numbers already, so they are raised.
            var store = Store(root.FullName);
            var saved = await store.LoadSessionAsync(session);
            var (key, json) = saved!.MiddlewareState.Should().ContainSingle(s => s.Key.EndsWith(nameof(ComputerRefState))).Subject;
            var raised = System.Text.RegularExpressions.Regex.Replace(json, "(?i)(\"elements\": *)[0-9]+", "${1}6000000");
            raised.Should().NotBe(json);
            saved.MiddlewareState[key] = raised;
            await store.SaveSessionAsync(saved);

            await using var resumed = await Resumable(root.FullName);
            await resumed.RunAsync("Go on.", session);
            long.Parse(new RefTable(RefNumbers.Shared).Element(Element("x"))[1..]).Should().BeGreaterThan(6_000_000);
        }
        finally { root.Delete(recursive: true); }

        static FileSessionStore Store(string root) => new(root, HPD.Agent.Serialization.CoreAgentEventComposition.Instance.Codec);
        static Task<AgentRuntime> Resumable(string root) => new AgentRuntimeBuilder()
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance).WithSessionStore(Store(root))
            .AddAgent("computer", new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>().WithChatClient(new Quiet()))
            .BuildAsync();
    }

    private static ComputerDesktops Desktops(RefNumbers? numbers) => new(async (_, _, _) => (await RemoteTests.ConnectAsync()).Desktop, numbers);

    private sealed class Quiet : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Done.") { FinishReason = ChatFinishReason.Stop };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
