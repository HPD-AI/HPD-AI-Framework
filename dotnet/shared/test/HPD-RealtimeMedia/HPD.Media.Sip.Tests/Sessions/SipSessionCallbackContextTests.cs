#nullable enable

using System.Text;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// Application callbacks and the session executor (T-S6 section 11, <see cref="SipSerialExecutor"/>): a task a REFER, INFO,
/// or description handler starts and leaves running is ordinary application work once the handler returns, so its
/// session operations queue onto the executor and wait for their result (EndAsync returns once the session has ended with
/// BYE, and a later dispose finds it ended); a handler that awaits a session operation itself does not deadlock.
/// </summary>
public sealed class SipSessionCallbackContextTests
{
    private static IReadOnlyList<ISipSessionExtensionFactory> Refer() => [new SipReferExtensionFactory()];

    private static SipBody Dtmf(char digit) => new("application/dtmf-relay", Encoding.UTF8.GetBytes($"Signal={digit}\r\nDuration=160\r\n"));

    [Fact]
    public async Task ReferHandler_TaskRunEndAsync_EndsTheSessionWithBye()
    {
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        Task ending = null!;
        uas.ReferHandler = async (request, token) =>
        {
            await request.AcceptAsync(token);
            ending = Task.Run(() => uas.EndAsync().AsTask());
        };

        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3")).AsTask());
        Assert.Equal(202, progress.Response.StatusCode);
        await h.WaitAsync(ending);
        await h.PumpUntilAsync(() => uas.Termination is not null && uac.Termination is not null);

        Assert.Equal(SipSessionEndCause.LocalBye, uas.Termination!.Cause);
        Assert.Equal(SipSessionEndCause.RemoteBye, uac.Termination!.Cause);
        Assert.Single(h.Sent(h.Bob, "BYE "));
        Assert.Single(h.Sent(h.Alice, "SIP/2.0 200").Select(SipMessage), m => m.CSeq.Method == SipMethod.Bye);
    }

    [Fact]
    public async Task ReferHandler_TaskLeftRunning_EndAsyncWaitsForTheBye_AndDisposeKeepsTheEnd()
    {
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SipSessionTermination?> ending = null!;
        uas.ReferHandler = async (request, token) =>
        {
            await request.AcceptAsync(token);
            ending = Task.Run(async () =>
            {
                await handlerDone.Task;
                await uas.EndAsync();
                SipSessionTermination? whenEndReturned = uas.Termination;
                await uas.DisposeAsync();
                return whenEndReturned;
            });
        };

        await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3")).AsTask());
        await ReleaseAfterHandlerAsync(h, uas, handlerDone);
        SipSessionTermination? atReturn = await h.WaitAsync(ending);

        // EndAsync returned once the BYE was answered, not before; the dispose that followed did not end it again.
        Assert.Equal(SipSessionEndCause.LocalBye, atReturn?.Cause);
        Assert.Equal(SipSessionEndCause.LocalBye, uas.Termination!.Cause);
        await h.PumpUntilAsync(() => uac.Termination is not null);
        Assert.Equal(SipSessionEndCause.RemoteBye, uac.Termination!.Cause);
        Assert.Single(h.Sent(h.Bob, "BYE "));
    }

    [Fact]
    public async Task InfoHandler_TaskLeftRunning_EndAsyncWaitsForTheBye_AndDisposeKeepsTheEnd()
    {
        await using var h = new SessionExtensionHarness([], []);
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SipSessionTermination?> ending = null!;
        uas.InfoHandler = (request, _) =>
        {
            ending = Task.Run(async () =>
            {
                await handlerDone.Task;
                await uas.EndAsync();
                SipSessionTermination? whenEndReturned = uas.Termination;
                await uas.DisposeAsync();
                return whenEndReturned;
            });
            return ValueTask.CompletedTask;
        };

        SipResponse info = await h.WaitAsync(uac.SendRequestAsync(SipMethod.Info, Dtmf('5')).AsTask());
        Assert.Equal(200, info.StatusCode);
        await ReleaseAfterHandlerAsync(h, uas, handlerDone);
        SipSessionTermination? atReturn = await h.WaitAsync(ending);

        Assert.Equal(SipSessionEndCause.LocalBye, atReturn?.Cause);
        Assert.Equal(SipSessionEndCause.LocalBye, uas.Termination!.Cause);
        await h.PumpUntilAsync(() => uac.Termination is not null);
        Assert.Equal(SipSessionEndCause.RemoteBye, uac.Termination!.Cause);
        Assert.Single(h.Sent(h.Bob, "BYE "));
    }

