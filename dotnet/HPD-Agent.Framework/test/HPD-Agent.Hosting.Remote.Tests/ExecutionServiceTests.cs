using FluentAssertions;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class ExecutionServiceTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public ExecutionServiceTests(RemoteServerFixture server) => _server = server;

    [Fact]
    public async Task A_running_then_finished_execution_reads_the_same_in_both_views()
    {
        _server.FakeChatClient.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.FakeChatClient.EnqueueGatedTextResponse(release.Task, "done");
        var session = (await _server.Remote.Sessions.CreateSessionAsync()).Id;
        var thread = (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!;
        var executionId = await _server.StartExecutionAsync(session, thread);

        var running = await _server.Remote.ThreadExecutions.GetExecutionAsync(session, thread, executionId);
        running.Status.Should().Be(AgentServiceStatus.Success);
        running.Value!.FinishedAt.Should().BeNull();
        Parity.Same(await _server.InProcess.ThreadExecutions.ListExecutionsAsync(session, thread),
            await _server.Remote.ThreadExecutions.ListExecutionsAsync(session, thread));

        release.SetResult();
        await _server.WaitForIdleAsync(session, thread);
        Parity.Same(await _server.InProcess.ThreadExecutions.GetExecutionAsync(session, thread, executionId),
            await _server.Remote.ThreadExecutions.GetExecutionAsync(session, thread, executionId));
        Parity.Same(
            await _server.InProcess.ThreadExecutions.QueryExecutionsAsync(RemoteServerFixture.DefaultAgentId, session, 5),
            await _server.Remote.ThreadExecutions.QueryExecutionsAsync(RemoteServerFixture.DefaultAgentId, session, 5));
    }

    [Fact]
    public async Task Cancel_stops_a_running_execution_the_same_way_in_both()
    {
        _server.FakeChatClient.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.FakeChatClient.EnqueueGatedTextResponse(release.Task, "never read");
        var session = (await _server.Remote.Sessions.CreateSessionAsync()).Id;
        var thread = (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!;
        var executionId = await _server.StartExecutionAsync(session, thread);

        var cancelled = await _server.Remote.ThreadExecutions.CancelExecutionAsync(session, thread, executionId);

        cancelled.Status.Should().Be(AgentServiceStatus.Success);
        cancelled.Value!.ThreadExecutionId.Should().Be(executionId);
        cancelled.Value.CancellationApplied.Should().BeTrue();
        release.TrySetResult();
        await _server.WaitForIdleAsync(session, thread);
    }

    [Fact]
    public async Task Missing_threads_and_executions_are_not_found_in_both()
    {
        var session = (await _server.Remote.Sessions.CreateSessionAsync()).Id;
        var thread = (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!;
        var i = _server.InProcess.ThreadExecutions;
        var r = _server.Remote.ThreadExecutions;

        Parity.Same(await i.ListExecutionsAsync("missing", "missing"), await r.ListExecutionsAsync("missing", "missing"), "list");
        Parity.Same(await i.GetExecutionAsync(session, thread, "missing"), await r.GetExecutionAsync(session, thread, "missing"), "get");
        Parity.Same(await i.CancelExecutionAsync(session, thread, "missing"), await r.CancelExecutionAsync(session, thread, "missing"), "cancel");
        (await r.GetExecutionAsync(session, thread, "missing")).Status.Should().Be(AgentServiceStatus.NotFound);
    }

    [Fact]
    public async Task A_query_without_an_agent_is_the_same_validation_error()
    {
        var inProcess = await _server.InProcess.ThreadExecutions.QueryExecutionsAsync("", null, null);
        var remote = await _server.Remote.ThreadExecutions.QueryExecutionsAsync("", null, null);

        inProcess.Status.Should().Be(AgentServiceStatus.ValidationError);
        Parity.Same(inProcess, remote);
    }

    [Fact]
    public async Task A_query_for_an_agent_with_no_executions_is_empty_in_both()
    {
        var inProcess = await _server.InProcess.ThreadExecutions.QueryExecutionsAsync("nobody", null, 3);
        var remote = await _server.Remote.ThreadExecutions.QueryExecutionsAsync("nobody", null, 3);

        Parity.Same(inProcess, remote);
    }
}
