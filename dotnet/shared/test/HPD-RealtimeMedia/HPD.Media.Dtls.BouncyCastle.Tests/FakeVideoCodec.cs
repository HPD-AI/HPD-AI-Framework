#nullable enable

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using HPD.Buffers;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// A VP8-shaped codec for call tests, which counts what it makes and what is disposed. A picture's first luma byte, its mark,
/// travels in the payload, so a test can tell which video a decoded frame came from.
/// </summary>
internal sealed class FakeVideoCodecs : IVideoCodecFactory
{
    private int encodersMade;
    private int encodersDisposed;
    private int decodersMade;
    private int decodersDisposed;
    private int framesRented;
    private int framesReturned;

    public bool FailDecoding { get; set; }

    public bool RefuseEncoder { get; set; }

    /// <summary>
    /// The width and height written into the payload in place of the encoded size: the decoder then makes pictures of this
    /// size, as of a sender whose pictures are smaller than HPD's own pipeline sends.
    /// </summary>
    public int? ShownSide { get; set; }

    public int EncodersMade => Volatile.Read(ref encodersMade);

    public int EncodersDisposed => Volatile.Read(ref encodersDisposed);

    public int DecodersMade => Volatile.Read(ref decodersMade);

    public int DecodersDisposed => Volatile.Read(ref decodersDisposed);

    public int FramesRented => Volatile.Read(ref framesRented);

    public int FramesReturned => Volatile.Read(ref framesReturned);

    public IReadOnlyList<VideoCodecCapability> Capabilities { get; init; } =
        [new VideoCodecCapability { Encoding = VideoEncoding.Vp8, CanEncode = true, CanDecode = true }];

    public bool TryCreateEncoder(
        in EncodedVideoFormat format,
        in VideoEncoderConfiguration configuration,
        [NotNullWhen(true)] out IVideoEncoder? encoder,
        [NotNullWhen(false)] out string? reason)
    {
        if (RefuseEncoder)
        {
            (encoder, reason) = (null, "refused by the test");
            return false;
        }

        Interlocked.Increment(ref encodersMade);
        var made = new Encoder(this);
        made.Configure(configuration);
        (encoder, reason) = (made, null);
        return true;
    }

    public bool TryCreateDecoder(in EncodedVideoFormat format, [NotNullWhen(true)] out IVideoDecoder? decoder, [NotNullWhen(false)] out string? reason)
    {
        if (FailDecoding)
        {
            (decoder, reason) = (null, "refused by the test");
            return false;
        }

        Interlocked.Increment(ref decodersMade);
        (decoder, reason) = (new Decoder(this), null);
        return true;
    }

    private sealed class Encoder(FakeVideoCodecs owner) : IVideoEncoder
    {
        private readonly byte[] data = new byte[200];
        private VideoEncoderConfiguration configuration;
        private bool keyFrameNext = true;
        private int disposed;

        public VideoEncoderInfo Info { get; } = new()
        {
            Encoding = VideoEncoding.Vp8,
            Implementation = "fake",
            ScalabilityModes = [VideoScalabilityMode.L1T1],
            MinWidth = 2,
            MinHeight = 2,
            MaxWidth = 4096,
            MaxHeight = 4096,
            MinBitrate = 10_000,
            MaxBitrate = 20_000_000
        };

        public VideoCodecStatus Configure(in VideoEncoderConfiguration next)
        {
            configuration = next;
            keyFrameNext = true;
            return VideoCodecStatus.Success;
        }

        public void SetRates(in VideoEncoderRates rates)
        {
        }

        public void RequestKeyFrame() => keyFrameNext = true;

        public VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink)
        {
            bool key = keyFrameNext;
            keyFrameNext = false;
            data.AsSpan().Fill(1);
            if (key)
            {
                ReadOnlySpan<byte> start = [0x10, 0, 0, 0x9D, 0x01, 0x2A];
                start.CopyTo(data);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), (ushort)configuration.Width);
                BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), (ushort)configuration.Height);
            }
            else
            {
                data[0] = 0x11;
                data[1] = 0;
                data[2] = 0;
            }

            data[10] = frame.Y.Data.Span[0];
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(11), (ushort)(owner.ShownSide ?? configuration.Width));
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(13), (ushort)(owner.ShownSide ?? configuration.Height));
            bool taken = sink.TryWrite(new EncodedVideoFrame
            {
                Format = configuration.Format,
                Data = data,
                IsKeyFrame = key,
                Width = configuration.Width,
                Height = configuration.Height,
                RtpTimestamp = frame.RtpTimestamp,
                CaptureTime = frame.CaptureTime
            });
            return taken ? VideoCodecStatus.Success : VideoCodecStatus.SinkBackpressure;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Increment(ref owner.encodersDisposed);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class Decoder(FakeVideoCodecs owner) : IVideoDecoder
    {
        private int disposed;

        public VideoDecoderInfo Info { get; } = new() { Encoding = VideoEncoding.Vp8, Implementation = "fake" };

        public VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink)
        {
            ReadOnlySpan<byte> data = frame.Data.Span;
            var format = new VideoFrameFormat
            {
                PixelFormat = VideoPixelFormat.I420,
                Width = BinaryPrimitives.ReadUInt16LittleEndian(data[11..]),
                Height = BinaryPrimitives.ReadUInt16LittleEndian(data[13..])
            };
            var lease = new Lease(owner, format.ByteLength);
            lease.Memory.Span.Fill(data[10]);
            var decoded = new OwnedVideoFrame
            {
                Frame = VideoFrame.CreateContiguous(format, lease.Memory) with { RtpTimestamp = frame.RtpTimestamp, CaptureTime = frame.CaptureTime },
                Lease = lease
            };
            if (!sink.TryWrite(decoded))
            {
                decoded.Dispose();
                return VideoCodecStatus.SinkBackpressure;
            }

            return VideoCodecStatus.Success;
        }

        public VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink) => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.Increment(ref owner.decodersDisposed);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class Lease : IByteBufferLease
    {
        private readonly FakeVideoCodecs owner;
        private int returned;

        public Lease(FakeVideoCodecs owner, int length)
        {
            this.owner = owner;
            Memory = new byte[length];
            Interlocked.Increment(ref owner.framesRented);
        }

        public Memory<byte> Memory { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref returned, 1) == 0)
            {
                Interlocked.Increment(ref owner.framesReturned);
            }
        }
    }
}
