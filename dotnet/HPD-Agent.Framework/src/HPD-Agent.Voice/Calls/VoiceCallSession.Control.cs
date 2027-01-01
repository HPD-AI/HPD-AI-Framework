using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Agent.Voice.Pipeline.Recording;
using HPD.Calls;
using HPD.Calls.Bridging;
using HPD.Calls.Sip;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice;

/// <summary>
/// The call actions that need the session (<see cref="ICallControl.TransferAsync"/>, <see cref="ICallControl.BridgeAsync"/>)
/// and what the call leaves behind when it ends: the transfer, the reply audio and the call recording.
/// </summary>
/// <remarks>
/// <para>
/// <b>Transfer.</b> A blind SIP transfer (REFER) through <see cref="SipCall.TransferAsync(string, SipTransferOptions?, CancellationToken)"/>.
/// Other call kinds cannot: WebRTC has no transfer, and the carrier routes have none in RealtimeMedia. On success the SIP
/// call ends with <see cref="CallEnd.Transferred"/>, and the session ends the call as for any hang-up (heard text
/// kept, channel closed, <see cref="CallTransferredEvent"/> then <see cref="CallEndedEvent"/>, ended hooks).
/// </para>
/// <para>
/// <b>Bridge.</b> The agent is held off the call first (its speech cut with the heard text kept, the call's speech
/// player held, the inbound pump paused, since the bridge must be the call's only audio reader), then the other party is
/// dialled through the runtime's dialer and, once connected, joined with <see cref="CallBridge"/>, which passes the
/// voice only, so that a handoff does not begin to pass pictures by itself (it clears both legs' outbound audio). The other party leaving gives the caller back to the agent: the pump and the player resume,
/// and the agent hears the caller's next words. The caller leaving ends the call and hangs up the other party.
/// </para>
/// </remarks>
internal sealed partial class VoiceCallSession
{
    private AgentChannel? _channel;
    private ThreadKey? _thread;
    private IOutboundSpeech? _outbound;
    private IInboundAudioPump? _pump;
    private CallAudioPlayer? _player;
    private CallRecorder? _recorder;
    private string? _transferTarget;
    private int _bridging;
    private ActiveBridge? _bridge;

    private static readonly TimeSpan OutcomeWait = TimeSpan.FromSeconds(5);

    public bool CanTransfer => _call is SipCall && _call.State == CallState.Connected;

    public bool CanBridge =>
        _call.State == CallState.Connected && _call.Audio.State is { CanReceive: true, CanSend: true } && _feature.CanDial;

    public bool IsBridged => Volatile.Read(ref _bridge) is not null;

    public async ValueTask TransferAsync(string target, CancellationToken cancellationToken)
    {
        if (_call is not SipCall sip)
            throw new NotSupportedException(
                $"Calls on route '{_call.Route}' cannot be transferred: only SIP calls can (a blind SIP transfer). Check " +
                "ICallControl.CanTransfer first, or bridge the caller to the target with BridgeAsync.");
        if (Interlocked.CompareExchange(ref _transferTarget, target, null) is not null)
            throw new InvalidOperationException($"Call {_call.Id} is being transferred already.");

        SipTransferOutcome outcome;
        try
        {
            outcome = await sip.TransferAsync(target, options: null, cancellationToken).ConfigureAwait(false);
        }
        catch (CallException exception)
        {
            Volatile.Write(ref _transferTarget, null);
            throw new CallTransferException(target, "NotConnected", null, $"The call could not be transferred: {exception.Message}", exception);
        }
        catch
        {
            Volatile.Write(ref _transferTarget, null);
            throw;
        }

        if (outcome.Transferred)
        {
            _logger.LogInformation("Call {CallId} was transferred to {Target}.", _call.Id, target);
            return;
        }
        Volatile.Write(ref _transferTarget, null);
        var status = outcome.StatusCode is { } code ? $" ({code} {outcome.ReasonPhrase})" : string.Empty;
        throw new CallTransferException(
            target, outcome.Kind.ToString(), outcome.StatusCode,
            $"The call was not transferred to {target}: {outcome.Kind}{status}. The call goes on.");
    }

