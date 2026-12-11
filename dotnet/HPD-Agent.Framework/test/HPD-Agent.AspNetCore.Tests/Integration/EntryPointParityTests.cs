using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Runs the same scenarios against the hosted <see cref="Agent"/> directly and through its HTTP routes,
/// and requires both entry points to record the same thing. A host adds a transport, not behavior.
/// </summary>
public sealed class EntryPointParityTests : IClassFixture<TestWebApplicationFactory>
{
    private const string AgentId = "test-agent";
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly AgentRuntime _agent;

    public EntryPointParityTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _agent = factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime;
    }

    [Fact]
    public async Task OneTurn_RecordsTheSameJournalThroughBothEntryPoints()
    {
        _factory.FakeChatClient.Clear();
        _factory.FakeChatClient.EnqueueTextResponse("direct reply");
        var direct = (await _agent.CreateSessionAsync()).Key;
        var directRun = await _agent.RunAsync(Message(direct, "hello"));
        Assert.IsType<AgentInputResult.Completed>(directRun);

        _factory.FakeChatClient.EnqueueTextResponse("hosted reply");
        var hosted = await CreateSessionOverHttpAsync();
        var submitted = await _client.PostAsync(InputsRoute(hosted), Json(Message(hosted, "hello")));
        submitted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await WaitForIdleAsync(hosted);

        var directJournal = await JournalAsync(direct);
        var hostedJournal = await JournalAsync(hosted);
        Shape(hostedJournal).Should().Equal(Shape(directJournal));
        Executions(hostedJournal).Should().Equal(Executions(directJournal));
        Executions(directJournal).Should().ContainSingle()
            .Which.Should().Be((AgentId, ThreadExecutionOutcome.Succeeded));
    }

    [Fact]
    public async Task BusyThread_OtherWorkIsRejectedDirectlyWhenAskedAndQueuedOverHttp()
    {
        _factory.FakeChatClient.Clear();
        var gate = new TaskCompletionSource();
        _factory.FakeChatClient.EnqueueGatedTextResponse(gate.Task, "done");
        var session = (await _agent.CreateSessionAsync()).Key;
        var first = _agent.RunAsync(Message(session, "first"));
        var active = Assert.IsType<AgentAdmission.Started>(await first.Started.WaitAsync(TimeSpan.FromSeconds(10)));

        var direct = _agent.RunAsync(
            Compaction(session),
            new AgentRunOptions { WhenBusy = AgentBusyBehavior.Reject });
        var hosted = await _client.PostAsync(InputsRoute(session), Json(Compaction(session)));

        var busy = Assert.IsType<AgentAdmission.Rejected>(await direct.Started.WaitAsync(TimeSpan.FromSeconds(10)));
        busy.ActiveThreadExecutionId.Should().Be(active.ThreadExecutionId);
        hosted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await hosted.Content.ReadAsStringAsync();
        body.Should().Contain("queued").And.Contain(active.ThreadExecutionId);

        gate.TrySetResult();
        await first.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task DeletingASession_RemovesItAndItsContentThroughBothEntryPoints()
    {
        var direct = (await _agent.CreateSessionAsync()).Key;
        var hosted = await CreateSessionOverHttpAsync();
        foreach (var session in new[] { direct, hosted })
            await _agent.Content.UploadAsync(session, new MemoryStream([1, 2, 3]), "notes.txt", "text/plain");

        await _agent.DeleteSessionAsync(direct.SessionId);
        (await _client.DeleteAsync($"/sessions/{hosted.SessionId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        foreach (var session in new[] { direct, hosted })
        {
            (await _agent.SessionStore.LoadSessionAsync(session.SessionId)).Should().BeNull();
            (await _agent.Content.ListAsync(session)).Should().BeEmpty();
            (await _client.GetAsync($"/sessions/{session.SessionId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
    }

    // A message joins the running turn; compaction is work that waits for it or is rejected.
    private static CompactThreadInputEvent Compaction(ThreadKey thread) => new()
    {
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Request = new ThreadCompactionRequest
        {
            Compaction = new CompactionSpecification
            {
                Point = new CompactAtCurrentHead(),
                Strategy = new SummarizingCompaction()
            }
        }
    };

    private static UserMessagesInputEvent Message(ThreadKey thread, string text) => new()
    {
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Messages = [new ChatMessage(ChatRole.User, text)]
    };

    private static StringContent Json(AgentInputEvent input) =>
        new(InputCodec.Serialize(input with { SessionId = null, ThreadId = null }), Encoding.UTF8, "application/json");

    private static string InputsRoute(ThreadKey thread) =>
        $"/sessions/{thread.SessionId}/threads/{thread.ThreadId}/inputs";

    private async Task<ThreadKey> CreateSessionOverHttpAsync()
    {
        var response = await _client.PostAsJsonAsync("/sessions", new CreateSessionRequest());
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = (await response.Content.ReadFromJsonAsync<SessionDto>())!;
        return new ThreadKey(session.Id, session.FirstThreadId!);
    }

    private async Task WaitForIdleAsync(ThreadKey thread)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            var journal = await JournalAsync(thread);
            if (journal.OfType<ThreadExecutionFinishedEvent>().Any() &&
                !(await _agent.Executions.GetActiveAsync(thread)).IsActive)
                return;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException($"Thread '{thread}' did not finish its execution.");
            await Task.Delay(20);
        }
    }

    private async Task<IReadOnlyList<AgentEvent>> JournalAsync(ThreadKey thread) =>
        await _agent.SessionStore.CollectThreadEventsAsync(thread) ?? [];

    /// <summary>The journal's event types in order: what was recorded, not the ids or text.</summary>
    private static IReadOnlyList<string> Shape(IReadOnlyList<AgentEvent> journal) =>
        journal.Select(static evt => evt.GetType().Name).ToArray();

    private static IReadOnlyList<(string AgentId, ThreadExecutionOutcome Outcome)> Executions(IReadOnlyList<AgentEvent> journal) =>
        journal.OfType<ThreadExecutionFinishedEvent>().Select(static evt => (evt.AgentId, evt.Outcome)).ToArray();
}
