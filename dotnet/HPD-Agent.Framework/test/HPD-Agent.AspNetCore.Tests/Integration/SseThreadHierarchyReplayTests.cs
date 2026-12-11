using System.Text.Json;
using FluentAssertions;
using HPD.Agent;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary><c>/events?hierarchy=threadAndDescendants</c> replays child threads, and resumes them from its ids.</summary>
public sealed class SseThreadHierarchyReplayTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly AgentRuntime _runtime;

    public SseThreadHierarchyReplayTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _runtime = factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime;
    }

    private sealed record SseItem(string EventName, string? Id, AgentEvent Event, ThreadKey Origin);

    private async Task RunAsync(ThreadKey thread, string answer)
    {
        _factory.FakeChatClient.EnqueueTextResponse(answer);
        await _runtime.RunAsync(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "hello")],
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId
        }).Completion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>Reads the stream until <paramref name="done"/> holds.</summary>
    private async Task<List<SseItem>> ReadAsync(string path, Func<IReadOnlyList<SseItem>, bool> done)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream);
        var items = new List<SseItem>();
        string? name = null, id = null;
        while (!done(items))
        {
            var line = await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
            if (line.Length == 0)
            {
                name = id = null;
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                name = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                using var data = JsonDocument.Parse(line[6..]);
                var origin = data.RootElement.GetProperty("route").GetProperty("origin");
                items.Add(new SseItem(
                    name!,
                    id,
                    SseTestEventReader.DeserializeDeliveryEvent(line[6..]),
                    new ThreadKey(origin.GetProperty("sessionId").GetString()!, origin.GetProperty("threadId").GetString()!)));
            }
        }
        return items;
    }

    [Fact]
    public async Task ThreadAndDescendants_ReplaysChildThreads_AndResumesThemFromTheLastId()
    {
        _factory.FakeChatClient.Clear();
        var main = (await _runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        var child = new ThreadKey(sessionId, (await _runtime.CreateThreadAsync(sessionId, "child", parent: main)).ThreadId);
        var sibling = new ThreadKey(sessionId, (await _runtime.CreateThreadAsync(sessionId, "sibling")).ThreadId);
        await RunAsync(main, "on main");
        await RunAsync(child, "on child");
        await RunAsync(sibling, "on sibling");
        var events = $"/sessions/{sessionId}/threads/{main.ThreadId}/events?hierarchy=threadAndDescendants";
        var mainHead = await HeadAsync(main);
        var childHead = await HeadAsync(child);

        var replayed = await ReadAsync(events, items => Last(items, main) == mainHead && Last(items, child) == childHead);

        replayed.Should().OnlyContain(item => item.EventName == "agent-event" && item.Id != null);
        replayed.Select(item => item.Origin).Distinct().Should().BeEquivalentTo([main, child]);
        replayed.Where(item => item.Origin == child).Select(item => item.Event.ThreadSequenceNumber)
            .Should().Equal(Enumerable.Range(1, (int)childHead).Select(sequence => (long)sequence));
        var lastId = replayed[^1].Id!;
        var lastCursor = ThreadSetCursor.Parse(lastId);
        lastCursor[child].SequenceNumber.Should().Be(childHead);
        lastCursor[main].SequenceNumber.Should().Be(mainHead);

        // A later turn on the child is read from the id alone, once, and nothing before it again.
        await RunAsync(child, "on child again");
        var nextHead = await HeadAsync(child);
        var resumed = await ReadAsync($"{events}&after={Uri.EscapeDataString(lastId)}", items => Last(items, child) == nextHead);

        resumed.Should().OnlyContain(item => item.Origin == child);
        resumed.Where(item => item.Event.ThreadSequenceNumber > 0).Select(item => item.Event.ThreadSequenceNumber)
            .Should().Equal(Enumerable.Range((int)childHead + 1, (int)(nextHead - childHead)).Select(sequence => (long)sequence));
    }

    private async Task<long> HeadAsync(ThreadKey thread) =>
        (await _runtime.SessionStore.GetThreadEventHeadAsync(thread))!.ThreadSequenceNumber;

    private static long Last(IEnumerable<SseItem> items, ThreadKey thread) =>
        items.Where(item => item.Origin == thread).Select(item => item.Event.ThreadSequenceNumber).DefaultIfEmpty().Max();

    [Fact]
    public async Task ExactThread_KeepsTheAnchorsSequenceNumberAsItsId()
    {
        _factory.FakeChatClient.Clear();
        var main = (await _runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        await _runtime.CreateThreadAsync(sessionId, "child", parent: main);
        await RunAsync(main, "on main");

        var mainHead = await HeadAsync(main);
        var replayed = await ReadAsync($"/sessions/{sessionId}/threads/{main.ThreadId}/events", items => Last(items, main) == mainHead);

        replayed.Should().OnlyContain(item => item.Origin == main);
        replayed.Should().OnlyContain(item => item.Id == item.Event.ThreadSequenceNumber.ToString());
    }
}
