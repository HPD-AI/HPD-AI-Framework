#nullable enable

using System.Runtime.CompilerServices;

namespace HPD.Video.Codecs;

/// <summary>
/// The rate targets of a video encoder, one for each layer of its stream. It holds no reference, so making one allocates nothing.
/// </summary>
public readonly struct VideoEncoderRates : IEquatable<VideoEncoderRates>
{
    /// <summary>The most spatial layers of a stream: no W3C scalability mode has more.</summary>
    public const int MaxSpatialLayers = 3;

    /// <summary>The most temporal layers of a stream: no W3C scalability mode has more.</summary>
    public const int MaxTemporalLayers = 3;

    private readonly Table bitrates;

    /// <summary>Initializes the rates of a stream with one layer.</summary>
    /// <param name="bitrate">The target in bit/s.</param>
    /// <param name="frameRate">The frame rate to plan for, in frames per second.</param>
    public VideoEncoderRates(long bitrate, double frameRate)
        : this([bitrate], 1, frameRate)
    {
    }

    /// <summary>Initializes the rates of a stream with several layers.</summary>
    /// <param name="bitrates">
    /// The target of each layer in bit/s, without the layers below it: the temporal layers of the lowest spatial layer, lowest
    /// first, then those of the next one.
    /// </param>
    /// <param name="temporalLayers">The temporal layers of each spatial layer.</param>
    /// <param name="frameRate">The frame rate to plan for, with every temporal layer, in frames per second.</param>
    /// <exception cref="ArgumentException">The targets are not of 1 to 3 spatial layers with as many temporal layers each.</exception>
    public VideoEncoderRates(ReadOnlySpan<long> bitrates, int temporalLayers, double frameRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(temporalLayers, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(temporalLayers, MaxTemporalLayers);
        if (bitrates.IsEmpty || bitrates.Length % temporalLayers != 0 || bitrates.Length / temporalLayers > MaxSpatialLayers)
        {
            throw new ArgumentException($"{bitrates.Length} targets are not 1 to {MaxSpatialLayers} spatial layers of {temporalLayers} temporal layers.", nameof(bitrates));
        }

        SpatialLayers = bitrates.Length / temporalLayers;
        TemporalLayers = temporalLayers;
        FrameRate = frameRate;
        for (int i = 0; i < bitrates.Length; i++)
        {
            this.bitrates[(i / temporalLayers * MaxTemporalLayers) + (i % temporalLayers)] = bitrates[i];
            TotalBitrate += bitrates[i];
        }
    }

    private VideoEncoderRates(in VideoEncoderRates other, double frameRate)
    {
        this = other;
        FrameRate = frameRate;
    }

    /// <summary>Gets the number of spatial layers; zero for the default value, which has no target.</summary>
    public int SpatialLayers { get; }

    /// <summary>Gets the number of temporal layers of each spatial layer.</summary>
    public int TemporalLayers { get; }

    /// <summary>Gets the frame rate to plan for, with every temporal layer, in frames per second.</summary>
    public double FrameRate { get; }

    /// <summary>Gets the sum of the layers' targets in bit/s.</summary>
    public long TotalBitrate { get; }

    /// <summary>Gets the target of one layer in bit/s, without the layers below it; zero for a layer the stream does not have.</summary>
    /// <param name="spatialLayer">The spatial layer, below <see cref="MaxSpatialLayers"/>.</param>
    /// <param name="temporalLayer">The temporal layer, below <see cref="MaxTemporalLayers"/>.</param>
    public long this[int spatialLayer, int temporalLayer]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)spatialLayer, (uint)MaxSpatialLayers, nameof(spatialLayer));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)temporalLayer, (uint)MaxTemporalLayers, nameof(temporalLayer));
            return bitrates[(spatialLayer * MaxTemporalLayers) + temporalLayer];
        }
    }

    /// <summary>
    /// Divides a target among the temporal layers of a mode with one spatial layer: 60 and 40 % for two, and 40, 20 and 40 %
    /// for three. The base layer has the most for each frame, since every other frame is made from it.
    /// </summary>
    /// <param name="mode">The mode.</param>
    /// <param name="bitrate">The target of the whole stream in bit/s.</param>
    /// <param name="frameRate">The frame rate to plan for, with every temporal layer, in frames per second.</param>
    public static VideoEncoderRates Divide(VideoScalabilityMode mode, long bitrate, double frameRate)
    {
        switch (mode)
        {
            case VideoScalabilityMode.L1T1:
                return new VideoEncoderRates(bitrate, frameRate);

            case VideoScalabilityMode.L1T2:
                long enhancement = bitrate / 5 * 2;
                return new VideoEncoderRates([bitrate - enhancement, enhancement], 2, frameRate);

            case VideoScalabilityMode.L1T3:
                long middle = bitrate / 5;
                long upper = middle * 2;
                return new VideoEncoderRates([bitrate - middle - upper, middle, upper], 3, frameRate);

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "The scalability mode is not defined.");
        }
    }

    /// <summary>Makes the same targets for another frame rate.</summary>
    /// <param name="frameRate">The frame rate to plan for, with every temporal layer, in frames per second.</param>
    public VideoEncoderRates WithFrameRate(double frameRate) => new(this, frameRate);

    /// <inheritdoc />
    public bool Equals(VideoEncoderRates other) =>
        SpatialLayers == other.SpatialLayers && TemporalLayers == other.TemporalLayers && FrameRate.Equals(other.FrameRate) &&
        ((ReadOnlySpan<long>)bitrates).SequenceEqual(other.bitrates);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is VideoEncoderRates other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(SpatialLayers, TemporalLayers, FrameRate, TotalBitrate);

    /// <summary>Compares two sets of rates.</summary>
    public static bool operator ==(VideoEncoderRates left, VideoEncoderRates right) => left.Equals(right);

    /// <summary>Compares two sets of rates.</summary>
    public static bool operator !=(VideoEncoderRates left, VideoEncoderRates right) => !left.Equals(right);

    [InlineArray(MaxSpatialLayers * MaxTemporalLayers)]
    private struct Table
    {
        private long element0;
    }
}

