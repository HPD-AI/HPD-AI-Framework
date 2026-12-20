#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using HPD.Media.RtpTransport;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using static HPD.Calls.Sip.Tests.SipTestKit;

namespace HPD.Calls.Sip.Tests;

/// <summary>
/// Two <see cref="SipRtpMedia"/> instances over loopback UDP, negotiated by two <see cref="SipSdpNegotiator"/>s:
/// PCMU audio both ways plain and with SDES, hold and resume, rekeying through a re-offer, and rtcp-mux against
/// separate RTCP.
/// </summary>
public sealed class SipRtpMediaLoopbackTests
{
    private static readonly SipMediaOptions Base = new()
    {
        Inactivity = null,
        RtcpInterval = TimeSpan.FromMilliseconds(250)
    };

    [Fact]
    public async Task PlainPcmu_FlowsBothWays()
    {
        await using CallPair pair = await CallPair.StartAsync(Base with { Sdes = SdesMode.Off }, Base with { Sdes = SdesMode.Off });

        Assert.Null(pair.CallerMedia.Srtp);
        Assert.Null(pair.CalleeMedia.Srtp);
        Assert.Equal(0, pair.CallerMedia.MediaMap.PrimarySendPayloadType);
        await pair.AssertAudioBothWaysAsync();
        Assert.Equal(0, pair.CallerPipeline.DroppedRtpPackets);
        Assert.Equal(0, pair.CalleePipeline.DroppedRtpPackets);
    }

    [Theory]
    [InlineData(SdesCryptoSuite.AesCm128HmacSha1_80)]
    [InlineData(SdesCryptoSuite.Aes256CmHmacSha1_80)]
    [InlineData(SdesCryptoSuite.AesCm128HmacSha1_32)]
    [InlineData(SdesCryptoSuite.AeadAes256Gcm)]
    public async Task SdesPcmu_FlowsBothWays(SdesCryptoSuite suite)
    {
        await using CallPair pair = await CallPair.StartAsync(
            Base with { Sdes = SdesMode.BestEffort, CryptoSuites = [suite] },
            Base with { Sdes = SdesMode.BestEffort });

        Assert.Equal(suite, pair.CallerMedia.Suite);
        Assert.Equal(suite, pair.CalleeMedia.Suite);
        Assert.True(pair.CallerMedia.Srtp!.Value.OutboundMasterKey.Span.SequenceEqual(pair.CalleeMedia.Srtp!.Value.InboundMasterKey.Span));
        await pair.AssertAudioBothWaysAsync();
        Assert.Equal(0, pair.CallerPipeline.DroppedRtpPackets);
        Assert.Equal(0, pair.CalleePipeline.DroppedRtpPackets);
    }

    [Fact]
    public async Task HoldAndResume_ThroughApplyAsync()
    {
        await using CallPair pair = await CallPair.StartAsync(Base, Base);
        await pair.AssertAudioBothWaysAsync();
        AudioPipeline callerPipeline = pair.CallerPipeline;
        AudioPipeline calleePipeline = pair.CalleePipeline;

        (SipNegotiatedMedia callerHold, SipNegotiatedMedia calleeHold) = await pair.ReOfferFromCallerAsync(SdpMediaDirection.SendOnly);

        Assert.Equal(SipMediaChange.Direction, callerHold.Changes);
        Assert.Equal(SipMediaChange.Direction, calleeHold.Changes);
        Assert.Same(callerPipeline, pair.CallerPipeline);
        Assert.Same(calleePipeline, pair.CalleePipeline);
        Assert.False(pair.CalleePipeline.MediaMap.CanSend);
        Assert.False(pair.CallerPipeline.MediaMap.CanReceive);
        Assert.True(await pair.CalleeHearsAsync(440), "The held callee should still hear the caller.");

        await pair.ReOfferFromCallerAsync(SdpMediaDirection.SendRecv);

        Assert.Same(callerPipeline, pair.CallerPipeline);
        Assert.Same(calleePipeline, pair.CalleePipeline);
        await pair.AssertAudioBothWaysAsync();
    }

