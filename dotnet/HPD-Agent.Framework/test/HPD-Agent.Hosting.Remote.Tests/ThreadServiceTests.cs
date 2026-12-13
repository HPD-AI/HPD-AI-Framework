using FluentAssertions;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class ThreadServiceTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public ThreadServiceTests(RemoteServerFixture server) => _server = server;

    private async Task<string> NewSessionAsync() => (await _server.Remote.Sessions.CreateSessionAsync()).Id;

    [Fact]
    public async Task Create_get_list_and_graph_match_the_runtime()
    {
        var session = await NewSessionAsync();

        var created = await _server.Remote.Threads.CreateThreadAsync(
            session, new CreateThreadRequest("branch", "Branch", "about it", ["a", "b"]));

        created.Status.Should().Be(AgentServiceStatus.Success);
        created.Value!.Id.Should().Be("branch");
        Parity.Same(
            await _server.InProcess.Threads.GetThreadAsync(session, "branch"),
            await _server.Remote.Threads.GetThreadAsync(session, "branch"));
        Parity.Same(
            await _server.InProcess.Threads.ListThreadsAsync(session),
            await _server.Remote.Threads.ListThreadsAsync(session));
        Parity.Same(
            await _server.InProcess.Threads.GetThreadGraphAsync(session),
            await _server.Remote.Threads.GetThreadGraphAsync(session));
    }

    [Fact]
    public async Task Update_changes_the_thread_in_both_views()
    {
        var session = await NewSessionAsync();
        await _server.Remote.Threads.CreateThreadAsync(session, new CreateThreadRequest("t", "Before", null, null));

        var updated = await _server.Remote.Threads.UpdateThreadAsync(
            session, "t", new UpdateThreadRequest("After", "described", ["x"]));

        updated.Value!.Name.Should().Be("After");
        Parity.Same(
            await _server.InProcess.Threads.GetThreadAsync(session, "t"),
            await _server.Remote.Threads.GetThreadAsync(session, "t"));
    }

    [Fact]
    public async Task Every_method_reports_a_missing_session_or_thread_the_same_way()
    {
        var session = await NewSessionAsync();
        var i = _server.InProcess.Threads;
        var r = _server.Remote.Threads;
        Parity.Same(await i.ListThreadsAsync("missing"), await r.ListThreadsAsync("missing"), "list");
        Parity.Same(await i.GetThreadGraphAsync("missing"), await r.GetThreadGraphAsync("missing"), "graph");
        Parity.Same(await i.GetThreadAsync(session, "missing"), await r.GetThreadAsync(session, "missing"), "get");
        Parity.Same(
            await i.CreateThreadAsync("missing", new CreateThreadRequest("t", null, null, null)),
            await r.CreateThreadAsync("missing", new CreateThreadRequest("t", null, null, null)),
            "create");
        Parity.Same(
            await i.ForkThreadAsync(session, "missing", new ForkThreadRequest(null, null, null, null, null)),
            await r.ForkThreadAsync(session, "missing", new ForkThreadRequest(null, null, null, null, null)),
            "fork");
        Parity.Same(
            await i.UpdateThreadAsync(session, "missing", new UpdateThreadRequest("n", null, null)),
            await r.UpdateThreadAsync(session, "missing", new UpdateThreadRequest("n", null, null)),
            "update");
        Parity.Same(await i.DeleteThreadAsync(session, "missing"), await r.DeleteThreadAsync(session, "missing"), "delete");
        var missingThread = await r.GetThreadAsync(session, "missing");
        missingThread.Status.Should().Be(AgentServiceStatus.NotFound);
        missingThread.ErrorCode.Should().Be(ThreadServiceErrorCodes.ThreadNotFound);
        missingThread.ErrorMessage.Should().Be($"Thread 'missing' was not found in session '{session}'.");
        var missingSession = await r.ListThreadsAsync("missing");
        missingSession.ErrorCode.Should().Be(ThreadServiceErrorCodes.SessionNotFound);
        missingSession.ErrorMessage.Should().Be("Session 'missing' was not found.");
    }

    [Fact]
    public async Task Creating_a_thread_whose_id_exists_is_the_same_ThreadAlreadyExists_conflict()
    {
        var session = await NewSessionAsync();
        await _server.Remote.Threads.CreateThreadAsync(session, new CreateThreadRequest("dup", null, null, null));

        var request = new CreateThreadRequest("dup", null, null, null);
        var remote = await _server.Remote.Threads.CreateThreadAsync(session, request);
        var inProcess = await _server.InProcess.Threads.CreateThreadAsync(session, request);

        remote.Status.Should().Be(AgentServiceStatus.Conflict);
        remote.ErrorCode.Should().Be(ThreadServiceErrorCodes.ThreadAlreadyExists);
        remote.ErrorMessage.Should().Be($"Thread 'dup' already exists in session '{session}'.");
        Parity.Same(inProcess, remote);
    }

    [Fact]
    public async Task Fork_copies_a_thread_and_a_missing_fork_message_is_the_same_validation_error()
    {
        var session = await NewSessionAsync();
        var source = (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!;

        var forked = await _server.Remote.Threads.ForkThreadAsync(
            session, source, new ForkThreadRequest("fork-1", null, "Fork", null, null));
        forked.Status.Should().Be(AgentServiceStatus.Success);
        forked.Value!.Target.Id.Should().Be("fork-1");
        Parity.Same(
            await _server.InProcess.Threads.GetThreadAsync(session, "fork-1"),
            await _server.Remote.Threads.GetThreadAsync(session, "fork-1"));

        var request = new ForkThreadRequest("fork-2", "no-such-message", null, null, null);
        var inProcess = await _server.InProcess.Threads.ForkThreadAsync(session, source, request);
        var remote = await _server.Remote.Threads.ForkThreadAsync(session, source, request);
        inProcess.Status.Should().Be(AgentServiceStatus.ValidationError);
        inProcess.ErrorCode.Should().Be("ForkMessageNotPresent");
        Parity.Same(inProcess, remote);
    }

    [Fact]
    public async Task Deleting_a_thread_with_children_is_the_same_validation_error()
    {
        var session = await NewSessionAsync();
        var source = (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!;
        await _server.Remote.Threads.ForkThreadAsync(session, source, new ForkThreadRequest("child", null, null, null, null));

        var inProcess = await _server.InProcess.Threads.DeleteThreadAsync(session, source);
        var remote = await _server.Remote.Threads.DeleteThreadAsync(session, source);

        inProcess.Status.Should().Be(AgentServiceStatus.ValidationError);
        inProcess.ErrorCode.Should().Be("HasChildren");
        Parity.Same(inProcess, remote);
        var recursive = await _server.InProcess.Threads.DeleteThreadAsync(session, source, recursive: true);
        Parity.Same(recursive, await _server.Remote.Threads.DeleteThreadAsync(session, source, recursive: true));
    }

    [Fact]
    public async Task Deleting_a_thread_with_a_running_execution_is_the_same_conflict()
    {
        _server.FakeChatClient.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.FakeChatClient.EnqueueGatedTextResponse(release.Task, "done");
        var session = await NewSessionAsync();
        var thread = (await _server.Remote.Sessions.GetSessionAsync(session))!.FirstThreadId!;
        await _server.StartExecutionAsync(session, thread);

        try
        {
            var inProcess = await _server.InProcess.Threads.DeleteThreadAsync(session, thread);
            var remote = await _server.Remote.Threads.DeleteThreadAsync(session, thread);

            inProcess.Status.Should().Be(AgentServiceStatus.Conflict);
            inProcess.ErrorCode.Should().Be("ThreadExecutionActive");
            Parity.Same(inProcess, remote);
        }
        finally
        {
            release.SetResult();
            await _server.WaitForIdleAsync(session, thread);
        }
    }
}