    [Fact]
    public async Task DescriptionHandler_TaskLeftRunning_EndAsyncWaitsForTheBye()
    {
        // Alice's description handler starts a task when it applies the 2xx's answer and returns; the task ends the call.
        await using var h = new SessionExtensionHarness([], []);
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawning = new SpawningDescriptions(new RecordingDescriptions("alice"))
        {
            Spawn = session => Task.Run(async () =>
            {
                await handlerDone.Task;
                await session.EndAsync();
                return session.Termination;
            })
        };
        SipInviteSession alice = h.Alice.Call(h.Bob, spawning);
        spawning.Session = alice;
        Task<SipInviteOutcome> outcome = alice.InviteAsync().AsTask();
        SipIncomingInvite invite = await h.Bob.NextInviteAsync(h);
        SipInviteSession bob = invite.Accept(new RecordingDescriptions("bob"));
        Task accepted = bob.AcceptAsync().AsTask();
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.WaitAsync(outcome)).Kind);
        await h.WaitAsync(accepted);
        await ReleaseAfterHandlerAsync(h, alice, handlerDone);
        SipSessionTermination? atReturn = await h.WaitAsync(spawning.Spawned!);

        Assert.Equal(SipSessionEndCause.LocalBye, atReturn?.Cause);
        await h.PumpUntilAsync(() => bob.Termination is not null);
        Assert.Equal(SipSessionEndCause.RemoteBye, bob.Termination!.Cause);
        Assert.Single(h.Sent(h.Alice, "BYE "));
    }

    [Fact]
    public async Task InfoHandler_AwaitingTheResponseAndEndAsync_DoesNotDeadlock()
    {
        await using var h = new SessionExtensionHarness([], []);
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        bool handlerFinished = false;
        uas.InfoHandler = async (request, token) =>
        {
            await request.SendResponseAsync(request.CreateResponse(486), token);
            await uas.EndAsync(cancellationToken: token);
            handlerFinished = true;
        };

        SipResponse info = await h.WaitAsync(uac.SendRequestAsync(SipMethod.Info, Dtmf('7')).AsTask());
        Assert.Equal(486, info.StatusCode);
        await h.PumpUntilAsync(() => handlerFinished && uas.Termination is not null && uac.Termination is not null);
        Assert.Equal(SipSessionEndCause.LocalBye, uas.Termination!.Cause);
        Assert.Equal(SipSessionEndCause.RemoteBye, uac.Termination!.Cause);
    }

    [Fact]
    public async Task InfoHandler_AwaitingATaskThatEndsTheSession_DoesNotDeadlock()
    {
        // While the handler runs, the item waits for it; a task the handler awaits is part of that wait, so its EndAsync
        // must not queue behind the item.
        await using var h = new SessionExtensionHarness([], []);
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        bool handlerFinished = false;
        uas.InfoHandler = async (_, _) =>
        {
            await Task.Run(() => uas.EndAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
            handlerFinished = true;
        };

        SipResponse info = await h.WaitAsync(uac.SendRequestAsync(SipMethod.Info, Dtmf('1')).AsTask());
        Assert.Equal(200, info.StatusCode);
        await h.PumpUntilAsync(() => handlerFinished && uas.Termination is not null && uac.Termination is not null);
        Assert.Equal(SipSessionEndCause.LocalBye, uas.Termination!.Cause);
    }

    [Fact]
    public async Task ReferHandler_AwaitingAcceptAndEndAsync_DoesNotDeadlock()
    {
        // The final NOTIFY is queued behind the immediate one and the BYE goes out before it; it still takes a CSeq above
        // the BYE's (it is built when sent), so the referrer accepts it in the dialog's remaining subscription usage.
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        bool handlerFinished = false;
        uas.ReferHandler = async (request, token) =>
        {
            await request.AcceptAsync(token);
            await request.NotifyAsync(200, cancellationToken: token);
            await uas.EndAsync(cancellationToken: token);
            handlerFinished = true;
        };

        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3")).AsTask());
        Assert.Equal(202, progress.Response.StatusCode);
        Assert.Equal(SipReferOutcome.Succeeded, (await h.WaitAsync(progress.Completion)).Outcome);
        await h.PumpUntilAsync(() => handlerFinished && uas.Termination is not null && uac.Termination is not null);
        Assert.Equal(SipSessionEndCause.LocalBye, uas.Termination!.Cause);
        IReadOnlyList<SipMessage> sent = h.Messages(h.Bob, "NOTIFY ").Concat(h.Messages(h.Bob, "BYE ")).ToList();
        Assert.Equal(sent.Count, sent.Select(m => m.CSeq.Number).Distinct().Count());
        Assert.Empty(h.Sent(h.Alice, "SIP/2.0 500"));
    }

    /// <summary>Releases the handler's task once the work item that ran the handler has finished.</summary>
    private static async Task ReleaseAfterHandlerAsync(SessionExtensionHarness h, SipInviteSession session, TaskCompletionSource release)
    {
        // An item queued now runs after the one that ran the handler.
        await h.WaitAsync(((ISipSessionExtensionContext)session).Executor.InvokeAsync(static _ => ValueTask.CompletedTask));
        release.SetResult();
    }

    private static SipMessage SipMessage(SipLoopPacket packet) => SipMessageParser.Parse(packet.Bytes, SipParseMode.Datagram).Message!;

    /// <summary>Delegates to another handler; on the final answer it starts a task and leaves it running.</summary>
    private sealed class SpawningDescriptions(ISipSessionDescriptionHandler inner) : ISipSessionDescriptionHandler
    {
        public SipInviteSession? Session { get; set; }

        public Func<SipInviteSession, Task<SipSessionTermination?>>? Spawn { get; set; }

        public Task<SipSessionTermination?>? Spawned { get; private set; }

        public IReadOnlyList<string> ContentTypes => inner.ContentTypes;

        public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken) => inner.CreateOfferAsync(context, cancellationToken);

        public ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken) => inner.AnswerAsync(offer, context, cancellationToken);

        public ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
        {
            if (!context.Provisional && Spawned is null && Spawn is not null && Session is not null)
            {
                Spawned = Spawn(Session);
            }

            return inner.ApplyAnswerAsync(answer, context, cancellationToken);
        }

        public void OfferFailed(SipOfferContext context, SipResponse? response) => inner.OfferFailed(context, response);

        public void AnswerDiscarded(SipOfferContext context) => inner.AnswerDiscarded(context);
    }
}
