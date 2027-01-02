#nullable enable

using HPD.Calls.Rtp;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Sip;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary><see cref="RealtimeMediaDefaults.Sip"/>: the SIP default codecs, G.711 µ-law then A-law, with no Opus.</summary>
public sealed class RealtimeMediaDefaultsSipTests
{
    [Fact]
    public void Sip_OffersPcmuThenPcma_AndNoOpus()
    {
        SipCallOptions options = RealtimeMediaDefaults.Sip;

        Assert.Collection(
            options.Codecs,
            pcmu =>
            {
                Assert.Equal("PCMU", pcmu.RtpMap.EncodingName);
                Assert.Equal(0, pcmu.RtpMap.PayloadType);
                Assert.Equal(8000, pcmu.RtpMap.ClockRate);
                Assert.IsType<G711CodecFactory>(pcmu.Factory);
                Assert.True(pcmu.IsAvailable());
            },
            pcma =>
            {
                Assert.Equal("PCMA", pcma.RtpMap.EncodingName);
                Assert.Equal(8, pcma.RtpMap.PayloadType);
                Assert.Equal(8000, pcma.RtpMap.ClockRate);
                Assert.IsType<G711CodecFactory>(pcma.Factory);
                Assert.True(pcma.IsAvailable());
            });
        Assert.DoesNotContain(options.Codecs, codec => codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase));

        // The rest are the SIP call defaults.
        var plain = new SipCallOptions();
        Assert.Equal(plain.Encryption, options.Encryption);
        Assert.Equal(plain.PacketTime, options.PacketTime);
        Assert.Equal(plain.TelephoneEvents, options.TelephoneEvents);
    }

    [Fact]
    public void Sip_ReturnsANewInstanceOnEachRead_AdjustableWithWith()
    {
        SipCallOptions first = RealtimeMediaDefaults.Sip;
        SipCallOptions second = RealtimeMediaDefaults.Sip;
        Assert.NotSame(first, second);
        Assert.NotSame(first.Codecs, second.Codecs);

        SipCallOptions adjusted = first with { Encryption = SipMediaEncryption.BestEffort, Codecs = [RtpAudioCodec.Pcma()] };
        Assert.Equal(SipMediaEncryption.BestEffort, adjusted.Encryption);
        Assert.Equal(2, RealtimeMediaDefaults.Sip.Codecs.Count);
    }

    [Fact]
    public async Task Sip_CodecsRunWithoutANativeLibrary()
    {
        var pcm = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
        IAudioCodecFactory codecs = RtpAudioCodec.Combine(RealtimeMediaDefaults.Sip.Codecs);
        foreach (AudioEncoding encoding in new[] { AudioEncoding.Pcmu, AudioEncoding.Pcma })
        {
            var encoded = new EncodedAudioFormat { Encoding = encoding, SampleRate = 8000, ChannelCount = 1, RtpClockRate = 8000 };
            Assert.True(codecs.TryCreateEncoder(pcm, encoded, new AudioEncodingOptions(), out IAudioEncoder encoder));
            Assert.True(codecs.TryCreateDecoder(encoded, out IAudioDecoder decoder));
            await encoder.DisposeAsync();
            await decoder.DisposeAsync();
        }
    }
}