    [Fact]
    public async Task LegacyZeroAddressHold_SuspendsTheCalleesSending()
    {
        await using CallPair pair = await CallPair.StartAsync(Base with { HoldStyle = SipHoldStyle.LegacyZeroAddress }, Base);
        await pair.AssertAudioBothWaysAsync();

        (_, SipNegotiatedMedia calleeHold) = await pair.ReOfferFromCallerAsync(SdpMediaDirection.SendOnly);

        Assert.True(calleeHold.RemoteLegacyHold);
        Assert.Null(pair.Callee.Transport!.RemoteEndPoint);
        Assert.True(await pair.CalleeHearsAsync(440));

        await pair.ReOfferFromCallerAsync(SdpMediaDirection.SendRecv);
        Assert.NotNull(pair.Callee.Transport!.RemoteEndPoint);
        await pair.AssertAudioBothWaysAsync();
    }

    [Fact]
    public async Task StartedOnHold_ResumeReplacesThePipeline()
    {
        // The callee answers an initial sendonly offer: its pipeline starts without sending.
        await using CallPair pair = await CallPair.StartAsync(Base, Base, initialDirection: SdpMediaDirection.SendOnly);
        Assert.False(pair.CalleePipeline.MediaMap.CanSend);
        Assert.True(await pair.CalleeHearsAsync(440));
        AudioPipeline onHold = pair.CalleePipeline;

        await pair.ReOfferFromCallerAsync(SdpMediaDirection.SendRecv);

        Assert.NotSame(onHold, pair.CalleePipeline);
        Assert.Same(pair.CalleePipeline, pair.Callee.Pipeline);
        await pair.AssertAudioBothWaysAsync();
    }

    [Fact]
    public async Task Rekey_ThroughAReOffer()
    {
        SipMediaOptions sdes = Base with { Sdes = SdesMode.BestEffort };
        await using CallPair pair = await CallPair.StartAsync(sdes, sdes);
        await pair.AssertAudioBothWaysAsync();
        AudioPipeline callerPipeline = pair.CallerPipeline;
        AudioPipeline calleePipeline = pair.CalleePipeline;
        ReadOnlyMemory<byte> oldKey = pair.CallerMedia.Srtp!.Value.OutboundMasterKey;

        pair.CallerSdp.RenewKeys();
        (SipNegotiatedMedia caller, SipNegotiatedMedia callee) = await pair.ReOfferFromCallerAsync(SdpMediaDirection.SendRecv);

        Assert.Equal(SipMediaChange.Keys, caller.Changes);
        Assert.Equal(SipMediaChange.Keys, callee.Changes);
        Assert.False(oldKey.Span.SequenceEqual(caller.Srtp!.Value.OutboundMasterKey.Span));
        Assert.True(caller.Srtp.Value.OutboundMasterKey.Span.SequenceEqual(callee.Srtp!.Value.InboundMasterKey.Span));
        Assert.Same(callerPipeline, pair.CallerPipeline);
        Assert.Same(calleePipeline, pair.CalleePipeline);
        await pair.AssertAudioBothWaysAsync();
    }

    [Fact]
    public async Task RtcpMux_ClosesTheRtcpPortAndRtcpFlowsOnTheRtpPort()
    {
        await using CallPair pair = await CallPair.StartAsync(Base with { OfferRtcpMux = true }, Base);

        Assert.True(pair.CallerMedia.RtcpMux);
        Assert.True(pair.CalleeMedia.RtcpMux);
        Assert.False(pair.Caller.RtcpPortOpen);
        Assert.False(pair.Callee.RtcpPortOpen);
        Assert.Null(pair.Caller.Transport!.RemoteRtcpEndPoint);
        Assert.Null(pair.Callee.Transport!.RemoteRtcpEndPoint);
        await pair.AssertAudioBothWaysAsync();
        await pair.AssertRtcpFlowsAsync();
    }

    [Fact]
    public async Task SeparateRtcp_UsesThePortPair()
    {
        await using CallPair pair = await CallPair.StartAsync(Base, Base);

        Assert.False(pair.CallerMedia.RtcpMux);
        Assert.True(pair.Caller.RtcpPortOpen);
        Assert.True(pair.Callee.RtcpPortOpen);
        Assert.Equal(pair.Caller.LocalAddresses.RtpPort + 1, pair.Caller.LocalAddresses.RtcpPort);
        Assert.Equal(0, pair.Caller.LocalAddresses.RtpPort % 2);
        Assert.Equal(pair.Callee.LocalAddresses.RtcpPort, pair.CallerMedia.RemoteRtcp!.Port);
        await pair.AssertAudioBothWaysAsync();
        await pair.AssertRtcpFlowsAsync();
    }

