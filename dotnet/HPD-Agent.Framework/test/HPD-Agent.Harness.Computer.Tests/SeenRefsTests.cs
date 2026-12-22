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
    [InlineData("- button e12 \"Save\"", 0, 12)]
    [InlineData("click e7, then e31 in w4.", 4, 31)]
    [InlineData("{\"outline\":\"w2 Orders\\n- list\\ne45 row\\te46\"}", 2, 46)]
    [InlineData("\\u0022e19\\u0022", 0, 19)]
    [InlineData("line9 the12 phase2 value3 _e8 e9x w5_a E77 e", 0, 0)]
    [InlineData("e99999999999999999999 e12345678 e3", 0, 3)]
    [InlineData("", 0, 0)]
    public void Refs_are_found_as_whole_words(string text, long windows, long elements)
    {
        long w = 0, e = 0;
        SeenRefs.Scan(text, ref w, ref e);
        (w, e).Should().Be((windows, elements));
    }

    [Fact]
    public void Every_part_of_a_message_is_read()
    {
        ChatMessage Of(params AIContent[] c) => new(ChatRole.Tool, c);
        SeenRefs.In([Of(new TextContent("e3"))]).Should().Be((0, 3));
        SeenRefs.In([Of(new FunctionResultContent("c", "w2 e4"))]).Should().Be((2, 4));
        SeenRefs.In([Of(new FunctionResultContent("c", JsonDocument.Parse("""{"windows":[{"ref":"w5"}],"tree":{"outline":"x\ne6"}}""").RootElement))]).Should().Be((5, 6));
        SeenRefs.In([Of(new FunctionResultContent("c", new List<AIContent> { new TextContent("e7") }))]).Should().Be((0, 7));
        SeenRefs.In([Of(new FunctionCallContent("c", "Act", new Dictionary<string, object?> { ["steps"] = JsonDocument.Parse("""[{"ref":"e8"}]""").RootElement, ["window"] = "w9" }))]).Should().Be((9, 8));
        SeenRefs.In([Of(new DataContent(new byte[] { 1, 2 }, "image/png"))]).Should().Be((0, 0));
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
    public async Task A_running_agent_moves_its_numbers_past_its_conversation()
    {
        await using var runtime = await new AgentRuntimeBuilder()
            .AddAgent("computer", new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>().WithChatClient(new Quiet()))
            .BuildAsync();
        var session = (await runtime.CreateSessionAsync()).SessionId;
        await runtime.RunAsync("The other agent said to press e4000000 in w3000000.", session);

        long.Parse(new RefTable(RefNumbers.Shared).Element(Element("x"))[1..]).Should().BeGreaterThan(4_000_000);
        long.Parse(new RefTable(RefNumbers.Shared).Window(new WindowId("x"))[1..]).Should().BeGreaterThan(3_000_000);
    }

    [Fact]
    public async Task The_last_numbers_are_saved_with_the_session_and_read_back_when_it_is_resumed()
    {
        var root = Directory.CreateTempSubdirectory("hpd-refs-");
        try
        {
            string session;
            await using (var first = await Resumable(root.FullName))
            {
                session = (await first.CreateSessionAsync()).SessionId;
                await first.RunAsync("e5000000 in w5000000", session);
            }

            // What the next process finds. The numbers of this process are past it already, so the saved ones are raised.
            var store = Store(root.FullName);
            var saved = await store.LoadSessionAsync(session);
            var (key, json) = saved!.MiddlewareState.Should().ContainSingle(s => s.Key.EndsWith(nameof(ComputerRefState))).Subject;
            json.Should().Contain("5000000");
            saved.MiddlewareState[key] = System.Text.RegularExpressions.Regex.Replace(json, "5000[0-9]{3}", "6000000");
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
