#nullable enable

using System.Buffers.Binary;
using HPD.Calls.Rtp;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>Real Opus audio on the scripted SFU's side of the peer connection.</summary>
internal static class Media
{
    public static readonly IAudioCodecFactory Codecs = RtpAudioCodec.Combine(RealtimeMediaDefaults.LiveKit.Codecs);

    /// <summary>Starts an audio pipeline on a negotiated SFU transceiver: sending on it, or receiving into <paramref name="sink"/>.</summary>
    public static AudioPipeline Start(WebRtcTransceiver transceiver, IAudioFrameViewSink? sink, AudioEncodingOptions? encoding = null)
    {
        WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation ?? throw new InvalidOperationException($"m-line {transceiver.Mid} is not negotiated.");
        Assert.Equal(RtpAudioMediaMapStatus.Success, RtpAudioMediaMap.TryCreate(
            RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
            RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
            negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
            negotiated.Direction,
            transceiver.Mid,
            negotiated.Generation,
            null,
            out RtpAudioMediaMap? map));
        return AudioPipeline.Start(new AudioPipelineOptions
        {
            Sender = transceiver.Sender,
            Receivers = [transceiver.Receiver],
            MediaMap = map!,
            Codecs = Codecs,
            Encoding = encoding ?? new(),
            InboundAudioSink = sink
        });
    }

    /// <summary>Writes a tone of <paramref name="frames"/> 20 ms frames in real time.</summary>
    public static async Task StreamToneAsync(IAudioSink sink, double frequency, int frames)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
        }
    }

    /// <summary>The RMS of a 16-bit frame.</summary>
    public static double Rms(AudioFrame frame)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        double sum = 0;
        int count = data.Length / 2;
        for (int i = 0; i < count; i++)
        {
            double sample = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]);
            sum += sample * sample;
        }

        return count == 0 ? 0 : Math.Sqrt(sum / count);
    }

    /// <summary>Keeps the peak of decoded frames.</summary>
    public sealed class Capture : IAudioFrameViewSink
    {
        private int peak;

        public int Peak => Volatile.Read(ref peak);

        public bool TryWrite(in AudioFrameView frame)
        {
            ReadOnlySpan<byte> data = frame.Data;
            int max = 0;
            for (int offset = 0; offset + 1 < data.Length; offset += 2)
            {
                max = Math.Max(max, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(data[offset..])));
            }

            if (max > Volatile.Read(ref peak))
            {
                Volatile.Write(ref peak, max);
            }

            return true;
        }
    }
}