    [Fact]
    public async Task RtcpMux_DroppedLaterRebindsTheRtcpPort()
    {
        // Mux is in use; later the callee re-offers (still offering mux) and the caller declines it.
        await using CallPair pair = await CallPair.StartAsync(Base with { OfferRtcpMux = true, AcceptRtcpMux = false }, Base);
        Assert.False(pair.Caller.RtcpPortOpen);

        (SipNegotiatedMedia caller, SipNegotiatedMedia callee) = await pair.ReOfferFromCalleeAsync(SdpMediaDirection.SendRecv);

        Assert.True(caller.Changes.HasFlag(SipMediaChange.Rtcp | SipMediaChange.Remote));
        Assert.False(callee.RtcpMux);
        Assert.True(pair.Caller.RtcpPortOpen);
        Assert.True(pair.Callee.RtcpPortOpen);
        Assert.NotNull(pair.Caller.Transport!.RemoteRtcpEndPoint);
        await pair.AssertAudioBothWaysAsync();
        await pair.AssertRtcpFlowsAsync();
    }

    [Fact]
    public async Task RemovedStream_SuspendsSending()
    {
        await using CallPair pair = await CallPair.StartAsync(Base with { Sdes = SdesMode.Off }, Base with { Sdes = SdesMode.Off });
        string removed = pair.CallerSdp.CreateOffer().Replace($"m=audio {pair.Caller.LocalAddresses.RtpPort} ", "m=audio 0 ", StringComparison.Ordinal);

        (_, SipNegotiatedMedia media) = await pair.CalleeSdp.AnswerAsync(removed);
        AudioPipeline pipeline = await pair.Callee.ApplyAsync(media);

        Assert.True((media.Changes & SipMediaChange.Removed) != 0);
        Assert.Same(pair.CalleePipeline, pipeline);
        Assert.Null(pair.Callee.Transport!.RemoteEndPoint);
    }

