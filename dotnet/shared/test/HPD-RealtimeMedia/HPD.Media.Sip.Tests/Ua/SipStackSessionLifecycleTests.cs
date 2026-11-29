#nullable enable

using HPD.Events.Struct;
using HPD.Media.Diagnostics;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// The stack's view of its INVITE sessions through the session host's lifecycle hooks (design 8.5, 12.3): sessions of both
/// roles are tracked and counted, disposal ends each the way its state requires (BYE, CANCEL, a final response), ended
/// sessions are counted by cause, and each emits a <see cref="SipSessionEndSample"/> with its cause and duration.
/// </summary>
public sealed class SipStackSessionLifecycleTests
{
    [Fact]
    public async Task AnsweredSessionsAreTrackedAndCountedLikePlacedOnes()
    {
        await using var h = new StackPairHarness();
        SipInviteSession? callee = null;
        h.Callee.IncomingInvite = (invite, token) =>
        {
            callee = invite.Accept(FixedDescriptions.Instance);
            h.Watch(callee);
            _ = callee.AcceptAsync().AsTask();
            return ValueTask.CompletedTask;
        };

        SipInviteSession caller = h.Call(FixedDescriptions.Instance);
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(caller.InviteAsync().AsTask())).Kind);
        await h.RunUntilAsync(() => callee is { State: SipInviteSessionState.Confirmed }, TimeSpan.FromSeconds(5));

        Assert.Equal(1, h.Caller.Statistics.SessionsCreated);
        Assert.Equal(1, h.Caller.Statistics.SessionsActive);
        Assert.Equal(1, h.Callee.Statistics.SessionsCreated);
        Assert.Equal(1, h.Callee.Statistics.SessionsActive);

        await h.RunAsync(caller.EndAsync().AsTask());
        await h.RunUntilAsync(() => callee!.State == SipInviteSessionState.Terminated, TimeSpan.FromSeconds(5));

        Assert.Equal(0, h.Caller.Statistics.SessionsActive);
        Assert.Equal(0, h.Callee.Statistics.SessionsActive);
        Assert.Equal(1, h.Caller.Statistics.GetSessionsEnded(SipSessionEndCause.LocalBye));
        Assert.Equal(1, h.Callee.Statistics.GetSessionsEnded(SipSessionEndCause.RemoteBye));
        Assert.Equal(0, h.Callee.Statistics.GetSessionsEnded(SipSessionEndCause.LocalBye));
    }

    [Fact]
    public async Task DisposingTheCalleeStackSendsByeInItsConfirmedSessions()
    {
        await using var h = new StackPairHarness();
        SipInviteSession? callee = null;
        h.Callee.IncomingInvite = (invite, token) =>
        {
            callee = invite.Accept(FixedDescriptions.Instance);
            h.Watch(callee);
            _ = callee.AcceptAsync().AsTask();
            return ValueTask.CompletedTask;
        };

        SipInviteSession caller = h.Call(FixedDescriptions.Instance);
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(caller.InviteAsync().AsTask())).Kind);
        await h.RunUntilAsync(() => callee is { State: SipInviteSessionState.Confirmed }, TimeSpan.FromSeconds(5));

        await h.DisposeStackAsync(h.Callee);
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Terminated, TimeSpan.FromSeconds(5));

        Assert.Single(h.Network.Log, p => p.From.Equals(StackPairHarness.CalleeEndPoint) && p.Text.StartsWith("BYE ", StringComparison.Ordinal));
        Assert.Equal(SipSessionEndCause.RemoteBye, caller.Termination!.Cause);
        Assert.Equal(SipSessionEndCause.LocalBye, callee!.Termination!.Cause);
        Assert.Equal(1, h.Callee.Statistics.GetSessionsEnded(SipSessionEndCause.LocalBye));
        Assert.Equal(0, h.Callee.Statistics.SessionsActive);
    }

    [Fact]
    public async Task DisposingTheCalleeStackRejectsItsUnansweredSessions()
    {
        await using var h = new StackPairHarness();
        SipInviteSession? callee = null;
        h.Callee.IncomingInvite = (invite, token) =>
        {
            callee = invite.Accept(FixedDescriptions.Instance);
            h.Watch(callee);
            _ = callee.SendProvisionalAsync(180).AsTask();
            return ValueTask.CompletedTask;
        };

        SipInviteSession caller = h.Call(FixedDescriptions.Instance);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early, TimeSpan.FromSeconds(5));

        await h.DisposeStackAsync(h.Callee);
        SipInviteOutcome outcome = await h.RunAsync(invite);

        Assert.Equal(SipInviteOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal(603, outcome.Response!.StatusCode);
        Assert.Equal(SipSessionEndCause.LocalReject, callee!.Termination!.Cause);
        Assert.Equal(1, h.Callee.Statistics.GetSessionsEnded(SipSessionEndCause.LocalReject));
    }

    [Fact]
    public async Task DisposingTheCallerStackCancelsItsEarlySessions()
    {
        await using var h = new StackPairHarness();
        SipInviteSession? callee = null;
        h.Callee.IncomingInvite = (invite, token) =>
        {
            callee = invite.Accept(FixedDescriptions.Instance);
            h.Watch(callee);
            _ = callee.SendProvisionalAsync(180).AsTask();
            return ValueTask.CompletedTask;
        };

        SipInviteSession caller = h.Call(FixedDescriptions.Instance);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early, TimeSpan.FromSeconds(5));

        await h.DisposeStackAsync(h.Caller);
        await h.RunUntilAsync(() => callee!.State == SipInviteSessionState.Terminated, TimeSpan.FromSeconds(5));

        Assert.Single(h.Network.Log, p => p.From.Equals(StackPairHarness.CallerEndPoint) && p.Text.StartsWith("CANCEL ", StringComparison.Ordinal));
        Assert.Equal(SipSessionEndCause.RemoteCancel, callee!.Termination!.Cause);
        Assert.Equal(SipInviteOutcomeKind.Cancelled, (await invite).Kind);
        Assert.Equal(1, h.Caller.Statistics.GetSessionsEnded(SipSessionEndCause.LocalCancel));
        Assert.Equal(1, h.Callee.Statistics.GetSessionsEnded(SipSessionEndCause.RemoteCancel));
        Assert.Equal(0, h.Caller.Statistics.SessionsActive);
    }

    [Fact]
    public async Task EndedSessionsEmitTheirCauseAndDuration()
    {
        using var callerHub = new StructEventHub();
        using var calleeHub = new StructEventHub();
        using StructEventInbox<SipSessionEndSample> callerSamples = Inbox(callerHub);
        using StructEventInbox<SipSessionEndSample> calleeSamples = Inbox(calleeHub);
        await using var h = new StackPairHarness(
            configure: o => o with { Telemetry = SipTelemetry.CreateEmitters(callerHub) },
            configureCallee: o => o with { Telemetry = SipTelemetry.CreateEmitters(calleeHub) });
        SipInviteSession? callee = null;
        h.Callee.IncomingInvite = (invite, token) =>
        {
            callee = invite.Accept(FixedDescriptions.Instance);
            h.Watch(callee);
            _ = callee.AcceptAsync().AsTask();
            return ValueTask.CompletedTask;
        };

        SipInviteSession caller = h.Call(FixedDescriptions.Instance);
        TimeSpan created = h.Clock.Elapsed;
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(caller.InviteAsync().AsTask())).Kind);
        await h.RunAsync(TimeSpan.FromSeconds(2.5));
        await h.RunAsync(caller.EndAsync().AsTask());
        TimeSpan ended = h.Clock.Elapsed;
        await h.RunUntilAsync(() => callee!.State == SipInviteSessionState.Terminated, TimeSpan.FromSeconds(5));

        Assert.True(callerSamples.TryRead(out SipSessionEndSample callerSample));
        Assert.False(callerSamples.TryRead(out _));
        Assert.Equal(SipTelemetrySessionEndCause.LocalBye, callerSample.Cause);
        Assert.InRange(callerSample.DurationMs, 2_500, (long)(ended - created).TotalMilliseconds);

        Assert.True(calleeSamples.TryRead(out SipSessionEndSample calleeSample));
        Assert.Equal(SipTelemetrySessionEndCause.RemoteBye, calleeSample.Cause);
        Assert.InRange(calleeSample.DurationMs, 2_500, (long)(ended - created).TotalMilliseconds);
    }

    [Theory]
    [InlineData(SipSessionEndCause.LocalBye, null, SipTelemetrySessionEndCause.LocalBye)]
    [InlineData(SipSessionEndCause.RemoteBye, null, SipTelemetrySessionEndCause.RemoteBye)]
    [InlineData(SipSessionEndCause.LocalCancel, null, SipTelemetrySessionEndCause.LocalCancel)]
    [InlineData(SipSessionEndCause.RemoteCancel, null, SipTelemetrySessionEndCause.RemoteCancel)]
    [InlineData(SipSessionEndCause.LocalReject, null, SipTelemetrySessionEndCause.Rejected)]
    [InlineData(SipSessionEndCause.RemoteReject, null, SipTelemetrySessionEndCause.Rejected)]
    [InlineData(SipSessionEndCause.Redirected, null, SipTelemetrySessionEndCause.Redirected)]
    [InlineData(SipSessionEndCause.AckTimeout, null, SipTelemetrySessionEndCause.AckTimeout)]
    [InlineData(SipSessionEndCause.SessionExpired, null, SipTelemetrySessionEndCause.SessionExpired)]
    [InlineData(SipSessionEndCause.PrackTimeout, null, SipTelemetrySessionEndCause.PrackTimeout)]
    [InlineData(SipSessionEndCause.Timeout, null, SipTelemetrySessionEndCause.Timeout)]
    [InlineData(SipSessionEndCause.TransportFailed, null, SipTelemetrySessionEndCause.TransportFailed)]
    [InlineData(SipSessionEndCause.AuthenticationFailed, null, SipTelemetrySessionEndCause.AuthenticationFailed)]
    [InlineData(SipSessionEndCause.OfferAnswerFailed, "answer not acceptable", SipTelemetrySessionEndCause.AnswerNotAcceptable)]
    [InlineData(SipSessionEndCause.OfferAnswerFailed, "no answer in ACK", SipTelemetrySessionEndCause.MissingAnswer)]
    [InlineData(SipSessionEndCause.OfferAnswerFailed, "no answer in PRACK", SipTelemetrySessionEndCause.MissingAnswer)]
    [InlineData(SipSessionEndCause.DialogTerminated, null, SipTelemetrySessionEndCause.DialogTerminated)]
    [InlineData(SipSessionEndCause.Disposed, null, SipTelemetrySessionEndCause.Disposed)]
    public void EveryEndCauseMapsToItsTelemetryCause(SipSessionEndCause cause, string? reasonText, SipTelemetrySessionEndCause expected)
    {
        var end = new SipSessionTermination(cause, SipSessionEndedBy.Local) { Reason = reasonText is null ? null : new SipReason("SIP", 488, reasonText) };
        Assert.Equal(expected, SipStack.TelemetryCause(end));
    }

    [Fact]
    public void EveryEndCauseIsCovered()
    {
        Assert.Equal(16, Enum.GetValues<SipSessionEndCause>().Length);
    }

    private static StructEventInbox<SipSessionEndSample> Inbox(StructEventHub hub) =>
        hub.Route<SipSessionEndSample>(RealtimeMediaTelemetry.RouteOptions).CreateInbox(new StructEventInboxOptions
        {
            Capacity = 16,
            OverflowMode = StructEventOverflowMode.DropOldest
        });
}
