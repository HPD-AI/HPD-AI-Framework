#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design 12.2, call level: answer with audio both ways, hang-up from either side and its Reason, CANCEL while ringing,
/// reject, redirect (followed and not), ring then answer, ring timeout 480, outbound ringing timeout, max duration, and
/// dispose in every state, between two loopback stacks.
/// </summary>
public sealed class SipCallLifecycleTests
{
    [Fact]
    public async Task Answer_AudioBothWays_CalleeHangsUp_WithNormalClearing()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall outgoing, SipAudioCall incoming) = await CallKit.ConnectAsync(a, b);
        await using AudioTap atA = AudioTap.Of(outgoing);
        await using AudioTap atB = AudioTap.Of(incoming);

        Assert.Equal(AudioCallDirection.Outbound, outgoing.Direction);
        Assert.Equal(AudioCallDirection.Inbound, incoming.Direction);
        Assert.Equal(AudioCallState.Connected, outgoing.State);
        Assert.Equal(AudioCallState.Connected, incoming.State);
        Assert.Equal(SipCallProgress.None, outgoing.Progress);
        Assert.Equal("callee", incoming.Info.CalledUri.User);
        Assert.Equal("caller", incoming.Info.CallerUri.User);
        Assert.Equal("caller", outgoing.Info.CallerUri.User);
        Assert.Same(incoming.Info.Request, incoming.SipSession.Request);

        Assert.True(await CallKit.CarriesToneAsync(outgoing, atB, 440), "The callee should hear the caller.");
        Assert.True(await CallKit.CarriesToneAsync(incoming, atA, 880), "The caller should hear the callee.");
        Assert.True(outgoing.Statistics.ReceivedPackets > 0);

        await incoming.HangUpAsync();
        await outgoing.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.HungUp, incoming.End);
        Assert.Equal(AudioCallEnd.RemoteHungUp, outgoing.End);
        Assert.Equal(SipSessionEndCause.RemoteBye, outgoing.Termination!.Cause);
        Assert.Equal(new SipReason("Q.850", 16, null), outgoing.Termination.Reason);
        Assert.Contains(b.Sent(m => CallKit.IsRequest(m, "BYE")), bye => CallKit.Header(bye, "Reason") == "Q.850;cause=16");
    }

    [Fact]
    public async Task CallerHangsUp_WithChosenReason()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall outgoing, SipAudioCall incoming) = await CallKit.ConnectAsync(a, b);

        await outgoing.HangUpAsync(new SipReason("Q.850", 31, "normal unspecified"));
        await incoming.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.HungUp, outgoing.End);
        Assert.Equal(AudioCallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(31, incoming.Termination!.Reason!.Cause);
        Assert.Equal(AudioCallState.Closed, outgoing.State);
    }

    [Fact]
    public async Task CallerHangsUpWhileRinging_SendsCancel_CalleeEndsRemoteHungUp()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        await incoming.RingAsync(TimeSpan.FromSeconds(30));
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.Ringing, "caller sees ringing");
        Assert.Equal(AudioCallState.Connecting, outgoing.State);
        Assert.Equal(SipCallProgress.Ringing, incoming.Progress);

        await outgoing.HangUpAsync();
        await incoming.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.HungUp, outgoing.End);
        Assert.Equal(AudioCallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(SipSessionEndCause.RemoteCancel, incoming.Termination!.Cause);
        Assert.NotEmpty(a.Sent(m => CallKit.IsRequest(m, "CANCEL")));
    }

    [Theory]
    [InlineData(486, AudioCallFailure.RemoteBusy)]
    [InlineData(603, AudioCallFailure.Declined)]
    [InlineData(404, AudioCallFailure.NotFound)]
    public async Task Reject_CallerFailsWithMappedReason_CalleeEndsRejected(int status, AudioCallFailure expected)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());

        await incoming.RejectAsync(status);
        await outgoing.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Rejected, incoming.End);
        Assert.Equal(AudioCallEnd.Failed, outgoing.End);
        Assert.Equal(expected, outgoing.Failure);
        Assert.Equal(status, outgoing.Termination!.StatusCode);
        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(() => outgoing.WaitForConnectedAsync());
        Assert.Equal(expected, failure.Reason);
        await Assert.ThrowsAsync<AudioCallException>(() => incoming.AnswerAsync().AsTask());
    }

    [Fact]
    public async Task Redirect_NotFollowed_FailsUnreachableWithContactOnTermination()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"), CallKit.Options with { FollowRedirects = false });
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        SipUri elsewhere = SipUri.Parse("sip:other@127.0.0.1:5999");

        await incoming.RedirectAsync(elsewhere);
        await outgoing.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Rejected, incoming.End);
        Assert.Equal(AudioCallFailure.Unreachable, outgoing.Failure);
        Assert.Equal(302, outgoing.Termination!.StatusCode);
        Assert.Contains("sip:other@127.0.0.1:5999", outgoing.Termination.Response!.Headers.Get(SipHeaderNames.Contact), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redirect_Followed_ReachesTheNewTarget()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        await using CallStack c = await CallStack.StartAsync("c");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall redirected = CallKit.Incoming(await b.NextInviteAsync());
        await redirected.RedirectAsync(c.Uri("moved"));

        SipIncomingInvite second = await c.NextInviteAsync();
        Assert.Equal("moved", second.Request.RequestUri.User);
        Assert.Equal(outgoing.SipSession.CallId, second.Request.CallId);
        SipAudioCall incoming = CallKit.Incoming(second);
        await incoming.AnswerAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        await using AudioTap atC = AudioTap.Of(incoming);
        Assert.True(await CallKit.CarriesToneAsync(outgoing, atC, 440));
        await outgoing.HangUpAsync();
        await incoming.WaitForEndAsync().WithTimeout();
    }

    [Fact]
    public async Task RingThenAnswer_ProgressRingingThenConnected()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        var seen = new List<SipCallProgress>();
        Task watching = Task.Run(async () =>
        {
            await foreach (SipCallProgress progress in outgoing.ReadProgressAsync())
            {
                lock (seen)
                {
                    seen.Add(progress);
                }
            }
        });
        await CallKit.EventuallyAsync(() => { lock (seen) { return seen.Count == 1; } }, "the reader starts at the current progress");
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        Assert.Equal(AudioCallState.New, incoming.State);
        await incoming.RingAsync(TimeSpan.FromSeconds(30));
        await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.Ringing, "ringing");
        await incoming.AnswerAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();
        Assert.Equal(SipCallProgress.None, outgoing.Progress);

        await outgoing.HangUpAsync();
        await watching.WithTimeout();
        lock (seen)
        {
            Assert.Equal([SipCallProgress.None, SipCallProgress.Trying, SipCallProgress.Ringing, SipCallProgress.None], seen);
        }
    }

    [Fact]
    public async Task RingTimeout_Refuses480_BothSidesNoAnswer()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());

        await incoming.RingAsync(TimeSpan.FromMilliseconds(600));
        await incoming.WaitForEndAsync().WithTimeout();
        await outgoing.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.NoAnswer, incoming.Failure);
        Assert.Equal(AudioCallEnd.Failed, incoming.End);
        Assert.Equal(AudioCallFailure.NoAnswer, outgoing.Failure);
        Assert.Equal(480, outgoing.Termination!.StatusCode);
    }

    [Fact]
    public async Task OutboundRingingTimeout_CancelsWithNoAnswer()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        Task attempt = outgoing.StartOutboundAsync(TimeSpan.FromMilliseconds(800));
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        await incoming.RingAsync(TimeSpan.FromSeconds(30));

        await attempt.WithTimeout();
        await outgoing.WaitForEndAsync().WithTimeout();
        await incoming.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.NoAnswer, outgoing.Failure);
        Assert.Equal(AudioCallEnd.RemoteHungUp, incoming.End);
        string cancel = Assert.Single(a.Sent(m => CallKit.IsRequest(m, "CANCEL")));
        Assert.Equal("Q.850;cause=19;text=\"no answer\"", CallKit.Header(cancel, "Reason"));
    }

    [Fact]
    public async Task MaxCallDuration_ByeWithMaxDurationReason()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall outgoing, SipAudioCall incoming) = await CallKit.ConnectAsync(a, b, CallKit.Options with { MaxCallDuration = TimeSpan.FromMilliseconds(700) });

        await outgoing.WaitForEndAsync().WithTimeout();
        await incoming.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.HungUp, outgoing.End);
        Assert.Null(outgoing.Failure);
        Assert.Equal(AudioCallEnd.RemoteHungUp, incoming.End);
        Assert.Equal(new SipReason("Q.850", 16, "max duration"), incoming.Termination!.Reason);
    }

    [Fact]
    public async Task IncomingDisposedBeforeAnswer_Declines603()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());

        await incoming.DisposeAsync();
        await outgoing.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.Declined, outgoing.Failure);
        Assert.Equal(603, outgoing.Termination!.StatusCode);
    }

    [Fact]
    public async Task IncomingHostStoppedBeforeAnswer_Refuses503WithRetryAfter()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        await incoming.RingAsync(TimeSpan.FromSeconds(30));

        await incoming.HangUpAsync(AudioCallEnd.HostStopped);
        await outgoing.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.HostStopped, incoming.End);
        Assert.Equal(AudioCallFailure.Unreachable, outgoing.Failure);
        Assert.Equal(503, outgoing.Termination!.StatusCode);
        Assert.Equal("5", outgoing.Termination.Response!.Headers.Get(SipHeaderNames.RetryAfter));
    }

    public enum DisposeAt
    {
        OutboundNotStarted,
        OutboundRinging,
        OutboundEarlyMedia,
        IncomingNew,
        IncomingRinging,
        IncomingEarlyMedia,
        Connected,
        OnHold
    }

    [Theory]
    [InlineData(DisposeAt.OutboundNotStarted)]
    [InlineData(DisposeAt.OutboundRinging)]
    [InlineData(DisposeAt.OutboundEarlyMedia)]
    [InlineData(DisposeAt.IncomingNew)]
    [InlineData(DisposeAt.IncomingRinging)]
    [InlineData(DisposeAt.IncomingEarlyMedia)]
    [InlineData(DisposeAt.Connected)]
    [InlineData(DisposeAt.OnHold)]
    public async Task Dispose_InEveryState_EndsBothSidesAndReleasesMedia(DisposeAt at)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall outgoing = CallKit.Dial(a, b.Uri("callee"));
        if (at == DisposeAt.OutboundNotStarted)
        {
            await outgoing.DisposeAsync();
            Assert.Equal(AudioCallState.Closed, outgoing.State);
            Assert.Equal(SipInviteSessionState.Terminated, outgoing.SipSession.State);
            Assert.Null(outgoing.Session);
            return;
        }

        _ = outgoing.StartOutboundAsync(CallKit.Timeout);
        SipAudioCall incoming = CallKit.Incoming(await b.NextInviteAsync());
        SipAudioCall disposed;
        SipAudioCall other;
        switch (at)
        {
            case DisposeAt.OutboundRinging:
                await incoming.RingAsync(TimeSpan.FromSeconds(30));
                await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.Ringing, "ringing");
                (disposed, other) = (outgoing, incoming);
                break;
            case DisposeAt.OutboundEarlyMedia:
                await incoming.StartEarlyMediaAsync();
                await CallKit.EventuallyAsync(() => outgoing.Progress == SipCallProgress.EarlyMedia, "early media");
                (disposed, other) = (outgoing, incoming);
                break;
            case DisposeAt.IncomingNew:
                (disposed, other) = (incoming, outgoing);
                break;
            case DisposeAt.IncomingRinging:
                await incoming.RingAsync(TimeSpan.FromSeconds(30));
                (disposed, other) = (incoming, outgoing);
                break;
            case DisposeAt.IncomingEarlyMedia:
                await incoming.StartEarlyMediaAsync();
                (disposed, other) = (incoming, outgoing);
                break;
            case DisposeAt.Connected:
                await incoming.AnswerAsync();
                await outgoing.WaitForConnectedAsync().WithTimeout();
                (disposed, other) = (outgoing, incoming);
                break;
            default:
                await incoming.AnswerAsync();
                await outgoing.WaitForConnectedAsync().WithTimeout();
                await outgoing.HoldAsync();
                (disposed, other) = (incoming, outgoing);
                break;
        }

        await disposed.DisposeAsync();
        await other.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallState.Closed, disposed.State);
        Assert.Equal(AudioCallEnd.HungUp, disposed.End);
        Assert.Null(disposed.Session);
        Assert.Equal(SipInviteSessionState.Terminated, disposed.SipSession.State);
        await CallKit.EventuallyAsync(() => other.State == AudioCallState.Closed, "the other side closes");
        Assert.Null(other.Session);
        Assert.True(other.End is AudioCallEnd.RemoteHungUp or AudioCallEnd.Failed, $"The other side ended {other.End} {other.Failure}.");
    }
}