    public async ValueTask BridgeAsync(string to, CancellationToken cancellationToken)
    {
        if (!_feature.CanDial)
            throw new NotSupportedException(
                "The runtime cannot place calls, so it cannot bridge: add a SIP route with AddSipCalls, set " +
                "VoiceOptions.Dialer, or host the calls in ASP.NET with AddVoiceCalls and a route that dials.");
        if (_call.Audio.State is not { CanReceive: true, CanSend: true })
            throw new NotSupportedException($"Call {_call.Id} does not carry audio both ways, so it cannot be bridged.");
        if (Interlocked.CompareExchange(ref _bridging, 1, 0) != 0)
            throw new InvalidOperationException($"Call {_call.Id} is bridged already.");

        Call? other = null;
        CallBridge bridge;
        try
        {
            await HoldAgentAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                other = await _feature.DialBridgeLegAsync(to, cancellationToken).ConfigureAwait(false);
                await other.WaitForConnectedAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (CallException exception)
            {
                throw new CallBridgeException(to, $"{to} could not be reached: {exception.Message}", exception);
            }
            if (_call.State != CallState.Connected)
                throw new CallBridgeException(to, "The caller hung up before the bridge started.");
            bridge = CallBridge.Start(_call, other, new CallBridgeOptions { Media = CallBridgeMedia.Voice, HangUpTogether = false });
        }
        catch
        {
            if (other is not null)
            {
                _feature.ForgetBridgeLeg(other.Id);
                await HangUpQuietlyAsync(other).ConfigureAwait(false);
            }
            ReleaseAgent();
            Volatile.Write(ref _bridging, 0);
            throw;
        }

        var active = new ActiveBridge(bridge, other, to, _feature.TimeProvider.GetTimestamp());
        Volatile.Write(ref _bridge, active);
        await PublishQuietlyAsync(new CallBridgedEvent(_call.Id, to, other.Id)).ConfigureAwait(false);
        active.Watching = WatchBridgeAsync(active);
    }

    // The agent leaves the call: its speech is cut (history keeps what the caller heard; the turn goes on, since a tool in
    // it may be the one bridging), nothing more is played, and the caller's audio is left to the bridge.
    private async Task HoldAgentAsync(CancellationToken cancellationToken)
    {
        if (_outbound is { } outbound && _channel is { } channel &&
            await outbound.InterruptAsync(cancellationToken).ConfigureAwait(false) is { } cut)
        {
            lock (_replacements)
                _replacements.Add(ReplaceWithHeardAsync(channel, cut));
        }
        if (_player is { } player)
            await player.HoldAsync(cancellationToken).ConfigureAwait(false);
        if (_pump is { } pump)
            await pump.PauseAsync(cancellationToken).ConfigureAwait(false);
    }

    private void ReleaseAgent()
    {
        _player?.Release();
        _pump?.Resume();
    }

    // Waits for the bridge to stop. The other party leaving gives the caller back to the agent; the caller leaving (or
    // the call ending on this side) hangs the other party up.
    private async Task WatchBridgeAsync(ActiveBridge active)
    {
        try
        {
            await active.Bridge.Completion.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Call {CallId}: the bridge to {To} failed.", _call.Id, active.To);
        }

        var otherLeft = ReferenceEquals(active.Bridge.EndedBy, active.Other) && _call.State == CallState.Connected;
        var endedBy = otherLeft ? "bridged-party"
            : ReferenceEquals(active.Bridge.EndedBy, _call) && _call.End is CallEnd.RemoteHungUp ? "caller"
            : "call-ended";
        if (!otherLeft)
            await HangUpQuietlyAsync(active.Other).ConfigureAwait(false);
        await PublishQuietlyAsync(new CallBridgeEndedEvent(
                _call.Id, active.Other.Id, endedBy, _feature.TimeProvider.GetElapsedTime(active.StartedAt)))
            .ConfigureAwait(false);
        Volatile.Write(ref _bridge, null);
        if (otherLeft)
            ReleaseAgent();
        Volatile.Write(ref _bridging, 0);
    }

