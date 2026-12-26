#nullable enable

using HPD.Calls.Rtp;
using System.Net;
using HPD.Media.Rtcp;
using HPD.Media.RtpTransport;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using Xunit.Abstractions;

namespace HPD.Calls.Sip.Tests.Interop;

/// <summary>The PBX tests share fixed ports (the UAS port the PBX dials), so they never run in parallel.</summary>
[CollectionDefinition("Pbx", DisableParallelization = true)]
public sealed class PbxCollection
{
}

/// <summary>
/// Interop against a real Asterisk or FreeSWITCH in Docker (<c>Interop/pbx/docker-compose.yml</c>), driven by
/// <see cref="ScriptedSipPeer"/> with media from <see cref="SipSdpNegotiator"/> and <see cref="SipRtpMedia"/>:
/// PCMU echo quality, RFC 4733 both ways, SDES suites, latching behind Docker's NAT, separate RTCP and rtcp-mux, hold
/// and resume, offer-less INVITEs, early media, comfort noise, rekeying, and PBX-originated offers captured as vectors.
/// Skipped unless <c>HPD_PBX</c> names a reachable PBX (see <c>Interop/README.md</c>).
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class PbxInteropTests(ITestOutputHelper output)
{
    private const double EchoTone = 1020;
    private const short EchoAmplitude = 8000;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    private static PbxEnvironment Pbx => PbxEnvironment.Get().Environment!;

    [PbxFact]
    public async Task Pcmu_Echo_SnrAtLeast30Db()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("echo", "hpd", audio, Options() with { Codecs = [RtpAudioCodec.Pcmu()] }), cancel.Token);

        Assert.Equal(0, call.NegotiatedMedia.MediaMap.PrimarySendPayloadType);
        double snr = await MeasureEchoSnrAsync(call, audio, cancel.Token);
        output.WriteLine($"{Pbx.Name}: PCMU echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"PCMU echo SNR {snr:0.0} dB is below 30 dB.");
    }

    [PbxFact]
    public async Task Rfc4733_BothWays()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("dtmf", "hpd", new PcmRecorder(), Options()), cancel.Token);

        Assert.NotNull(call.NegotiatedMedia.MediaMap.SendTelephoneEvent);
        Assert.True(call.Pipeline.CanSendDtmf);
        await Task.Delay(TimeSpan.FromSeconds(1.5), cancel.Token); // the dialplan answers, waits 0.5 s, then reads
        await call.Pipeline.SendDtmfAsync(ScriptedSipPeerLoopbackTests.Digits("1234#"), TimeSpan.FromMilliseconds(120), cancel.Token);

        string received = await call.ReadDigitsAsync(5, TimeSpan.FromSeconds(20));
        output.WriteLine($"{Pbx.Name}: sent 1234#, received {received}");
        Assert.Equal("1234#", received);

        // The dialplan hangs up after sending: the PBX's BYE is answered with 200.
        await call.RemoteBye.WaitAsync(TimeSpan.FromSeconds(15), cancel.Token);
    }

    [PbxTheory]
    [InlineData(SdesCryptoSuite.AesCm128HmacSha1_80)]
    [InlineData(SdesCryptoSuite.AesCm128HmacSha1_32)]
    public async Task Sdes_RequiredSuites_EchoOverSrtp(SdesCryptoSuite suite)
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(
            Invite("echo", "hpd-srtp", audio, Options() with { Sdes = SdesMode.Required, CryptoSuites = [suite] }),
            cancel.Token);

        Assert.Equal(suite, call.NegotiatedMedia.Suite);
        Assert.NotNull(call.NegotiatedMedia.Srtp);
        double snr = await MeasureEchoSnrAsync(call, audio, cancel.Token);
        output.WriteLine($"{Pbx.Name}: {SdesCryptoSuites.GetName(suite)} echo SNR {snr:0.0} dB; dropped {call.Pipeline.DroppedRtpPackets}");
        Assert.True(snr >= 30, $"SRTP echo SNR {snr:0.0} dB is below 30 dB.");
    }

    [PbxFact]
    public async Task Sdes_OptionalSuites_EchoWhereAccepted()
    {
        SdesCryptoSuite[] suites =
        [
            SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_32,
            SdesCryptoSuite.Aes192CmHmacSha1_80, SdesCryptoSuite.Aes192CmHmacSha1_32,
            SdesCryptoSuite.AeadAes128Gcm, SdesCryptoSuite.AeadAes256Gcm
        ];
        var accepted = new List<string>();
        var rejected = new List<string>();
        var knownDefects = new List<string>();
        foreach (SdesCryptoSuite suite in suites)
        {
            if (PeerDefect(suite) is { } defect)
            {
                knownDefects.Add($"{SdesCryptoSuites.GetName(suite)} ({defect})");
                continue;
            }

            using var cancel = new CancellationTokenSource(CallTimeout);
            await using ScriptedSipPeer peer = StartPeer();
            var audio = new PcmRecorder();
            ScriptedSipCall call;
            try
            {
                call = await peer.InviteAsync(
                    Invite("echo", "hpd-srtp", audio, Options() with { Sdes = SdesMode.Required, CryptoSuites = [suite] }),
                    cancel.Token);
            }
            catch (Exception ex) when (ex is ScriptedSipException or SipSdpException)
            {
                rejected.Add($"{SdesCryptoSuites.GetName(suite)} ({ex.Message})");
                continue;
            }

            await using (call)
            {
                Assert.Equal(suite, call.NegotiatedMedia.Suite);
                output.WriteLine($"{SdesCryptoSuites.GetName(suite)}: offer answered with\n{call.RemoteAnswer}");
                double snr;
                try
                {
                    snr = await MeasureEchoSnrAsync(call, audio, cancel.Token);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"{SdesCryptoSuites.GetName(suite)} was accepted but the echo failed: {ex.Message} " +
                        $"(received {call.Pipeline.ReceivedRtpPackets} RTP, dropped {call.Pipeline.DroppedRtpPackets})", ex);
                }

                Assert.True(snr >= 30, $"{SdesCryptoSuites.GetName(suite)} echo SNR {snr:0.0} dB is below 30 dB.");
                accepted.Add($"{SdesCryptoSuites.GetName(suite)} ({snr:0.0} dB)");
            }
        }

        output.WriteLine($"{Pbx.Name} accepted: {string.Join(", ", accepted)}");
        output.WriteLine($"{Pbx.Name} rejected: {string.Join(", ", rejected)}");
        output.WriteLine($"{Pbx.Name} not attempted (peer defect): {string.Join(", ", knownDefects)}");
    }

    // FreeSWITCH 1.11.3 (safarov/freeswitch) answers AES-192 but derives its session keys with the AES-256 PRF over the
    // zero-padded master key: its bundled libsrtp forces kdf_keylen = 46 for every key longer than 30 bytes unless built
    // with OPENSSL_KDF (libs/srtp/srtp/srtp.c, srtp_stream_init_keys). That is not RFC 6188, whose section 7.4 vectors
    // this library matches, so AES-192 media never decrypts (FreeSWITCH logs "RTCP UNPROTECT ERR").
    private static string? PeerDefect(SdesCryptoSuite suite) =>
        Pbx.Kind == PbxKind.FreeSwitch && suite is SdesCryptoSuite.Aes192CmHmacSha1_80 or SdesCryptoSuite.Aes192CmHmacSha1_32
            ? "FreeSWITCH's libsrtp derives AES-192 keys with the AES-256 PRF; not RFC 6188"
            : null;

    private static readonly SipMediaOptions BestEffort = new() { Sdes = SdesMode.BestEffort };

    [PbxFact(PbxKind.Asterisk)]
    public async Task Sdes_BestEffortOffer_UpgradesToSrtp()
    {
        // Best effort: RTP/AVP with a=crypto lines, SRTP when the peer answers with a key. Asterisk does with
        // media_encryption_optimistic; FreeSWITCH cannot (Sdes_BestEffortOffer_StockBehavior).
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("echo", "hpd-srtp-optimistic", audio, BestEffort), cancel.Token);

        output.WriteLine($"{Pbx.Name}: best-effort answer suite {call.NegotiatedMedia.Suite}\n{call.RemoteAnswer}");
        Assert.NotNull(call.NegotiatedMedia.Srtp);
        Assert.Contains("RTP/AVP", call.RemoteAnswer!, StringComparison.Ordinal);
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo over best-effort SRTP.");
    }

    [PbxFact]
    public async Task Sdes_BestEffortOffer_StockBehavior()
    {
        // A best-effort offer against an endpoint without SDES configuration; this is why SDES is off by default. Asterisk (media_encryption=no) ignores the
        // a=crypto lines and answers plain RTP. Stock FreeSWITCH rejects a=crypto on RTP/AVP with 488
        // ("a=crypto in RTP/AVP, refer to rfc3711", switch_core_media.c); with NDLB-allow-crypto-in-avp it answers the
        // stream with port 0. A best-effort caller must re-offer without crypto after a 488 to reach it.
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        ScriptedInvite invite = Invite("echo", "hpd", audio, BestEffort);
        if (Pbx.Kind == PbxKind.FreeSwitch)
        {
            ScriptedSipException rejected = await Assert.ThrowsAsync<ScriptedSipException>(() => peer.InviteAsync(invite, cancel.Token));
            output.WriteLine($"freeswitch: best-effort offer to the stock profile -> {rejected.Message}");
            Assert.Equal(488, rejected.StatusCode);
            return;
        }

        await using ScriptedSipCall call = await peer.InviteAsync(invite, cancel.Token);
        output.WriteLine($"asterisk: best-effort offer to a plain endpoint -> suite {call.NegotiatedMedia.Suite?.ToString() ?? "none"}");
        Assert.Null(call.NegotiatedMedia.Srtp);
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo after the plain fallback answer.");
    }

    [PbxFact]
    public async Task Latching_AudioFlowsOnlyThroughTheLatchedSource()
    {
        // The PBX advertises its container address, which the host cannot reach: our RTP goes nowhere until we latch
        // onto the address its RTP really arrives from (Docker's NAT). Asterisk plays a tone at once; FreeSWITCH's
        // read-driven media loop sends only one frame per ~5 s read timeout until it hears us, which is still enough
        // for the plain-RTP probation (2 in-sequence packets). Either way, our tone comes back only through the latch.
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("latch", "hpd-latch", audio, Options(), latch: true), cancel.Token);
        IPEndPoint signaled = call.NegotiatedMedia.RemoteRtp!;

        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task sends = ToneAnalysis.SendToneAsync(call.Pipeline.OutboundAudio!, 440, sending.Token);
        bool echoed = await audio.WaitForToneAsync(440, TimeSpan.FromSeconds(30), cancel.Token);
        await sending.CancelAsync();
        await sends;
        IPEndPoint? actual = call.Transport.RemoteEndPoint;
        output.WriteLine($"{Pbx.Name}: signaled {signaled}, latched {actual}, changes: {string.Join("; ", call.RemoteChanges)}");

        Assert.True(echoed, "Our tone did not come back: media does not flow through the latched address.");
        if (Pbx.ExpectNat)
        {
            Assert.NotEqual(signaled, actual);
            Assert.Contains(call.RemoteChanges, change => !change.IsRtcp && change.Reason == RtpRemoteChangeReason.InitialLatch && change.New!.Equals(actual));
        }
    }

    [PbxFact]
    public async Task SeparateRtcp_MeasuresRoundTripTime()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("echo", "hpd", audio, Options() with { OfferRtcpMux = false }), cancel.Token);

        Assert.False(call.NegotiatedMedia.RtcpMux);
        Assert.NotNull(call.Transport.RemoteRtcpEndPoint);
        Assert.Contains($"a=rtcp:{call.Media.LocalAddresses.RtcpPort}", call.Negotiator.LocalDescription!, StringComparison.Ordinal);
        TimeSpan? rtt = await WaitForRttAsync(call, cancel.Token);
        output.WriteLine($"{Pbx.Name}: separate RTCP, RTT {rtt?.TotalMilliseconds:0.0} ms, RTCP sent {call.Transport.Statistics.SentRtcpPackets}, received {call.Transport.Statistics.ReceivedRtcpPackets}, remote RTCP {call.NegotiatedMedia.RemoteRtcp}");
        if (Pbx.Kind == PbxKind.FreeSwitch)
        {
            // FreeSWITCH 1.11.3 sends no separate RTCP to the peer: its RTCP auto-adjust latches onto its own self-wake
            // datagrams on the RTCP socket (log: "Auto Changing audio RTCP port from <peer> to <its own address>") and
            // every report then goes to itself. Our reports reach it; only the RTT cannot be measured. rtcp-mux works
            // (RtcpMux_MeasuresRoundTripTime).
            Assert.True(call.Transport.Statistics.SentRtcpPackets > 0, "No RTCP was sent on the separate RTCP path.");
            output.WriteLine("freeswitch: RTT not asserted (FreeSWITCH RTCP auto-adjust self-latch defect).");
            return;
        }

        Assert.NotNull(rtt);
    }

    [PbxFact]
    public async Task RtcpMux_MeasuresRoundTripTime()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("echo", "hpd-mux", audio, Options() with { OfferRtcpMux = true }), cancel.Token);

        Assert.True(call.NegotiatedMedia.RtcpMux, "The PBX did not answer rtcp-mux.");
        Assert.Null(call.Transport.RemoteRtcpEndPoint);
        TimeSpan? rtt = await WaitForRttAsync(call, cancel.Token);
        output.WriteLine($"{Pbx.Name}: rtcp-mux, RTT {rtt?.TotalMilliseconds:0.0} ms, RTCP received {call.Transport.Statistics.ReceivedRtcpPackets}");

        // Without a round trip, the last block says which link is missing: no block about our SSRC, one without an LSR, or neither.
        RtcpReceptionReportBlock? block = call.Pipeline.Sender?.GetStatistics(0).RemoteReport;
        Assert.True(rtt is not null,
            $"{Pbx.Name}: no RTT. RTCP sent {call.Transport.Statistics.SentRtcpPackets}, received {call.Transport.Statistics.ReceivedRtcpPackets}; " +
            $"the peer's block about us: {(block is { } b ? $"LSR {b.LastSenderReport}, DLSR {b.DelaySinceLastSenderReport}" : "none")}.");
    }

    [PbxFact]
    public async Task Hold_SendOnlyReInvite_ThenResume()
    {
        using var cancel = new CancellationTokenSource(CallTimeout * 2);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("hold", "hpd", audio, Options()), cancel.Token);
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo before hold.");

        SipNegotiatedMedia held = await call.ReInviteAsync(SdpMediaDirection.SendOnly, cancel.Token);
        output.WriteLine($"{Pbx.Name} hold answer:\n{call.RemoteAnswer}");
        Assert.True(held.MediaMap.CanSend);
        Assert.False(held.MediaMap.CanReceive);
        Assert.Matches("a=(recvonly|inactive)", call.RemoteAnswer!);

        SipNegotiatedMedia resumed = await call.ReInviteAsync(SdpMediaDirection.SendRecv, cancel.Token);
        Assert.True(resumed.MediaMap.CanReceive);
        Assert.True(resumed.MediaMap.CanSend);
        Assert.DoesNotMatch("a=(recvonly|sendonly|inactive)", call.RemoteAnswer!); // FreeSWITCH omits a=sendrecv
        Assert.True(await HearsEchoAsync(call, audio, 600, cancel.Token), "No echo after resume.");
    }

    [PbxFact]
    public async Task Rekey_ReInviteWithNewKeys_KeepsAudio()
    {
        using var cancel = new CancellationTokenSource(CallTimeout * 2);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(
            Invite("echo", "hpd-srtp", audio, Options() with { Sdes = SdesMode.Required, CryptoSuites = [SdesCryptoSuite.AesCm128HmacSha1_80] }),
            cancel.Token);
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo before the rekey.");
        ReadOnlyMemory<byte> oldKey = call.NegotiatedMedia.Srtp!.Value.OutboundMasterKey;

        call.Negotiator.RenewKeys();
        SipNegotiatedMedia rekeyed = await call.ReInviteAsync(SdpMediaDirection.SendRecv, cancel.Token);

        Assert.True(rekeyed.Changes.HasFlag(SipMediaChange.Keys));
        Assert.False(oldKey.Span.SequenceEqual(rekeyed.Srtp!.Value.OutboundMasterKey.Span));
        Assert.True(await HearsEchoAsync(call, audio, 600, cancel.Token), "No echo after the rekey.");
    }

    [PbxFact]
    public async Task OfferlessInvite_PbxOffersIn200_AnswerInAck()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("echo", "hpd", audio, Options()) with { OfferLess = true }, cancel.Token);

        Assert.NotNull(call.RemoteOffer);
        Capture("offerless-200", call.RemoteOffer!);
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo on the offer-less call.");
    }

    [PbxFact]
    public async Task EarlyMedia_183ThenAnswer()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        Task<ScriptedSipCall> inviting = peer.InviteAsync(Invite("early", "hpd", audio, Options()), cancel.Token);

        // The early tone plays before the 200: the 183's SDP started the media.
        Task<bool> early = audio.WaitForToneAsync(1000, TimeSpan.FromSeconds(10), cancel.Token);
        if (await Task.WhenAny(early, inviting) == inviting && inviting.IsFaulted)
        {
            await inviting; // surfaces the INVITE's failure
        }

        Assert.True(await early, "No early media.");
        await using ScriptedSipCall call = await inviting;
        Assert.Contains(call.ProvisionalResponses, r => r.StatusCode == 183 && r.HasSdp);
        Assert.NotNull(call.EarlyMedia);
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo after the answer.");
    }

    [PbxFact]
    public async Task ComfortNoise_OfferedBestEffort()
    {
        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = StartPeer();
        var audio = new PcmRecorder();
        await using ScriptedSipCall call = await peer.InviteAsync(Invite("echo", "hpd", audio, Options() with { ComfortNoise = true }), cancel.Token);

        byte? cn = call.NegotiatedMedia.MediaMap.ReceiveComfortNoisePayloadType;
        output.WriteLine($"{Pbx.Name}: CN {(cn is null ? "not answered" : $"answered on PT {cn}")}\n{call.RemoteAnswer}");
        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo with CN offered.");
    }

    [PbxTheory]
    [InlineData("plain")]
    [InlineData("srtp")]
    [InlineData("srtp32")]
    [InlineData("srtp-all")]
    [InlineData("mux")]
    public async Task PbxOriginated_OfferCapturedAndAnswered(string scenario)
    {
        (string asteriskEndpoint, string freeSwitchVariables) = scenario switch
        {
            "plain" => ("hpd", "rtcp_mux=false"),
            "srtp" => ("hpd-srtp", "rtp_secure_media_outbound=true:AES_CM_128_HMAC_SHA1_80:AES_CM_128_HMAC_SHA1_32"),
            "srtp32" => ("hpd-srtp32", "rtp_secure_media_outbound=true:AES_CM_128_HMAC_SHA1_32"),
            "srtp-all" => ("hpd-srtp", "rtp_secure_media_outbound=true"),
            "mux" => ("hpd-mux", string.Empty),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        using var cancel = new CancellationTokenSource(CallTimeout);
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions
        {
            Port = Pbx.LocalSipPort,
            AdvertisedAddress = Pbx.MediaAddress
        });
        var audio = new PcmRecorder();
        Task<ScriptedSipCall> answering = peer.AcceptNextCallAsync(
            new ScriptedAnswer { Media = MediaOptions(audio, BestEffort) }, // best effort: SRTP when offered
            cancel.Token);
        await PbxControl.OriginateAsync(Pbx, asteriskEndpoint, freeSwitchVariables, Pbx.CallbackUri, cancel.Token);
        await using ScriptedSipCall call = await answering;

        Assert.NotNull(call.RemoteOffer);
        Capture($"originate-{scenario}", call.RemoteOffer!);
        output.WriteLine($"{Pbx.Name} {scenario} offer:\n{call.RemoteOffer}\nnegotiated suite {call.NegotiatedMedia.Suite}, mux {call.NegotiatedMedia.RtcpMux}");
        if (scenario.StartsWith("srtp", StringComparison.Ordinal))
        {
            Assert.NotNull(call.NegotiatedMedia.Srtp);
        }

        if (scenario == "srtp32")
        {
            Assert.Contains("AES_CM_128_HMAC_SHA1_32", call.RemoteOffer!, StringComparison.Ordinal);
        }

        if (scenario == "mux")
        {
            Assert.True(call.NegotiatedMedia.RtcpMux, "The PBX did not offer rtcp-mux.");
        }

        Assert.True(await HearsEchoAsync(call, audio, 440, cancel.Token), "No echo on the PBX-originated call.");
    }

    private static ScriptedSipPeer StartPeer() => ScriptedSipPeer.Start(new ScriptedSipPeerOptions { AdvertisedAddress = Pbx.MediaAddress });

    // Plain RTP unless a test is about SDES: stock FreeSWITCH rejects the library's default best-effort offer
    // (RTP/AVP with a=crypto) with 488; Sdes_BestEffortOffer_StockBehavior pins that.
    private static SipMediaOptions Options() => new() { Sdes = SdesMode.Off };

    private static ScriptedMediaOptions MediaOptions(PcmRecorder audio, SipMediaOptions media) => new()
    {
        Media = media,
        Bind = IPAddress.Any,
        Advertised = Pbx.MediaAddress,
        Inbound = audio
    };

    private static ScriptedInvite Invite(string extension, string profile, PcmRecorder audio, SipMediaOptions media, bool latch = false) => new()
    {
        Proxy = latch ? Pbx.LatchSip : Pbx.Sip,
        RequestUri = Pbx.Uri(extension, latch),
        FromUser = Pbx.Endpoint(profile),
        Media = MediaOptions(audio, media)
    };

    private static async Task<double> MeasureEchoSnrAsync(ScriptedSipCall call, PcmRecorder audio, CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = ToneAnalysis.SendToneAsync(call.Pipeline.OutboundAudio!, EchoTone, sending.Token, EchoAmplitude);
        await audio.WaitForToneAsync(EchoTone, TimeSpan.FromSeconds(10), cancellationToken);
        audio.Clear();
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        short[] recording = audio.Snapshot();
        await sending.CancelAsync();
        await sends;
        List<double> windows = ToneAnalysis.WindowSnrs(recording, audio.SampleRate, EchoTone, EchoAmplitude);
        Assert.True(windows.Count >= 10, $"The echo carried the tone in only {windows.Count} of the 200 ms windows of {recording.Length} samples.");
        return ToneAnalysis.Median(windows);
    }

    private static async Task<bool> HearsEchoAsync(ScriptedSipCall call, PcmRecorder audio, double frequency, CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = ToneAnalysis.SendToneAsync(call.Pipeline.OutboundAudio!, frequency, sending.Token);
        bool heard = await audio.WaitForToneAsync(frequency, TimeSpan.FromSeconds(10), cancellationToken);
        await sending.CancelAsync();
        await sends;
        return heard;
    }

    private static async Task<TimeSpan?> WaitForRttAsync(ScriptedSipCall call, CancellationToken cancellationToken)
    {
        // RTCP intervals are 5 s on both sides; an RTT needs our SR echoed in the PBX's next report.
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = ToneAnalysis.SendToneAsync(call.Pipeline.OutboundAudio!, 440, sending.Token);
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
        while (DateTime.UtcNow < deadline && call.Pipeline.RoundTripTime is null)
        {
            await Task.Delay(100, cancellationToken);
        }

        await sending.CancelAsync();
        await sends;
        return call.Pipeline.RoundTripTime;
    }

    private void Capture(string scenario, string sdp)
    {
        // Captured offers become committed vectors (CapturedOfferVectorTests). An existing file is kept unless
        // HPD_PBX_RECAPTURE=1, so reruns do not churn the random o= ids and keys.
        string directory = PbxEnvironment.CapturedSourceDirectory();
        if (!Directory.Exists(directory))
        {
            output.WriteLine($"Capture directory {directory} not found; offer not written.");
            return;
        }

        string path = Path.Combine(directory, $"{Pbx.Name}-{scenario}.sdp");
        if (File.Exists(path) && Environment.GetEnvironmentVariable("HPD_PBX_RECAPTURE") != "1")
        {
            return;
        }

        File.WriteAllText(path, sdp);
        output.WriteLine($"Captured {path}");
    }
}
