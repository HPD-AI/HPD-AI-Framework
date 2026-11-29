#nullable enable

using System.Net;
using HPD.Media.Sdp;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// Real PBX offers captured by the interop tests (<c>Interop/captured/*.sdp</c>, copied to the output) are answered by
/// <see cref="SipSdpNegotiator"/> with default options. Runs without Docker; with no captured files it has nothing to check.
/// </summary>
public sealed class CapturedOfferVectorTests
{
    [Fact]
    public async Task EveryCapturedOffer_IsAnswered()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Interop", "captured");
        string[] files = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.sdp").Order(StringComparer.Ordinal).ToArray() : [];
        foreach (string file in files)
        {
            string offer = await File.ReadAllTextAsync(file);
            var negotiator = new SipSdpNegotiator(new SipMediaOptions { Sdes = SdesMode.BestEffort }, new SipMediaAddresses(IPAddress.Parse("192.0.2.10"), 40000, 40001));
            (string answer, SipNegotiatedMedia media) = await negotiator.AnswerAsync(offer);

            string name = Path.GetFileName(file);
            SdpSessionDescription parsed = SipTestKit.Parse(answer);
            SdpMediaSection audio = parsed.MediaSections.Span[0];
            Assert.True(audio.Port != 0, $"{name}: the audio stream was rejected.");
            Assert.True(media.MediaMap.PrimarySendPayloadType is 0 or 8, $"{name}: G.711 was not chosen.");
            Assert.True(media.RemoteRtp is not null, $"{name}: no remote RTP address.");

            bool offeredCrypto = offer.Contains("a=crypto:", StringComparison.Ordinal);
            Assert.True(offeredCrypto == (media.Srtp is not null), $"{name}: SDES offered {offeredCrypto}, keyed {media.Srtp is not null}.");
            if (offer.Contains("telephone-event", StringComparison.OrdinalIgnoreCase))
            {
                Assert.NotNull(media.MediaMap.SendTelephoneEvent);
            }

            if (offer.Contains("a=rtcp-mux", StringComparison.Ordinal))
            {
                Assert.True(media.RtcpMux, $"{name}: rtcp-mux was offered but not answered.");
            }

            // The answer is stable: an unchanged re-offer is answered byte for byte the same (RFC 3264 section 8).
            (string again, SipNegotiatedMedia unchanged) = await negotiator.AnswerAsync(offer);
            Assert.Equal(answer, again);
            Assert.Equal(SipMediaChange.None, unchanged.Changes);
        }
    }
}