    // The call ended: a bridge still running stops, its other party is hung up, and its end is written.
    private async Task EndBridgeAsync()
    {
        if (Volatile.Read(ref _bridge) is not { } active)
            return;
        await HangUpQuietlyAsync(active.Other).ConfigureAwait(false);
        if (active.Watching is { } watching)
        {
            try
            {
                await watching.WaitAsync(OutcomeWait).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Call {CallId}: the bridge to {To} did not stop within {Wait}.", _call.Id, active.To, OutcomeWait);
            }
        }
    }

    // Before CallEnded: the transfer, the reply audio still being stored, and the call recording.
    private async Task KeepCallOutcomeAsync(
        IVoiceEventSink events,
        ReplyAudioRecorder? replies,
        CallRecorder? recorder,
        AgentChannel? channel)
    {
        if (Volatile.Read(ref _transferTarget) is { } target && _call.End == CallEnd.Transferred)
            await PublishQuietlyAsync(events, new CallTransferredEvent(_call.Id, target)).ConfigureAwait(false);
        if (replies is not null)
            await replies.DrainAsync(OutcomeWait).ConfigureAwait(false);
        if (recorder is not null && channel is not null && _thread is { } thread)
            await StoreRecordingAsync(events, recorder, thread).ConfigureAwait(false);
    }

    private async Task StoreRecordingAsync(IVoiceEventSink events, CallRecorder recorder, ThreadKey thread)
    {
        try
        {
            if (await recorder.FinishAsync(_feature.Stopping).ConfigureAwait(false) is not { } recording)
                return;
            await using var wav = recording.Wav;
            var info = await _feature.Context.ContentStore.WriteAsync(
                    ContentScope.Create(thread.SessionId),
                    wav,
                    new ContentMetadata
                    {
                        ContentType = "audio/wav",
                        Name = $"call-{_call.Id}.wav",
                        Origin = ContentSource.Agent,
                        Tags = new Dictionary<string, string>
                        {
                            ["kind"] = "artifact",
                            ["artifact-kind"] = "call-recording",
                            ["call-id"] = _call.Id,
                            ["thread-id"] = thread.ThreadId
                        }
                    },
                    new ContentWriteOptions { Mode = ContentWriteMode.Create },
                    _feature.Stopping)
                .ConfigureAwait(false);
            await PublishQuietlyAsync(events, new CallRecordingCapturedEvent(
                    _call.Id, info.Address.ContentId, info.ContentType, recording.Duration, ["caller", "agent"]))
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Call {CallId}: storing the call recording failed.", _call.Id);
        }
    }

    private Task PublishQuietlyAsync(AgentEvent evt) =>
        _thread is { } thread
            ? PublishQuietlyAsync(new ThreadSink(_feature.Context, thread), evt)
            : Task.CompletedTask;

    private async Task PublishQuietlyAsync(IVoiceEventSink events, AgentEvent evt)
    {
        try
        {
            await events.PublishAsync(evt, _feature.Stopping).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Call {CallId}: recording {Event} failed.", _call.Id, evt.GetType().Name);
        }
    }

    private async Task HangUpQuietlyAsync(Call call)
    {
        try
        {
            await call.HangUpAsync(CallEnd.HungUp, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Hanging up call {CallId} failed.", call.Id);
        }
    }

    private sealed class ThreadSink(AgentRuntimeFeatureContext context, ThreadKey thread) : IVoiceEventSink
    {
        public async ValueTask PublishAsync(AgentEvent evt, CancellationToken cancellationToken = default) =>
            await context.PublishAsync(thread, evt, cancellationToken).ConfigureAwait(false);
    }

    private sealed class ActiveBridge(CallBridge bridge, Call other, string to, long startedAt)
    {
        public CallBridge Bridge { get; } = bridge;

        public Call Other { get; } = other;

        public string To { get; } = to;

        public long StartedAt { get; } = startedAt;

        public Task? Watching { get; set; }
    }
}
