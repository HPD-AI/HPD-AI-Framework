#nullable enable

using HPD.Calls;
using HPD.Audio.Primitives;

namespace HPD.Calls.Tests;

public sealed class DtmfAndOutboundTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly AudioFormat Pcm = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData('0', DtmfDigit.Zero)]
    [InlineData('1', DtmfDigit.One)]
    [InlineData('2', DtmfDigit.Two)]
    [InlineData('3', DtmfDigit.Three)]
    [InlineData('4', DtmfDigit.Four)]
    [InlineData('5', DtmfDigit.Five)]
    [InlineData('6', DtmfDigit.Six)]
    [InlineData('7', DtmfDigit.Seven)]
    [InlineData('8', DtmfDigit.Eight)]
    [InlineData('9', DtmfDigit.Nine)]
    [InlineData('*', DtmfDigit.Star)]
    [InlineData('#', DtmfDigit.Pound)]
    [InlineData('A', DtmfDigit.A)]
    [InlineData('B', DtmfDigit.B)]
    [InlineData('C', DtmfDigit.C)]
    [InlineData('D', DtmfDigit.D)]
    public void Digits_ParseAndFormatEveryKeypadCharacter(char c, DtmfDigit expected)
    {
        Assert.True(DtmfDigits.TryParse(c, out DtmfDigit digit));
        Assert.Equal(expected, digit);
        Assert.Equal(c, DtmfDigits.ToChar(digit));

        Assert.True(DtmfDigits.TryParse(char.ToLowerInvariant(c), out DtmfDigit lower));
        Assert.Equal(expected, lower);
    }

    [Fact]
    public void Digits_UseRfc4733EventCodes()
    {
        Assert.Equal(10, (int)DtmfDigit.Star);
        Assert.Equal(11, (int)DtmfDigit.Pound);
        Assert.Equal(12, (int)DtmfDigit.A);
        Assert.Equal(15, (int)DtmfDigit.D);
    }

    [Theory]
    [InlineData('E')]
    [InlineData('e')]
    [InlineData('w')]
    [InlineData('W')]
    [InlineData(',')]
    [InlineData(' ')]
    [InlineData('+')]
    public void Digits_RejectOtherCharacters(char c)
    {
        Assert.False(DtmfDigits.TryParse(c, out _));
    }

    [Fact]
    public void Digits_ToChar_RejectsUndefinedValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DtmfDigits.ToChar((DtmfDigit)16));
    }

    [Fact]
    public async Task ReadDtmf_EveryReaderSeesEveryDigit_WithoutReplay()
    {
        await using var call = new DtmfCall();
        call.Connect();
        call.Publish(DtmfDigit.Nine, 0);

        IAsyncEnumerator<DtmfEvent> first = await SubscribeAsync(call);
        IAsyncEnumerator<DtmfEvent> second = await SubscribeAsync(call);
        call.Publish(DtmfDigit.One, 1);
        call.Publish(DtmfDigit.Star, 2);
        call.Publish(DtmfDigit.D, 3);
        await call.HangUpAsync();

        DtmfDigit[] expected = [DtmfDigit.One, DtmfDigit.Star, DtmfDigit.D];
        Assert.Equal(expected, (await DrainAsync(first)).Select(e => e.Digit));
        Assert.Equal(expected, (await DrainAsync(second)).Select(e => e.Digit));
    }

    [Fact]
    public async Task ReadDtmf_CarriesTheEventAsPublished()
    {
        await using var call = new DtmfCall();
        IAsyncEnumerator<DtmfEvent> reader = await SubscribeAsync(call);
        var published = new DtmfEvent(DtmfDigit.Pound, DtmfSource.Carrier, Epoch, TimeSpan.FromMilliseconds(120));
        call.PublishEvent(published);
        await call.HangUpAsync();

        Assert.Equal([published], await DrainAsync(reader));
    }

    [Fact]
    public async Task ReadDtmf_CompletesWhenTheCallHangsUp()
    {
        var call = new DtmfCall();
        call.Connect();
        Task<List<DtmfEvent>> reading = ReadAllAsync(call);
        await Task.Delay(50);

        await call.HangUpAsync();

        Assert.Empty(await reading.WaitAsync(Timeout));
    }

    [Fact]
    public async Task ReadDtmf_AfterClose_CompletesAtOnce()
    {
        var call = new DtmfCall();
        await call.HangUpAsync();
        call.Publish(DtmfDigit.One, 0);

        Assert.Empty(await ReadAllAsync(call).WaitAsync(Timeout));
    }

    [Fact]
    public async Task ReadDtmf_SlowReader_KeepsTheLast64()
    {
        var call = new DtmfCall();
        IAsyncEnumerator<DtmfEvent> reader = await SubscribeAsync(call);
        for (int i = 0; i < 100; i++)
        {
            call.Publish((DtmfDigit)(i % 16), i);
        }

        await call.HangUpAsync();

        // The reader's in-flight read may take one digit while the rest arrive; beyond that it
        // holds only the newest 64.
        List<DtmfEvent> events = await DrainAsync(reader);
        if (events.Count == 65)
        {
            Assert.True(events[0].StartedAt < Epoch.AddSeconds(36));
            events.RemoveAt(0);
        }

        Assert.Equal(64, events.Count);
        Assert.Equal(Enumerable.Range(36, 64).Select(i => Epoch.AddSeconds(i)), events.Select(e => e.StartedAt));
    }

    [Fact]
    public async Task ReadDtmf_CanceledReader_StopsWithoutAffectingOthers()
    {
        await using var call = new DtmfCall();
        using var cancel = new CancellationTokenSource();
        IAsyncEnumerator<DtmfEvent> canceled = await SubscribeAsync(call, cancel.Token);
        IAsyncEnumerator<DtmfEvent> kept = await SubscribeAsync(call);

        await cancel.CancelAsync();
        call.Publish(DtmfDigit.Five, 0);
        await call.HangUpAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await DrainAsync(canceled));
        Assert.Equal([DtmfDigit.Five], (await DrainAsync(kept)).Select(e => e.Digit));
    }

    [Fact]
    public async Task SendDtmf_ArgumentErrors_ComeFirst()
    {
        // Neither able to send nor connected: argument errors still win.
        await using var call = new DtmfCall();

        await Assert.ThrowsAsync<ArgumentNullException>(async () => await call.Dtmf.SendAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(async () => await call.Dtmf.SendAsync(""));
        ArgumentException bad = await Assert.ThrowsAsync<ArgumentException>(async () => await call.Dtmf.SendAsync("12E4"));
        Assert.Equal("digits", bad.ParamName);
        ArgumentException badFirst = await Assert.ThrowsAsync<ArgumentException>(async () => await call.Dtmf.SendAsync("w", TimeSpan.FromMilliseconds(1)));
        Assert.Equal("digits", badFirst.ParamName);

        ArgumentOutOfRangeException shortTone = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await call.Dtmf.SendAsync("1", TimeSpan.FromMilliseconds(39)));
        Assert.Equal("toneDuration", shortTone.ParamName);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await call.Dtmf.SendAsync("1", TimeSpan.FromSeconds(5) + TimeSpan.FromTicks(1)));
    }

    [Fact]
    public async Task SendDtmf_WhenTheCallCannotSend_ThrowsNotSupported()
    {
        await using var call = new DtmfCall();
        call.Connect();

        Assert.False(call.Dtmf.CanSend);
        await Assert.ThrowsAsync<NotSupportedException>(async () => await call.Dtmf.SendAsync("123"));
    }

    [Fact]
    public async Task SendDtmf_NotSupported_ComesBeforeTheStateCheck()
    {
        await using var call = new DtmfCall();

        await Assert.ThrowsAsync<NotSupportedException>(async () => await call.Dtmf.SendAsync("123"));
    }

    [Fact]
    public async Task SendDtmf_BeforeConnected_ThrowsInvalidState()
    {
        await using var call = new DtmfCall(canSend: true);

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await call.Dtmf.SendAsync("1"));
        Assert.Equal(CallFailure.InvalidState, error.Reason);
        Assert.Empty(call.Sent);
    }

    [Fact]
    public async Task SendDtmf_AfterHangUp_ThrowsInvalidState()
    {
        var call = new DtmfCall(canSend: true);
        call.Connect();
        await call.HangUpAsync();

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await call.Dtmf.SendAsync("1"));
        Assert.Equal(CallFailure.InvalidState, error.Reason);
    }

    [Fact]
    public async Task SendDtmf_CallEndingMidSend_IsInvalidState()
    {
        await using var call = new DtmfCall(canSend: true) { MediaDisposedDuringSend = true };
        call.Connect();

        CallException error = await Assert.ThrowsAsync<CallException>(async () => await call.Dtmf.SendAsync("12"));
        Assert.Equal(CallFailure.InvalidState, error.Reason);
    }

    [Fact]
    public async Task SendDtmf_PassesParsedDigitsAndTone_ToTheCallKind()
    {
        await using var call = new DtmfCall(canSend: true);
        call.Connect();

        await call.Dtmf.SendAsync("09*#aBcD");
        await call.Dtmf.SendAsync("5", TimeSpan.FromMilliseconds(40));
        await call.Dtmf.SendAsync("6", TimeSpan.FromSeconds(5));

        Assert.Equal(3, call.Sent.Count);
        Assert.Equal(
            [DtmfDigit.Zero, DtmfDigit.Nine, DtmfDigit.Star, DtmfDigit.Pound, DtmfDigit.A, DtmfDigit.B, DtmfDigit.C, DtmfDigit.D],
            call.Sent[0].Digits);
        Assert.Equal(TimeSpan.FromMilliseconds(100), call.Sent[0].Tone);
        Assert.Equal(TimeSpan.FromMilliseconds(40), call.Sent[1].Tone);
        Assert.Equal(TimeSpan.FromSeconds(5), call.Sent[2].Tone);
    }

    [Fact]
    public async Task SendDtmfCore_Default_ThrowsNotSupported()
    {
        await using var call = new DtmfCall(canSend: true, overrideCore: false);
        call.Connect();

        await Assert.ThrowsAsync<NotSupportedException>(async () => await call.Dtmf.SendAsync("1"));
    }

    [Fact]
    public async Task Outbound_BeforeAttach_DropsFrames()
    {
        await using var call = new DtmfCall();
        IClearableAudioSink outbound = Assert.IsAssignableFrom<IClearableAudioSink>(call.Audio.Outbound);

        Assert.True(outbound.TryWrite(Frame()));
        await outbound.WriteAsync(Frame());
        Assert.Equal(TimeSpan.Zero, outbound.QueuedDuration);
        await outbound.ClearAsync();
        await call.Audio.ClearAsync();

        var target = new FakeClearableSink();
        call.AttachTarget(target);
        Assert.Equal(0, target.Written);
    }

    [Fact]
    public async Task Outbound_AttachedButNotOpen_DropsFramesUntilOpened()
    {
        await using var call = new DtmfCall();
        var target = new FakeClearableSink();
        call.AttachTarget(target, open: false);
        IAudioSink outbound = call.Audio.Outbound!;

        // Attached early (as for early media) but not opened: the application is not heard yet.
        Assert.True(outbound.TryWrite(Frame()));
        await outbound.WriteAsync(Frame());
        await outbound.FlushAsync();
        Assert.Equal(0, target.Written);
        Assert.Equal(AudioSinkState.Open, outbound.State);

        call.Open();
        Assert.True(outbound.TryWrite(Frame()));
        await outbound.WriteAsync(Frame());
        Assert.Equal(2, target.Written);

        // Opening again changes nothing.
        call.Open();
        Assert.True(outbound.TryWrite(Frame()));
        Assert.Equal(3, target.Written);
    }

    [Fact]
    public async Task Outbound_OpenedBeforeAnyTarget_ForwardsOnceATargetIsAttached()
    {
        await using var call = new DtmfCall();
        call.Open();
        Assert.True(call.Audio.Outbound!.TryWrite(Frame()));

        var target = new FakeClearableSink();
        call.AttachTarget(target, open: false);
        Assert.True(call.Audio.Outbound.TryWrite(Frame()));
        Assert.Equal(1, target.Written);
    }

    [Fact]
    public async Task Outbound_ReplacingTheTarget_KeepsTheGateState()
    {
        await using var call = new DtmfCall();
        var first = new FakeClearableSink();
        var second = new FakeClearableSink();
        call.AttachTarget(first, open: false);
        call.AttachTarget(second, open: false);
        Assert.True(call.Audio.Outbound!.TryWrite(Frame()));
        Assert.Equal(0, first.Written + second.Written);

        call.Open();
        var third = new FakeClearableSink();
        call.AttachTarget(third, open: false);
        Assert.True(call.Audio.Outbound.TryWrite(Frame()));
        Assert.Equal(0, first.Written + second.Written);
        Assert.Equal(1, third.Written);

        // Detaching sends nowhere; frames are dropped without error.
        call.AttachTarget(null, open: false);
        Assert.True(call.Audio.Outbound.TryWrite(Frame()));
        await call.Audio.Outbound.WriteAsync(Frame());
        Assert.Equal(1, third.Written);
    }

    [Theory]
    [InlineData(CallDirection.Inbound)]
    [InlineData(CallDirection.Outbound)]
    public async Task Direction_IsWhatTheCallKindSet(CallDirection direction)
    {
        await using var call = new DtmfCall(direction: direction);
        Assert.Equal(direction, call.Direction);
    }

    [Fact]
    public void Direction_Undefined_IsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new DtmfCall(direction: (CallDirection)7));

    [Fact]
    public async Task AudioEndpoints_CanBeCreatedAtConstruction_AndOnlyOnce()
    {
        await using var late = new DtmfCall(createEndpoints: false);
        Assert.Null(late.EndpointFormat);
        Assert.Throws<InvalidOperationException>(() => late.Audio.Inbound);
        Assert.Throws<InvalidOperationException>(() => late.Audio.Outbound);
        late.CreateEndpoints();
        Assert.Equal(Pcm, late.EndpointFormat);

        await using var call = new DtmfCall();
        IAudioSource inbound = call.Audio.Inbound;
        IAudioSink outbound = call.Audio.Outbound;
        Assert.Equal(Pcm, call.EndpointFormat);
        Assert.Throws<InvalidOperationException>(call.CreateEndpoints);
        Assert.Same(inbound, call.Audio.Inbound);
        Assert.Same(outbound, call.Audio.Outbound);
    }

    [Fact]
    public async Task Outbound_ForwardsWriteAsync_WithTheTargetsBackpressure()
    {
        await using var call = new DtmfCall();
        var target = new FakeClearableSink();
        call.AttachTarget(target);
        call.Connect();
        var release = new TaskCompletionSource();
        target.WriteGate = release.Task;

        ValueTask write = call.Audio.Outbound!.WriteAsync(Frame());

        Assert.False(write.IsCompleted);
        Assert.Equal(1, target.Written);
        release.SetResult();
        await write.AsTask().WaitAsync(Timeout);

        Assert.True(call.Audio.Outbound.TryWrite(Frame()));
        Assert.Equal(2, target.Written);
    }

    [Fact]
    public async Task Outbound_ForwardsQueuedDurationAndClear_ToAClearableTarget()
    {
        await using var call = new DtmfCall();
        var target = new FakeClearableSink { QueuedDuration = TimeSpan.FromMilliseconds(740) };
        call.AttachTarget(target);
        var outbound = (IClearableAudioSink)call.Audio.Outbound!;

        Assert.Equal(TimeSpan.FromMilliseconds(740), outbound.QueuedDuration);
        await outbound.ClearAsync();
        await call.Audio.ClearAsync();

        Assert.Equal(2, target.Clears);
    }

    [Fact]
    public async Task Outbound_WithANonClearableTarget_ReportsNothingQueued_AndClearsAsANoOp()
    {
        await using var call = new DtmfCall();
        var target = new FakeSink();
        call.AttachTarget(target);
        var outbound = (IClearableAudioSink)call.Audio.Outbound!;

        Assert.Equal(TimeSpan.Zero, outbound.QueuedDuration);
        await outbound.ClearAsync();
        await call.Audio.ClearAsync();
        await outbound.WriteAsync(Frame());

        Assert.Equal(1, target.Written);
    }

    [Fact]
    public async Task Outbound_AfterHangUp_RefusesWrites()
    {
        var call = new DtmfCall();
        call.AttachTarget(new FakeClearableSink());
        await call.HangUpAsync();

        Assert.False(call.Audio.Outbound!.TryWrite(Frame()));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await call.Audio.Outbound.WriteAsync(Frame()));
    }

    [Fact]
    public async Task ClearOutboundAudio_WithoutOutbound_Completes()
    {
        await using var call = new DtmfCall(canSendAudio: false);

        Assert.False(call.Audio.State.CanSend);
        Assert.Equal(AudioSinkState.Open, call.Audio.Outbound.State);
        await call.Audio.ClearAsync();
    }

    [Fact]
    public async Task InboundCopy_KeepsFrameFlags()
    {
        await using var call = new DtmfCall();
        byte[] pcm = new byte[320];

        Assert.True(call.WriteInbound(new AudioFrameView(pcm, Pcm, 160, flags: AudioFrameFlags.Discontinuity | AudioFrameFlags.SegmentBoundary)));

        Assert.True(call.Audio.Inbound!.TryRead(out AudioFrame frame));
        Assert.Equal(AudioFrameFlags.Discontinuity | AudioFrameFlags.SegmentBoundary, frame.Flags);
    }

    private static AudioFrame Frame() => new() { Data = new byte[320], Format = Pcm, SamplesPerChannel = 160 };

    private static async Task<IAsyncEnumerator<DtmfEvent>> SubscribeAsync(Call call, CancellationToken cancellationToken = default)
    {
        // The iterator registers its reader on the first MoveNextAsync, before it first waits.
        IAsyncEnumerator<DtmfEvent> enumerator = call.Dtmf.ReadAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
        ValueTask<bool> first = enumerator.MoveNextAsync();
        var pending = new PendingEnumerator(enumerator, first);
        await Task.Yield();
        return pending;
    }

    private static async Task<List<DtmfEvent>> DrainAsync(IAsyncEnumerator<DtmfEvent> enumerator)
    {
        var events = new List<DtmfEvent>();
        await using (enumerator)
        {
            while (await enumerator.MoveNextAsync().AsTask().WaitAsync(Timeout))
            {
                events.Add(enumerator.Current);
            }
        }

        return events;
    }

    private static async Task<List<DtmfEvent>> ReadAllAsync(Call call)
    {
        var events = new List<DtmfEvent>();
        await foreach (DtmfEvent dtmf in call.Dtmf.ReadAsync())
        {
            events.Add(dtmf);
        }

        return events;
    }

    /// <summary>An enumerator whose first MoveNextAsync was already started, to register the reader early.</summary>
    private sealed class PendingEnumerator(IAsyncEnumerator<DtmfEvent> inner, ValueTask<bool> first) : IAsyncEnumerator<DtmfEvent>
    {
        private ValueTask<bool>? pending = first;

        public DtmfEvent Current => inner.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            if (pending is { } started)
            {
                pending = null;
                return started;
            }

            return inner.MoveNextAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (pending is { } started)
            {
                pending = null;
                try
                {
                    await started;
                }
                catch (OperationCanceledException)
                {
                }
            }

            await inner.DisposeAsync();
        }
    }

    private sealed class DtmfCall : Call
    {
        private readonly CallAudioRoute voice;
        private readonly bool canSend;
        private readonly bool overrideCore;

        public DtmfCall(bool canSend = false, bool overrideCore = true, bool canSendAudio = true, CallDirection direction = CallDirection.Inbound, bool createEndpoints = true)
            : base("dtmf", direction, new CallIdentity("test"), new DtmfCallOptions())
        {
            voice = SupportAudio(Audio);
            this.canSend = canSend;
            this.overrideCore = overrideCore;
            if (createEndpoints)
            {
                voice.CreateEndpoints(Pcm, canReceive: true, canSend: canSendAudio);
            }
        }

        public AudioFormat? EndpointFormat => voice.Format;

        public void CreateEndpoints() => voice.CreateEndpoints(Pcm, canReceive: true, canSend: true);

        public List<(DtmfDigit[] Digits, TimeSpan Tone)> Sent { get; } = [];

        protected override bool CanSendDtmfCore => canSend;

        public override CallStatistics Statistics => default;

        public void Connect() => SetConnected();

        public void AttachTarget(IAudioSink? sink, bool open = true)
        {
            voice.AttachOutbound(sink);
            if (open)
            {
                voice.OpenOutbound();
            }
        }

        public void Open() => voice.OpenOutbound();

        public bool WriteInbound(in AudioFrameView frame) => voice.InboundSink!.TryWrite(frame);

        public void Publish(DtmfDigit digit, int second) =>
            PublishDtmf(new DtmfEvent(digit, DtmfSource.Rfc4733, Epoch.AddSeconds(second), null));

        public void PublishEvent(DtmfEvent dtmf) => PublishDtmf(dtmf);

        protected override ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken)
        {
            if (!overrideCore)
            {
                return base.SendDtmfCoreAsync(digits, toneDuration, cancellationToken);
            }

            if (MediaDisposedDuringSend)
            {
                return ValueTask.FromException(new ObjectDisposedException("AudioPipeline"));
            }

            Sent.Add((digits.ToArray(), toneDuration));
            return ValueTask.CompletedTask;
        }

        public bool MediaDisposedDuringSend { get; set; }

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

        private sealed record DtmfCallOptions : CallOptions;
    }

    private class FakeSink : IAudioSink
    {
        public int Written { get; private set; }

        public Task WriteGate { get; set; } = Task.CompletedTask;

        public AudioFormat? PreferredFormat => Pcm;

        public AudioSinkState State => AudioSinkState.Open;

        public bool TryWrite(in AudioFrame frame)
        {
            Written++;
            return true;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            Written++;
            return new ValueTask(WriteGate);
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeClearableSink : FakeSink, IClearableAudioSink
    {
        public int Clears { get; private set; }

        public TimeSpan QueuedDuration { get; set; }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            Clears++;
            return ValueTask.CompletedTask;
        }
    }
}
