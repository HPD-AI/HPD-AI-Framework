#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;

namespace HPD.Video.Codecs.Vpx;

/// <summary>
/// What a VP8 encoder provider is created with: a configuration that <see cref="Vp8Encoder"/> has checked, with the thread
/// count chosen and the rates resolved.
/// </summary>
public readonly record struct Vp8EncoderSettings
{
    /// <summary>Gets the width of the frames in pixels.</summary>
    public required int Width { get; init; }

    /// <summary>Gets the height of the frames in pixels.</summary>
    public required int Height { get; init; }

    /// <summary>Gets the threads the encoder is to use, at least one.</summary>
    public required int Threads { get; init; }

    /// <summary>Gets the rates to start with, for the layers of <see cref="ScalabilityMode"/>.</summary>
    public required VideoEncoderRates Rates { get; init; }

    /// <summary>Gets the scalability mode.</summary>
    public VideoScalabilityMode ScalabilityMode { get; init; }

    /// <summary>Gets what the video shows.</summary>
    public VideoContentHint ContentHint { get; init; }

    /// <summary>Gets the frames from one periodic keyframe to the next, or null to make keyframes on demand only.</summary>
    public int? KeyFrameInterval { get; init; }
}

/// <summary>
/// The output of one <see cref="IVp8EncoderProvider.Encode"/> call. Its bytes are borrowed from the provider and are valid
/// until the provider is called again.
/// </summary>
public readonly ref struct Vp8EncodedPacket
{
    /// <summary>Initializes a new instance of the <see cref="Vp8EncodedPacket"/> struct.</summary>
    /// <param name="data">The compressed frame; empty when the encoder dropped the frame.</param>
    /// <param name="isKeyFrame">Whether the frame is a keyframe.</param>
    /// <param name="isDroppable">Whether no other frame depends on this one.</param>
    public Vp8EncodedPacket(ReadOnlySpan<byte> data, bool isKeyFrame, bool isDroppable)
    {
        Data = data;
        IsKeyFrame = isKeyFrame;
        IsDroppable = isDroppable;
    }

    /// <summary>Gets the compressed frame; empty when the encoder dropped the frame.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Gets a value indicating whether the frame is a keyframe.</summary>
    public bool IsKeyFrame { get; }

    /// <summary>Gets a value indicating whether no other frame depends on this one.</summary>
    public bool IsDroppable { get; }
}

/// <summary>
/// One VP8 encoder instance, behind <see cref="Vp8Encoder"/>. It is used from one thread at a time.
/// </summary>
public interface IVp8EncoderProvider : IDisposable
{
    /// <summary>Changes the rate targets, from the next frame on.</summary>
    /// <param name="rates">The rates, for as many layers as the encoder was created with.</param>
    VideoCodecStatus SetRates(in VideoEncoderRates rates);

    /// <summary>Encodes one frame of the configured size.</summary>
    /// <param name="frame">A valid I420 or NV12 frame.</param>
    /// <param name="presentationTime">The frame's time in 90 kHz ticks, increasing from call to call.</param>
    /// <param name="duration">The frame's duration in 90 kHz ticks.</param>
    /// <param name="forceKeyFrame">Whether the frame is to be a keyframe.</param>
    /// <param name="step">What the frame is to refer to and to be kept for. An encoder without temporal layers does not use it.</param>
    /// <param name="packet">The compressed frame, on success.</param>
    VideoCodecStatus Encode(
        in VideoFrameView frame,
        long presentationTime,
        uint duration,
        bool forceKeyFrame,
        in VideoTemporalStep step,
        out Vp8EncodedPacket packet);
}

/// <summary>
/// One VP8 decoder instance, behind <see cref="Vp8Decoder"/>. It is used from one thread at a time.
/// </summary>
public interface IVp8DecoderProvider : IDisposable
{
    /// <summary>Decodes one compressed frame.</summary>
    /// <param name="data">The compressed frame, not empty.</param>
    /// <param name="picture">
    /// The decoded I420 picture when <paramref name="hasPicture"/> is true, borrowed until the provider is called again.
    /// </param>
    /// <param name="hasPicture">False when the frame decoded but is not one that is shown.</param>
    /// <returns>
    /// <see cref="VideoCodecStatus.Success"/>, or <see cref="VideoCodecStatus.NeedsKeyFrame"/> when the frame failed to decode
    /// or the decoded picture is corrupted.
    /// </returns>
    VideoCodecStatus Decode(ReadOnlySpan<byte> data, out VideoFrameView picture, out bool hasPicture);
}

/// <summary>
/// Creates VP8 providers through explicit typed construction rather than reflection-based activation.
/// </summary>
public interface IVp8ProviderFactory
{
    /// <summary>Gets the name of the implementation, such as the library and its version.</summary>
    string Implementation { get; }

    /// <summary>Attempts to create an encoder.</summary>
    /// <param name="settings">The encoder's settings.</param>
    /// <param name="provider">The encoder, which the caller disposes.</param>
    /// <param name="reason">Why no encoder was created.</param>
    bool TryCreateEncoderProvider(
        in Vp8EncoderSettings settings,
        [NotNullWhen(true)] out IVp8EncoderProvider? provider,
        [NotNullWhen(false)] out string? reason);

    /// <summary>Attempts to create a decoder.</summary>
    /// <param name="provider">The decoder, which the caller disposes.</param>
    /// <param name="reason">Why no decoder was created.</param>
    bool TryCreateDecoderProvider(
        [NotNullWhen(true)] out IVp8DecoderProvider? provider,
        [NotNullWhen(false)] out string? reason);
}