/// <summary>
/// What an encoded frame refers to, as distances in frames of its stream, and how many temporal layers the stream has. A payload
/// format says it to the receiver in its own way. It holds no reference.
/// </summary>
/// <remarks>
/// A frame whose references decode, decodes. So an encoder may leave out a reference that another one already needs: a stream without
/// layers refers to the frame before, whichever older frames its pictures use.
/// </remarks>
public readonly record struct VideoFrameDependencies
{
    /// <summary>The most references of a frame.</summary>
    public const int MaxReferences = 4;

    private readonly ulong distances;

    /// <summary>Initializes a new instance of the <see cref="VideoFrameDependencies"/> struct.</summary>
    /// <param name="temporalLayers">The temporal layers of the stream, 1 to 3.</param>
    /// <param name="references">How many frames back each reference is, at least 1; none for a keyframe.</param>
    public VideoFrameDependencies(int temporalLayers, params ReadOnlySpan<int> references)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(temporalLayers, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(temporalLayers, VideoEncoderRates.MaxTemporalLayers);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(references.Length, MaxReferences, nameof(references));
        TemporalLayers = temporalLayers;
        ReferenceCount = references.Length;
        for (int i = 0; i < references.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(references[i], 1, nameof(references));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(references[i], ushort.MaxValue, nameof(references));
            distances |= (ulong)references[i] << (16 * i);
        }
    }

    /// <summary>Gets the temporal layers of the stream.</summary>
    public int TemporalLayers { get; }

    /// <summary>Gets the number of references.</summary>
    public int ReferenceCount { get; }

    /// <summary>Gets how many frames back a reference is.</summary>
    /// <param name="index">The reference, below <see cref="ReferenceCount"/>.</param>
    public int GetReference(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)ReferenceCount, nameof(index));
        return (int)((distances >> (16 * index)) & 0xFFFF);
    }
}

