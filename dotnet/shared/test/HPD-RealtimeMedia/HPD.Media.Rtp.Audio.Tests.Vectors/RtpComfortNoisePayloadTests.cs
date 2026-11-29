#nullable enable

using HPD.Audio.Codecs;

namespace HPD.Media.Rtp.Audio.Tests.Vectors;

public sealed class RtpComfortNoisePayloadTests
{
    [Fact]
    public void LevelOnlyPayload_RoundTrips()
    {
        byte[] buffer = new byte[RtpComfortNoisePayload.GetLength(0)];

        Assert.True(RtpComfortNoisePayload.TryWrite(40, [], buffer, out int written));
        Assert.Equal(1, written);
        Assert.Equal(new byte[] { 40 }, buffer);
        Assert.True(RtpComfortNoisePayload.TryRead(buffer, out byte level, out ReadOnlySpan<byte> coefficients));
        Assert.Equal(40, level);
        Assert.True(coefficients.IsEmpty);
    }

    [Fact]
    public void PayloadWithReflectionCoefficients_RoundTripsByteForByte()
    {
        // RFC 3389 section 3: level byte, then one byte per reflection coefficient (order 10 here).
        byte[] coefficients = [0x2A, 0xC1, 0x7F, 0x80, 0x00, 0xFE, 0x55, 0x99, 0x10, 0xEE];
        byte[] buffer = new byte[RtpComfortNoisePayload.GetLength(coefficients.Length)];

        Assert.True(RtpComfortNoisePayload.TryWrite(63, coefficients, buffer, out int written));

        Assert.Equal(11, written);
        Assert.Equal([0x3F, 0x2A, 0xC1, 0x7F, 0x80, 0x00, 0xFE, 0x55, 0x99, 0x10, 0xEE], buffer);
        Assert.True(RtpComfortNoisePayload.TryRead(buffer, out byte level, out ReadOnlySpan<byte> read));
        Assert.Equal(63, level);
        Assert.Equal(coefficients, read.ToArray());
    }

    [Fact]
    public void Read_IgnoresTheUnusedTopBitAndRejectsEmptyPayloads()
    {
        Assert.True(RtpComfortNoisePayload.TryRead([0x80 | 30, 0x7F], out byte level, out ReadOnlySpan<byte> coefficients));
        Assert.Equal(30, level);
        Assert.Equal(1, coefficients.Length);

        Assert.False(RtpComfortNoisePayload.TryRead([], out _, out _));
    }

    [Fact]
    public void Write_RejectsLevelsAbove127AndShortDestinations()
    {
        Assert.False(RtpComfortNoisePayload.TryWrite(128, [], new byte[4], out _));
        Assert.False(RtpComfortNoisePayload.TryWrite(30, [1, 2, 3], new byte[3], out _));
        Assert.True(RtpComfortNoisePayload.TryWrite(127, [1, 2, 3], new byte[4], out int written));
        Assert.Equal(4, written);
    }

    [Theory]
    [InlineData(new byte[] { 30 })]
    [InlineData(new byte[] { 45 })]
    [InlineData(new byte[] { 50, 0x1F, 0xA0, 0x70, 0x90 })]
    public void ReadPayload_RendersAtItsLevelWithinOneDecibel(byte[] payload)
    {
        Assert.True(RtpComfortNoisePayload.TryRead(payload, out byte level, out ReadOnlySpan<byte> coefficients));
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update(level, coefficients);
        short[] pcm = new short[8000 * 4];
        generator.Render(pcm);

        double sum = 0;
        for (int i = 800; i < pcm.Length; i++)
        {
            sum += pcm[i] * (double)pcm[i];
        }

        double rms = Math.Sqrt(sum / (pcm.Length - 800));
        double dbov = 20 * Math.Log10(rms / ComfortNoiseGenerator.FullScaleRms);
        Assert.InRange(dbov, -level - 1.0, -level + 1.0);
    }
}
