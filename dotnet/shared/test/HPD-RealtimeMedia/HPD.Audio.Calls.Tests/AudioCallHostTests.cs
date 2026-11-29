#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Primitives;

namespace HPD.Audio.Calls.Tests;

public sealed class AudioCallHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StateChanges_ReachEveryReader_AndEachStartsAtTheCurrentState()
    {
        await using var call = new FakeCall("c1");
        call.Connect();

        Task<List<AudioCallState>> first = ReadAllAsync(call);
        Task<List<AudioCallState>> second = ReadAllAsync(call);
        await Task.Delay(50);
        call.Degrade();
        await call.HangUpAsync();

        List<AudioCallState> a = await first.WaitAsync(Timeout);
        List<AudioCallState> b = await second.WaitAsync(Timeout);
        AudioCallState[] expected = [AudioCallState.Connected, AudioCallState.Disconnected, AudioCallState.Closed];
        Assert.Equal(expected, a);
        Assert.Equal(expected, b);
    }

    [Fact]
    public async Task StateChanges_AfterClose_YieldClosedAndEnd()
    {
        var call = new FakeCall("c1");
        await call.HangUpAsync();

        List<AudioCallState> states = await ReadAllAsync(call).WaitAsync(Timeout);

        Assert.Equal([AudioCallState.Closed], states);
        Assert.Equal(AudioCallEnd.HungUp, call.End);
    }

    [Fact]
    public async Task HandlerReturning_EndsTheCallAsHungUp_AndRemovesIt()
    {
        var returned = new TaskCompletionSource();
        await using var host = new AudioCallHost(async (call, ct) =>
        {
            await returned.Task;
        });

        FakeCall call = await host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1")));
        Assert.Equal(1, host.ActiveCalls);
        Assert.True(host.TryGetCall("c1", out AudioCall? found));
        Assert.Same(call, found);

        returned.SetResult();
        await call.WaitForEndAsync().WaitAsync(Timeout);
        await WaitUntilAsync(() => host.ActiveCalls == 0);

        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Equal(AudioCallEnd.HungUp, call.End);
        Assert.True(call.ClosedMedia);
    }

    [Fact]
    public async Task HandlerThrowing_IsReported_AndEndsTheCallAsHandlerFaulted()
    {
        var reported = new TaskCompletionSource<(AudioCall, Exception)>();
        await using var host = new AudioCallHost(
            (call, ct) => throw new InvalidOperationException("boom"),
            new AudioCallHostOptions { HandlerFailed = (call, exception) => reported.TrySetResult((call, exception)) });

        FakeCall call = await host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1")));

        (AudioCall faulted, Exception exception) = await reported.Task.WaitAsync(Timeout);
        Assert.Same(call, faulted);
        Assert.Equal("boom", exception.Message);
        await call.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.HandlerFaulted, call.End);
    }

    [Fact]
    public async Task CallFailing_CancelsTheHandlerToken_AndEndsAsFailed()
    {
        var cancelled = new TaskCompletionSource();
        await using var host = new AudioCallHost(async (call, ct) =>
        {
            ct.Register(() => cancelled.TrySetResult());
            await Task.Delay(System.Threading.Timeout.Infinite, CancellationToken.None);
        });

        FakeCall call = await host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1")));
        call.FailWith(AudioCallFailure.IceFailed);

        await cancelled.Task.WaitAsync(Timeout);
        await WaitUntilAsync(() => call.State == AudioCallState.Closed);
        Assert.Equal(AudioCallEnd.Failed, call.End);
        Assert.Equal(AudioCallFailure.IceFailed, call.Failure);
        await WaitUntilAsync(() => host.ActiveCalls == 0);
    }

    [Fact]
    public async Task MaxCalls_RefusesTheNextCallAsBusy_BeforeCreatingIt()
    {
        await using var host = new AudioCallHost(
            (call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct),
            new AudioCallHostOptions { MaxCalls = 1 });
        await host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1")));

        bool created = false;
        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(() =>
            host.AdmitAsync("c2", _ =>
            {
                created = true;
                return Task.FromResult(new FakeCall("c2"));
            }));

        Assert.Equal(AudioCallFailure.Busy, refused.Reason);
        Assert.False(created);
    }

    [Fact]
    public async Task MaxCalls_IsExposed_SoFrontEndsCanRefuseBeforeSetup()
    {
        await using var limited = new AudioCallHost((call, ct) => Task.CompletedTask, new AudioCallHostOptions { MaxCalls = 3 });
        await using var unlimited = new AudioCallHost((call, ct) => Task.CompletedTask);

        Assert.Equal(3, limited.MaxCalls);
        Assert.Null(unlimited.MaxCalls);
    }

    [Fact]
    public async Task EndAsync_UsesTheGivenReason_AndDisposingTheHostStopsTheRest()
    {
        var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        FakeCall first = await host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1")));
        FakeCall second = await host.AdmitAsync("c2", _ => Task.FromResult(new FakeCall("c2")));

        await host.EndAsync("c1", AudioCallEnd.RemoteHungUp).AsTask().WaitAsync(Timeout);
        await host.DisposeAsync().AsTask().WaitAsync(Timeout);

        Assert.Equal(AudioCallEnd.RemoteHungUp, first.End);
        Assert.Equal(AudioCallEnd.HostStopped, second.End);
        Assert.Equal(0, host.ActiveCalls);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.AdmitAsync("c3", _ => Task.FromResult(new FakeCall("c3"))));
    }

    [Fact]
    public async Task AdmittingARunningId_IsRefusedAsInvalidState()
    {
        await using var host = new AudioCallHost((call, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct));
        await host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1")));

        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(() =>
            host.AdmitAsync("c1", _ => Task.FromResult(new FakeCall("c1"))));

        Assert.Equal(AudioCallFailure.InvalidState, refused.Reason);
    }

    [Fact]
    public async Task OutboundAudio_DropsBeforeConnected_AndRefusesAfterClose()
    {
        var call = new FakeCall("c1");
        var frame = new AudioFrame { Data = new byte[320], Format = FakeCall.Pcm, SamplesPerChannel = 160 };

        Assert.True(call.OutboundAudio!.TryWrite(frame));
        await call.HangUpAsync();

        Assert.False(call.OutboundAudio.TryWrite(frame));
    }

    private static async Task<List<AudioCallState>> ReadAllAsync(AudioCall call)
    {
        var states = new List<AudioCallState>();
        await foreach (AudioCallState state in call.ReadStateChangesAsync())
        {
            states.Add(state);
        }

        return states;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class FakeCall : AudioCall
    {
        public static readonly AudioFormat Pcm = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

        public FakeCall(string id)
            : base(id, AudioCallDirection.Inbound, new FakeOptions())
        {
            CreateAudioEndpoints(Pcm, canReceive: true, canSend: true);
        }

        public bool ClosedMedia { get; private set; }

        public override AudioCallStatistics Statistics => default;

        public void Connect() => SetConnected();

        public void Degrade() => Transition(AudioCallState.Disconnected);

        public void FailWith(AudioCallFailure reason) => Fail(reason, "failed by test");

        protected override ValueTask OnClosingAsync()
        {
            ClosedMedia = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed record FakeOptions : AudioCallOptions;
}