/// <summary>
/// What the next frame of a stream with temporal layers is to refer to and to be kept for. An encoder keeps two pictures: the
/// newest of the base layer, and with three layers the newest of the middle one.
/// </summary>
public readonly record struct VideoTemporalStep
{
    /// <summary>Gets the frame's layers.</summary>
    public VideoLayerIds Layers { get; init; }

    /// <summary>Gets a value indicating whether the frame may refer to the middle layer's picture too; the base layer's it always may.</summary>
    public bool RefersToMiddle { get; init; }

    /// <summary>Gets a value indicating whether the frame becomes the base layer's picture.</summary>
    public bool ReplacesBase { get; init; }

    /// <summary>Gets a value indicating whether the frame becomes the middle layer's picture.</summary>
    public bool ReplacesMiddle { get; init; }

    /// <summary>Gets what the frame refers to.</summary>
    public VideoFrameDependencies Dependencies { get; init; }

    /// <summary>Gets a value indicating whether no other frame will refer to this one.</summary>
    public bool IsDroppable => !ReplacesBase && !ReplacesMiddle;
}

/// <summary>
/// The order of temporal layers that HPD's encoders follow: 0 1 with two layers, and 0 2 1 2 with three. A receiver, or a server
/// on the way, may leave out every frame above a layer, and may go up again at once: only the last frame of the order of three
/// refers to another layer than the base.
/// </summary>
/// <remarks>
/// The order goes on with each frame that came out, not with each that went in: after a frame the encoder dropped, the next one
/// takes its place. It is not safe for concurrent use.
/// </remarks>
public sealed class VideoTemporalPattern
{
    private readonly int length;
    private int position;
    private int sinceBase;
    private int sinceMiddle;
    private bool started;

    /// <summary>Initializes the pattern of a scalability mode, at its start.</summary>
    /// <param name="mode">The mode.</param>
    public VideoTemporalPattern(VideoScalabilityMode mode)
    {
        Layers = mode switch
        {
            VideoScalabilityMode.L1T1 => 1,
            VideoScalabilityMode.L1T2 => 2,
            VideoScalabilityMode.L1T3 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "The scalability mode is not defined."),
        };
        length = 1 << (Layers - 1);
    }

    /// <summary>Gets the number of temporal layers.</summary>
    public int Layers { get; }

    /// <summary>Says what the next frame is to be.</summary>
    /// <param name="keyFrame">Whether it is to be a keyframe, which is the base of every layer.</param>
    public VideoTemporalStep Next(bool keyFrame)
    {
        if (keyFrame || !started)
        {
            return new VideoTemporalStep
            {
                Layers = new VideoLayerIds(0, 0, LayerSync: false),
                ReplacesBase = true,
                ReplacesMiddle = true,
                Dependencies = new VideoFrameDependencies(Layers),
            };
        }

        if (position == 0)
        {
            return new VideoTemporalStep
            {
                Layers = new VideoLayerIds(0, 0, LayerSync: false),
                ReplacesBase = true,
                Dependencies = new VideoFrameDependencies(Layers, sinceBase),
            };
        }

        bool middle = Layers == 3 && position == 2;
        bool last = position == 3;
        return new VideoTemporalStep
        {
            Layers = new VideoLayerIds(0, (byte)(middle ? 1 : Layers - 1), LayerSync: !last),
            RefersToMiddle = last,
            ReplacesMiddle = middle,
            Dependencies = new VideoFrameDependencies(Layers, last ? sinceMiddle : sinceBase),
        };
    }

    /// <summary>Records that the frame of <see cref="Next"/> came out of the encoder.</summary>
    /// <param name="isKeyFrame">Whether it came out as a keyframe, asked for or not.</param>
    public void Encoded(bool isKeyFrame)
    {
        VideoTemporalStep step = Next(isKeyFrame);
        position = isKeyFrame || !started ? 1 % length : (position + 1) % length;
        started = true;
        sinceBase = step.ReplacesBase ? 1 : sinceBase + 1;
        sinceMiddle = step.ReplacesMiddle ? 1 : sinceMiddle + 1;
    }
}
