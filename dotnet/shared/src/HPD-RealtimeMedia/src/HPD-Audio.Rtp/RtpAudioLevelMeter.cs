#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Media.RtpTransport;

namespace HPD.Audio.Rtp;

/// <summary>
/// Measures the RFC 6464 audio level of PCM: the root mean square of every sample relative to full scale, in whole
/// -dBov from 0 (a full-scale square wave) to 127 (digital silence), and a voice flag from the frame's energy and
/// zero-crossing rate.
/// </summary>
/// <remarks>
/// <para>
/// The level follows the sample calculator of RFC 6465 appendix A: samples are normalized by the overload point (32768
/// for 16-bit PCM), the RMS is converted with 20·log10, clamped to -127..0 dB, and rounded to the nearest decibel. A
/// full-scale sine wave measures 3, half scale 9.
/// </para>
/// <para>
/// The voice flag (the V bit) is set when the frame is louder than <see cref="VoiceThreshold"/> and its zero-crossing
/// rate is below <see cref="MaxVoiceZeroCrossingRate"/>: speech carries its energy in the low formants, while hiss and
/// broadband noise cross zero on about every other sample. SFUs such as LiveKit rank active speakers by the level; the
/// flag is a hint.
/// </para>
/// </remarks>
public static class RtpAudioLevelMeter
{
    /// <summary>The level, in -dBov, a frame must be louder than (a smaller number) to count as voice: 50.</summary>
    public const byte VoiceThreshold = 50;

    /// <summary>The zero crossings per sample a frame must stay below to count as voice: 0.25.</summary>
    public const double MaxVoiceZeroCrossingRate = 0.25;

    private const double Overload = 32768.0;

    /// <summary>Measures the level of one frame of 16-bit PCM, every channel included.</summary>
    /// <returns>The level, or <see cref="RtpAudioLevel.Silence"/> for an empty frame or one of another sample format.</returns>
    public static RtpAudioLevel Measure(in AudioFrameView frame)
    {
        if (frame.Format.SampleFormat != AudioSampleFormat.Pcm16 || frame.Data.Length < 2)
        {
            return RtpAudioLevel.Silence;
        }

        int channels = Math.Max(1, frame.Format.ChannelCount);
        return Measure(frame.Data, channels);
    }

    /// <summary>Measures the level of interleaved 16-bit little-endian PCM.</summary>
    /// <param name="pcm">The samples, little-endian, channels interleaved.</param>
    /// <param name="channelCount">The number of interleaved channels; zero crossings are counted on the first.</param>
    public static RtpAudioLevel Measure(ReadOnlySpan<byte> pcm, int channelCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channelCount, 1);
        int samples = pcm.Length / 2;
        if (samples == 0)
        {
            return RtpAudioLevel.Silence;
        }

        double sum = 0;
        int crossings = 0;
        int frames = 0;
        bool hasPrevious = false;
        bool previousNegative = false;
        for (int i = 0; i < samples; i++)
        {
            short value = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * 2)..]);
            double normalized = value / Overload;
            sum += normalized * normalized;
            if (i % channelCount == 0)
            {
                frames++;
                if (value != 0)
                {
                    bool negative = value < 0;
                    if (hasPrevious && negative != previousNegative)
                    {
                        crossings++;
                    }

                    previousNegative = negative;
                    hasPrevious = true;
                }
            }
        }

        double rms = Math.Sqrt(sum / samples);
        double db = rms > 0 ? 20 * Math.Log10(rms) : -127;
        db = Math.Clamp(db, -127, 0);
        byte level = (byte)Math.Round(-db, MidpointRounding.AwayFromZero);
        double zeroCrossingRate = frames > 1 ? (double)crossings / (frames - 1) : 0;
        bool voice = level < VoiceThreshold && zeroCrossingRate < MaxVoiceZeroCrossingRate;
        return new RtpAudioLevel(level, voice);
    }
}