    [Fact]
    public async Task Lifecycle_StartTwiceApplyBeforeStartAndDispose()
    {
        SipRtpMedia media = SipRtpMedia.Bind(Base, IPAddress.Loopback, null, null);
        SipSdpNegotiator negotiator = new(Base, media.LocalAddresses);
        SipSdpNegotiator peer = Negotiator(Base with { Sdes = SdesMode.Off }, "127.0.0.1", 49170);
        (string answer, _) = await peer.AnswerAsync(negotiator.CreateOffer());
        SipNegotiatedMedia negotiated = await negotiator.ApplyAnswerAsync(answer);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await media.ApplyAsync(negotiated));
        AudioPipeline pipeline = await media.StartAsync(negotiated, inbound: null);
        Assert.Same(pipeline, media.Pipeline);
        Assert.NotNull(pipeline.InboundAudio);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await media.StartAsync(negotiated, inbound: null));

        await media.DisposeAsync();
        await media.DisposeAsync();
        Assert.Null(media.Pipeline);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await media.ApplyAsync(negotiated));
    }

    [Fact]
    public async Task Bind_UsesTheRangeAndTheAdvertisedAddress()
    {
        int first = 42000 + (Random.Shared.Next(0, 2000) * 2);
        await using SipRtpMedia media = SipRtpMedia.Bind(Base, IPAddress.Loopback, IPAddress.Parse("203.0.113.9"), new HPD.Media.Transport.UdpPortRange(first, first + 19));

        Assert.Equal(IPAddress.Parse("203.0.113.9"), media.LocalAddresses.Address);
        Assert.InRange(media.LocalAddresses.RtpPort, first, first + 18);
        Assert.Equal(0, media.LocalAddresses.RtpPort % 2);
        Assert.Equal(media.LocalAddresses.RtpPort + 1, media.LocalAddresses.RtcpPort);

        await using SipRtpMedia wildcard = SipRtpMedia.Bind(Base, IPAddress.Any, null, null);
        Assert.False(wildcard.LocalAddresses.Address.Equals(IPAddress.Any));
    }

    private sealed class CallPair : IAsyncDisposable
    {
        private CallPair(SipRtpMedia caller, SipRtpMedia callee, SipSdpNegotiator callerSdp, SipSdpNegotiator calleeSdp)
        {
            Caller = caller;
            Callee = callee;
            CallerSdp = callerSdp;
            CalleeSdp = calleeSdp;
        }

        public SipRtpMedia Caller { get; }

        public SipRtpMedia Callee { get; }

        public SipSdpNegotiator CallerSdp { get; }

        public SipSdpNegotiator CalleeSdp { get; }

        public ToneProbe CallerProbe { get; } = new();

        public ToneProbe CalleeProbe { get; } = new();

        public SipNegotiatedMedia CallerMedia { get; private set; } = null!;

        public SipNegotiatedMedia CalleeMedia { get; private set; } = null!;

        public AudioPipeline CallerPipeline { get; private set; } = null!;

        public AudioPipeline CalleePipeline { get; private set; } = null!;

        public static async Task<CallPair> StartAsync(
            SipMediaOptions callerOptions,
            SipMediaOptions calleeOptions,
            SdpMediaDirection initialDirection = SdpMediaDirection.SendRecv)
        {
            SipRtpMedia caller = SipRtpMedia.Bind(callerOptions, IPAddress.Loopback, null, null);
            SipRtpMedia callee = SipRtpMedia.Bind(calleeOptions, IPAddress.Loopback, null, null);
            var pair = new CallPair(caller, callee, new SipSdpNegotiator(callerOptions, caller.LocalAddresses), new SipSdpNegotiator(calleeOptions, callee.LocalAddresses));
            try
            {
                string offer = pair.CallerSdp.CreateOffer(initialDirection);
                (string answer, SipNegotiatedMedia calleeMedia) = await pair.CalleeSdp.AnswerAsync(offer);
                SipNegotiatedMedia callerMedia = await pair.CallerSdp.ApplyAnswerAsync(answer);
                pair.CalleeMedia = calleeMedia;
                pair.CallerMedia = callerMedia;
                pair.CalleePipeline = await callee.StartAsync(calleeMedia, pair.CalleeProbe);
                pair.CallerPipeline = await caller.StartAsync(callerMedia, pair.CallerProbe);
                return pair;
            }
            catch
            {
                await pair.DisposeAsync();
                throw;
            }
        }

        public async Task<(SipNegotiatedMedia Caller, SipNegotiatedMedia Callee)> ReOfferFromCallerAsync(SdpMediaDirection direction)
        {
            string offer = CallerSdp.CreateOffer(direction);
            (string answer, SipNegotiatedMedia calleeMedia) = await CalleeSdp.AnswerAsync(offer);
            SipNegotiatedMedia callerMedia = await CallerSdp.ApplyAnswerAsync(answer);
            CalleePipeline = await Callee.ApplyAsync(calleeMedia);
            CallerPipeline = await Caller.ApplyAsync(callerMedia);
            CallerMedia = callerMedia;
            CalleeMedia = calleeMedia;
            return (callerMedia, calleeMedia);
        }

        public async Task<(SipNegotiatedMedia Caller, SipNegotiatedMedia Callee)> ReOfferFromCalleeAsync(SdpMediaDirection direction)
        {
            string offer = CalleeSdp.CreateOffer(direction);
            (string answer, SipNegotiatedMedia callerMedia) = await CallerSdp.AnswerAsync(offer);
            SipNegotiatedMedia calleeMedia = await CalleeSdp.ApplyAnswerAsync(answer);
            CalleePipeline = await Callee.ApplyAsync(calleeMedia);
            CallerPipeline = await Caller.ApplyAsync(callerMedia);
            CallerMedia = callerMedia;
            CalleeMedia = calleeMedia;
            return (callerMedia, calleeMedia);
        }

        /// <summary>The caller sends 440 Hz and the callee 1000 Hz until each hears the other.</summary>
        public async Task AssertAudioBothWaysAsync()
        {
            CallerProbe.Reset();
            CalleeProbe.Reset();
            using var sending = new CancellationTokenSource(SipTestKit.Timeout);
            Task callerSends = SendUntilCancelledAsync(CallerPipeline.OutboundAudio!, 440, sending.Token);
            Task calleeSends = SendUntilCancelledAsync(CalleePipeline.OutboundAudio!, 1000, sending.Token);
            bool calleeHears = await CalleeProbe.WaitForToneAsync(440, 1000, TimeSpan.FromSeconds(10));
            bool callerHears = await CallerProbe.WaitForToneAsync(1000, 440, TimeSpan.FromSeconds(10));
            await sending.CancelAsync();
            await Task.WhenAll(callerSends, calleeSends);
            Assert.True(calleeHears, "The callee did not hear the caller's 440 Hz tone.");
            Assert.True(callerHears, "The caller did not hear the callee's 1000 Hz tone.");
        }

        /// <summary>The caller sends 440 Hz until the callee hears it.</summary>
        public async Task<bool> CalleeHearsAsync(double frequency)
        {
            CalleeProbe.Reset();
            using var sending = new CancellationTokenSource(SipTestKit.Timeout);
            Task callerSends = SendUntilCancelledAsync(CallerPipeline.OutboundAudio!, frequency, sending.Token);
            bool heard = await CalleeProbe.WaitForToneAsync(frequency, 1000, TimeSpan.FromSeconds(10));
            await sending.CancelAsync();
            await callerSends;
            return heard;
        }

        public async Task AssertRtcpFlowsAsync()
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(10) &&
                   (Caller.Transport!.Statistics.ReceivedRtcpPackets == 0 || Callee.Transport!.Statistics.ReceivedRtcpPackets == 0 ||
                    CallerPipeline.RoundTripTime is null || CalleePipeline.RoundTripTime is null))
            {
                await Task.Delay(50);
            }

            Assert.True(Caller.Transport!.Statistics.ReceivedRtcpPackets > 0, "The caller received no RTCP.");
            Assert.True(Callee.Transport!.Statistics.ReceivedRtcpPackets > 0, "The callee received no RTCP.");
            Assert.NotNull(CallerPipeline.RoundTripTime);
            Assert.NotNull(CalleePipeline.RoundTripTime);
        }

        public async ValueTask DisposeAsync()
        {
            await Caller.DisposeAsync();
            await Callee.DisposeAsync();
        }

        private static async Task SendUntilCancelledAsync(IAudioSink sink, double frequency, CancellationToken cancellationToken)
        {
            try
            {
                await SendToneAsync(sink, frequency, int.MaxValue, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>Keeps the last 100 ms of decoded audio and looks for a dominant tone in it.</summary>
    private sealed class ToneProbe : IAudioFrameViewSink
    {
        private const int WindowSamples = 800;
        private readonly object gate = new();
        private readonly short[] window = new short[WindowSamples];
        private int next;
        private int count;
        private int sampleRate = 8000;

        public bool TryWrite(in AudioFrameView frame)
        {
            ReadOnlySpan<byte> data = frame.Data;
            lock (gate)
            {
                sampleRate = frame.Format.SampleRate;
                for (int offset = 0; offset + 1 < data.Length; offset += 2)
                {
                    window[next] = BinaryPrimitives.ReadInt16LittleEndian(data[offset..]);
                    next = (next + 1) % WindowSamples;
                    count = Math.Min(count + 1, WindowSamples);
                }
            }

            return true;
        }

        public void Reset()
        {
            lock (gate)
            {
                next = 0;
                count = 0;
            }
        }

        public async Task<bool> WaitForToneAsync(double frequency, double other, TimeSpan timeout)
        {
            var clock = Stopwatch.StartNew();
            short[] snapshot = new short[WindowSamples];
            while (clock.Elapsed < timeout)
            {
                int rate;
                bool full;
                lock (gate)
                {
                    full = count == WindowSamples;
                    rate = sampleRate;
                    for (int i = 0; i < WindowSamples; i++)
                    {
                        snapshot[i] = window[(next + i) % WindowSamples];
                    }
                }

                if (full)
                {
                    double target = Goertzel(snapshot, rate, frequency);
                    double rival = Goertzel(snapshot, rate, other);
                    if (target > 1e12 && target > 100 * Math.Max(rival, 1))
                    {
                        return true;
                    }
                }

                await Task.Delay(20);
            }

            return false;
        }
    }
}
