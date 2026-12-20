#nullable enable

using System.Buffers.Binary;
using HPD.Media.RtpTransport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>The RFC 6464 audio level the pipeline measures from the PCM before encoding (<see cref="RtpAudioLevelMeter"/>).</summary>
public sealed class RtpAudioLevelMeterTests
{
    [Theory]
    [InlineData(0, 127, false)]
    [InlineData(-1, 0, true)]
    [InlineData(32767, 3, true)]
    [InlineData(16384, 9, true)]
    [InlineData(1036, 33, true)]
    [InlineData(33, 63, false)]
    public void Meter_GivesTheRfc6465LevelOfASineOrSquare(int amplitude, byte expected, bool voice)
    {
        // amplitude -1 is a full-scale square wave (the RFC 6464 0 dBov reference); otherwise a 400 Hz sine at 8 kHz.
        byte[] pcm = new byte[160 * 2];
        for (int i = 0; i < 160; i++)
        {
            short sample = amplitude < 0
                ? (short)(i % 20 < 10 ? 32767 : -32768)
                : (short)Math.Round(amplitude * Math.Sin(2 * Math.PI * 400 * i / 8000.0));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), sample);
        }

        RtpAudioLevel level = RtpAudioLevelMeter.Measure(pcm, channelCount: 1);
        Assert.Equal(expected, level.Level);
        Assert.Equal(voice, level.Voice);
    }

    [Fact]
    public void Meter_FlagsBroadbandNoiseAsNotVoice_AndCountsEveryChannel()
    {
        var random = new Random(7);
        byte[] noise = new byte[960 * 2];
        for (int i = 0; i < 960; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(noise.AsSpan(i * 2), (short)random.Next(-12000, 12000));
        }

        RtpAudioLevel hiss = RtpAudioLevelMeter.Measure(noise, channelCount: 1);
        Assert.True(hiss.Level < RtpAudioLevelMeter.VoiceThreshold);
        Assert.False(hiss.Voice);

        // Stereo with one silent channel: half the energy of the mono tone, 3 dB quieter.
        byte[] mono = new byte[480 * 2];
        byte[] stereo = new byte[480 * 4];
        for (int i = 0; i < 480; i++)
        {
            short sample = (short)Math.Round(16384 * Math.Sin(2 * Math.PI * 300 * i / 48000.0));
            BinaryPrimitives.WriteInt16LittleEndian(mono.AsSpan(i * 2), sample);
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(i * 4), sample);
        }

        Assert.Equal(9, RtpAudioLevelMeter.Measure(mono, 1).Level);
        Assert.Equal(12, RtpAudioLevelMeter.Measure(stereo, 2).Level);
        Assert.Equal(0x80 | 9, RtpAudioLevelMeter.Measure(mono, 1).ToExtensionByte());
        Assert.Equal(RtpAudioLevel.FromExtensionByte(0x89), RtpAudioLevelMeter.Measure(mono, 1));
    }
}
