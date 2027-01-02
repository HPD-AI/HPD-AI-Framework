#nullable enable

using System.Runtime.InteropServices;
using HPD.Calls;
using HPD.Audio.Primitives;

namespace HPD.Calls.Bridging.Tests;

internal static class Formats
{
    public static AudioFormat Pcm(int rate, int channels) =>
        new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = rate, ChannelCount = channels };
}

/// <summary>A call driven by the test: it connects, fails, hangs up, receives audio and DTMF, and records what it sends.</summary>
internal sealed class FakeCall : Call
{
    private readonly CallAudioRoute voice;
    private readonly bool canSendDtmf;

    public FakeCall(string id, AudioFormat pcm, bool canSendDtmf = false, bool canReceive = true, bool canSend = true, IAudioFrameViewSink? inboundSink = null)
        : base(id, CallDirection.Inbound, new CallIdentity("test"), new FakeCallOptions { Audio = new CallAudioOptions { InboundFrameCapacity = 1000, InboundAudioSink = inboundSink } })
    {
        voice = SupportAudio(Audio);
        this.canSendDtmf = canSendDtmf;
        Pcm = pcm;
        Sent = new RecordingSink(pcm);
        voice.CreateEndpoints(pcm, canReceive, canSend);
    }

    public AudioFormat Pcm { get; }

    /// <summary>Gets or sets the next sample index of the test tone fed into this call.</summary>
    public long TonePosition { get; set; }

    /// <summary>Gets the sink behind <see cref="CallAudio.Outbound"/> once connected.</summary>
    public RecordingSink Sent { get; }

    public List<(string Digits, TimeSpan? Tone)> SentDtmf { get; } = [];

    protected override bool CanSendDtmfCore => canSendDtmf;

    public override CallStatistics Statistics => default;

    public void Connect()
    {
        voice.AttachOutbound(Sent);
        voice.OpenOutbound();
        SetConnected();
    }

    /// <summary>The call's audio changes direction, as after a renegotiation.</summary>
    public void SetDirections(bool canReceive, bool canSend) => voice.SetDirections(canReceive, canSend);

    public void FailToConnect() => Fail(CallFailure.IceFailed, "No candidate pair worked.");

    public void Receive(short[] interleaved, int samplesPerChannel) =>
        voice.InboundSink!.TryWrite(new AudioFrameView(MemoryMarshal.AsBytes(interleaved.AsSpan()), Pcm, samplesPerChannel));

    public void ReceiveDtmf(DtmfDigit digit, TimeSpan? duration = null) =>
        PublishDtmf(new DtmfEvent(digit, DtmfSource.Rfc4733, DateTimeOffset.UtcNow, duration));

    protected override ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken)
    {
        lock (SentDtmf)
        {
            SentDtmf.Add((string.Concat(digits.ToArray().Select(DtmfDigits.ToChar)), toneDuration));
        }

        return ValueTask.CompletedTask;
    }

    protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

    private sealed record FakeCallOptions : CallOptions;
}

/// <summary>A clearable sink that copies every frame, so it is safe with reused output buffers, and reports a settable queue.</summary>
internal sealed class RecordingSink(AudioFormat format) : IClearableAudioSink
{
    private readonly List<short> samples = [];
    private int frames;
    private int clears;

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => AudioSinkState.Open;

    public TimeSpan QueuedDuration { get; set; }

    public int Frames => Volatile.Read(ref frames);

    public int Clears => Volatile.Read(ref clears);

    public List<AudioFormat> FrameFormats { get; } = [];

    public short[] Samples()
    {
        lock (samples)
        {
            return [.. samples];
        }
    }

    public bool TryWrite(in AudioFrame frame)
    {
        Record(frame);
        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        Record(frame);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref clears);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void Record(in AudioFrame frame)
    {
        lock (samples)
        {
            samples.AddRange(MemoryMarshal.Cast<byte, short>(frame.Data.Span).ToArray());
            FrameFormats.Add(frame.Format);
        }

        Interlocked.Increment(ref frames);
    }
}

/// <summary>A view sink that discards frames, for a call that delivers inbound audio to a sink instead of InboundAudio.</summary>
internal sealed class NullViewSink : IAudioFrameViewSink
{
    public bool TryWrite(in AudioFrameView frame) => true;
}
