using HPD.Audio.Primitives;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// The call's inbound audio, read once and given to every consumer (tracker item 2). It is the call's only
/// <c>AudioCall.ReadAudioAsync</c> reader; each consumer (turn evidence, STT, realtime leg, recorder) subscribes before
/// <see cref="RunAsync"/> and reads its own bounded buffer, so a slow consumer never stalls the others or the call.
/// </summary>
/// <remarks>
/// Every consumer gets the same frames: the call's audio converted once to 16 kHz mono PCM16 (the rate VAD, end of turn
/// and STT read), in pooled buffers shared by the consumers. A frame's <see cref="InboundAudioFrame.Pcm"/> is valid until
/// the consumer reads its next frame from the same reader (as with <c>AudioCall.ReadAudioAsync</c>, until the next
/// <c>MoveNext</c> of <c>ReadAllAsync</c>); a consumer that keeps audio longer copies it. Each reader has one reading task.
/// </remarks>
internal interface IInboundAudioPump : IAsyncDisposable
{
    /// <summary>
    /// Adds a consumer with its own buffer of <paramref name="capacity"/> frames; when it is full the oldest frame is
    /// dropped. Subscribe before <see cref="RunAsync"/> starts.
    /// </summary>
    /// <param name="consumer">The consumer's name, for logs and drop counters.</param>
    /// <param name="capacity">Frames the consumer's buffer holds.</param>
    System.Threading.Channels.ChannelReader<InboundAudioFrame> Subscribe(string consumer, int capacity);

    /// <summary>
    /// Reads the call's audio until its inbound side ends or <paramref name="cancellationToken"/> fires, then completes
    /// every consumer's reader.
    /// </summary>
    Task RunAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stops reading the call's audio, without ending the consumers, and returns once nothing reads it: the call's audio
    /// is taken by someone else (a bridge, <c>ICallControl.BridgeAsync</c>), which needs to be its only reader. Frames
    /// arriving meanwhile are not read here. <see cref="Resume"/> reads again.
    /// </summary>
    ValueTask PauseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Reads the call's audio again after <see cref="PauseAsync"/>.</summary>
    void Resume()
    {
    }
}

/// <summary>One inbound frame as consumers get it: a copy the pump owns, valid until the consumer reads its next frame.</summary>
/// <param name="Pcm">The frame's samples.</param>
/// <param name="Format">The samples' format.</param>
/// <param name="SamplesPerChannel">Samples per channel in the frame.</param>
/// <param name="Position">Where the frame starts in the call's inbound audio.</param>
internal readonly record struct InboundAudioFrame(
    ReadOnlyMemory<byte> Pcm,
    AudioFormat Format,
    int SamplesPerChannel,
    TimeSpan Position)
{
    /// <summary>The frame's length.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds((double)SamplesPerChannel / Format.SampleRate);
}
