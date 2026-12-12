using FluentAssertions;
using HPD.Agent.Hosting.Lifecycle;
using static HPD.Agent.Hosting.Remote.Tests.StreamingTestSupport;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class ObservationTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public ObservationTests(RemoteServerFixture server) => _server = server;

    [Fact]
    public async Task A_committed_run_replays_from_the_beginning_exactly_as_in_process()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("hello there");
        await RunTurnAsync(_server, _server.Remote, session, thread);

        await using var inProcess = await ObserveAsync(_server.InProcess, session, thread);
        await using var remote = await ObserveAsync(_server.Remote, session, thread);
        var expected = await ReadUntilAsync(inProcess, ThreadSetReadStart.Beginning, IsFinished);
        var actual = await ReadUntilAsync(remote, null, IsFinished);

        actual.Select(item => Shape(item)).Should().Equal(expected.Select(item => Shape(item)));
        actual.Should().OnlyContain(item => !item.IsLive, "everything was committed before the stream opened");
        actual.Count.Should().BeGreaterThan(2);
    }

    [Fact]
    public async Task Reading_after_a_cursor_returns_only_what_follows_it()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("one");
        await RunTurnAsync(_server, _server.Remote, session, thread);
        _server.FakeChatClient.EnqueueTextResponse("two");
        await RunTurnAsync(_server, _server.Remote, session, thread);

        await using var all = await ObserveAsync(_server.Remote, session, thread);
        var finished = 0;
        var full = await ReadUntilAsync(all, null, delivery => IsFinished(delivery) && ++finished == 2);
        var finishes = full.Where(IsFinished).ToList();
        finishes.Should().HaveCount(2);
        var cursor = finishes[0].Cursor;

        await using var inProcess = await ObserveAsync(_server.InProcess, session, thread);
        await using var remote = await ObserveAsync(_server.Remote, session, thread);
        var expected = await ReadUntilAsync(inProcess, ThreadSetReadStart.After(cursor), IsFinished);
        var actual = await ReadUntilAsync(remote, ThreadSetReadStart.After(cursor), IsFinished);

        actual.Select(item => Shape(item)).Should().Equal(expected.Select(item => Shape(item)));
        actual.Should().NotBeEmpty();
        actual.Min(item => item.Delivery.Event.ThreadSequenceNumber).Should().Be(finishes[0].Delivery.Event.ThreadSequenceNumber + 1);
    }

    [Fact]
    public async Task Reading_live_sees_only_new_events_and_flags_them_live()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("history");
        await RunTurnAsync(_server, _server.Remote, session, thread);
        await using var head = await ObserveAsync(_server.Remote, session, thread);
        var history = await ReadUntilAsync(head, null, IsFinished);

        var inProcess = await LiveRunAsync(_server.InProcess, session, thread);
        var remote = await LiveRunAsync(_server.Remote, session, thread);

        remote.Should().NotBeEmpty();
        remote.Should().OnlyContain(item => item.IsLive);
        remote.Min(item => item.Delivery.Event.ThreadSequenceNumber == 0 ? long.MaxValue : item.Delivery.Event.ThreadSequenceNumber)
            .Should().BeGreaterThan(history.Max(item => item.Delivery.Event.ThreadSequenceNumber));
        remote.Select(item => item.Delivery.Event.GetType().Name).Should().Equal(
            inProcess.Select(item => item.Delivery.Event.GetType().Name));
    }

    private async Task<List<ThreadSetDelivery>> LiveRunAsync(HPDAgentHostingServices services, string session, string thread)
    {
        _server.FakeChatClient.EnqueueStreamingResponse("al", "pha", " beta");
        await using var observation = await ObserveAsync(services, session, thread);
        var reading = ReadUntilAsync(observation, ThreadSetReadStart.Live, IsFinished);
        await Task.Delay(400); // The stream opens when it is read; uncommitted chunks before that are not seen.
        await RunTurnAsync(_server, _server.Remote, session, thread, "go");
        var seen = await reading;
        seen.Select(item => item.Delivery.Event).OfType<TextDeltaEvent>().Select(static text => text.Text)
            .Should().Equal("al", "pha", " beta");
        seen.Where(item => item.Delivery.Event.ThreadSequenceNumber == 0).Should().NotBeEmpty("deltas arrive live, uncommitted");
        return seen;
    }

    [Fact]
    public async Task A_cursor_beyond_the_head_is_the_same_error_as_in_process()
    {
        var (session, thread) = await NewThreadAsync(_server);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("x");
        await RunTurnAsync(_server, _server.Remote, session, thread);
        var beyond = ThreadSetCursor.Start.With(new ThreadKey(session, thread), new ThreadJournalCursor(9999));

        await using var inProcess = await ObserveAsync(_server.InProcess, session, thread);
        await using var remote = await ObserveAsync(_server.Remote, session, thread);
        var expected = await Assert.ThrowsAsync<ThreadCursorConflictException>(() =>
            ReadUntilAsync(inProcess, ThreadSetReadStart.After(beyond), _ => false));
        var actual = await Assert.ThrowsAsync<ThreadCursorConflictException>(() =>
            ReadUntilAsync(remote, ThreadSetReadStart.After(beyond), _ => false));

        actual.Message.Should().Be(expected.Message);
        actual.Thread.Should().Be(expected.Thread);
        actual.Cursor.Should().Be(expected.Cursor);
        actual.Head.Should().Be(expected.Head);
    }

    [Fact]
    public async Task A_missing_thread_and_a_bad_request_are_refused_when_opening_as_in_process()
    {
        var (session, _) = await NewThreadAsync(_server);
        foreach (var anchor in new[] { new ThreadKey("missing", "x"), new ThreadKey(session, "missing"), new ThreadKey("", "") })
        {
            Parity.Same(
                await _server.InProcess.Streaming.ObserveThreadEventsAsync(anchor),
                await _server.Remote.Streaming.ObserveThreadEventsAsync(anchor),
                anchor.ToString());
        }
        Parity.Same(
            await _server.InProcess.Streaming.ObserveThreadEventsAsync(new ThreadKey(session, "main"), (AgentEventHierarchy)99),
            await _server.Remote.Streaming.ObserveThreadEventsAsync(new ThreadKey(session, "main"), (AgentEventHierarchy)99));
    }

    [Fact]
    public async Task An_observation_is_read_once()
    {
        var (session, thread) = await NewThreadAsync(_server);
        await using var remote = await ObserveAsync(_server.Remote, session, thread);
        _ = remote.ReadAsync();

        remote.Invoking(item => item.ReadAsync()).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task Disposing_or_cancelling_a_read_closes_the_stream()
    {
        var closed = new TrackingHandler();
        var remote = await _server.ConnectAsync(options =>
            options.HttpClient = new HttpClient(closed.Wrap(_server.Server.CreateHandler())) { BaseAddress = new Uri("http://localhost/") });
        var (session, thread) = await NewThreadAsync(_server);

        var disposed = await ObserveAsync(remote, session, thread);
        var disposedRead = disposed.ReadAsync(ThreadSetReadStart.Live).GetAsyncEnumerator();
        var moving = disposedRead.MoveNextAsync().AsTask();
        await Task.Delay(200);
        await disposed.DisposeAsync();
        (await moving.WaitAsync(Wait)).Should().BeFalse("disposing ends the read quietly");
        await closed.WaitClosedAsync(1);

        var cancelled = await ObserveAsync(remote, session, thread);
        using var cts = new CancellationTokenSource();
        var cancelledRead = cancelled.ReadAsync(ThreadSetReadStart.Live, cts.Token).GetAsyncEnumerator(cts.Token);
        var pending = cancelledRead.MoveNextAsync().AsTask();
        await Task.Delay(200);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Wait));
        await closed.WaitClosedAsync(2);
        await cancelled.DisposeAsync();
    }

    [Fact]
    public async Task Observer_hierarchies_select_the_same_threads_as_in_process()
    {
        var (session, main) = await NewThreadAsync(_server);
        var mainKey = new ThreadKey(session, main);
        var child = new ThreadKey(session, (await _server.Host.Runtime.CreateThreadAsync(session, "child", parent: mainKey)).ThreadId);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("main");
        await RunTurnAsync(_server, _server.Remote, session, main);
        _server.FakeChatClient.EnqueueTextResponse("child");
        await RunTurnAsync(_server, _server.Remote, session, child.ThreadId);

        foreach (var hierarchy in new[] { AgentEventHierarchy.ExactThread, AgentEventHierarchy.ThreadAndDescendants, AgentEventHierarchy.DirectChildren })
        {
            await using var inProcess = await ObserveAsync(_server.InProcess, session, main, hierarchy);
            await using var remote = await ObserveAsync(_server.Remote, session, main, hierarchy);
            var expectedFinishes = hierarchy == AgentEventHierarchy.ThreadAndDescendants ? 2 : 1;
            var seenA = 0;
            var expected = await ReadUntilAsync(inProcess, null, item => IsFinished(item) && ++seenA == expectedFinishes);
            var seenB = 0;
            var actual = await ReadUntilAsync(remote, null, item => IsFinished(item) && ++seenB == expectedFinishes);

            // Threads are not interleaved in any promised order: compare per thread.
            Group(actual).Should().BeEquivalentTo(Group(expected), hierarchy.ToString());
            actual.Select(item => item.Delivery.Route.Origin.ThreadId).Distinct().Should()
                .BeEquivalentTo(hierarchy == AgentEventHierarchy.ExactThread ? new[] { main }
                    : hierarchy == AgentEventHierarchy.DirectChildren ? new[] { "child" } : new[] { main, "child" });
        }

        static Dictionary<string, string[]> Group(List<ThreadSetDelivery> deliveries) => deliveries
            .GroupBy(item => item.Delivery.Route.Origin.ThreadId)
            .ToDictionary(group => group.Key, group => group.Select(item => Shape(item, withCursor: false)).ToArray());
    }

    [Fact]
    public async Task A_multi_thread_cursor_token_round_trips_through_the_server()
    {
        var (session, main) = await NewThreadAsync(_server);
        var mainKey = new ThreadKey(session, main);
        await _server.Host.Runtime.CreateThreadAsync(session, "child", parent: mainKey);
        _server.FakeChatClient.Clear();
        _server.FakeChatClient.EnqueueTextResponse("main");
        await RunTurnAsync(_server, _server.Remote, session, main);
        _server.FakeChatClient.EnqueueTextResponse("child");
        await RunTurnAsync(_server, _server.Remote, session, "child");

        await using var all = await ObserveAsync(_server.Remote, session, main, AgentEventHierarchy.ThreadAndDescendants);
        var finished = 0;
        var full = await ReadUntilAsync(all, null, item => IsFinished(item) && ++finished == 2);
        var cursor = full[^1].Cursor;
        cursor.Positions.Should().HaveCount(2);
        cursor.ToString(mainKey).Should().Be(cursor.ToString(), "more than the anchor has a position, so the token form is used");

        await using var remote = await ObserveAsync(_server.Remote, session, main, AgentEventHierarchy.ThreadAndDescendants);
        _server.FakeChatClient.EnqueueTextResponse("more");
        var reading = ReadUntilAsync(remote, ThreadSetReadStart.After(cursor), IsFinished);
        await RunTurnAsync(_server, _server.Remote, session, "child", "again");
        var resumed = await reading;

        resumed.Select(item => item.Delivery.Route.Origin.ThreadId).Should().OnlyContain(id => id == "child");
        resumed.First().Delivery.Event.ThreadSequenceNumber.Should().Be(cursor[new ThreadKey(session, "child")].SequenceNumber + 1);
    }

    [Fact]
    public void A_read_start_exposes_its_cursor_to_the_remote_observation()
    {
        var cursor = ThreadSetCursor.Start.With(new ThreadKey("s", "t"), new ThreadJournalCursor(5));

        RemoteThreadSetObservation.StartCursor(ThreadSetReadStart.After(cursor)).Should().Be(cursor);
        RemoteThreadSetObservation.StartCursor(ThreadSetReadStart.Beginning).Should().Be(ThreadSetCursor.Start);
    }

    /// <summary>Counts the event streams a client opened and how many of their response bodies were closed.</summary>
    private sealed class TrackingHandler
    {
        private int _opened;
        private int _closed;

        internal HttpMessageHandler Wrap(HttpMessageHandler inner) => new Tracker(this, inner);

        internal async Task WaitClosedAsync(int count)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (Volatile.Read(ref _closed) < count && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Volatile.Read(ref _closed).Should().BeGreaterThanOrEqualTo(count);
        }

        private sealed class Tracker(TrackingHandler owner, HttpMessageHandler inner) : DelegatingHandler(inner)
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (request.RequestUri!.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref owner._opened);
                    var content = new StreamContent(new TrackedStream(await response.Content.ReadAsStreamAsync(cancellationToken), owner));
                    foreach (var header in response.Content.Headers)
                        content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    response.Content = content;
                }
                return response;
            }
        }

        private sealed class TrackedStream(Stream inner, TrackingHandler owner) : Stream
        {
            private int _disposed;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                inner.ReadAsync(buffer, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    inner.Dispose();
                    Interlocked.Increment(ref owner._closed);
                }
                base.Dispose(disposing);
            }
        }
    }
}
