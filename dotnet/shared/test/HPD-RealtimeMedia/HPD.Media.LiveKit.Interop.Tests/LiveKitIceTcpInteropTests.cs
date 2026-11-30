#nullable enable

using System.Diagnostics.Metrics;
using System.Threading.Channels;
using HPD.Audio.Rtp;
using HPD.Media.WebRTC;
using Xunit.Abstractions;

// The LiveKit containers and real-time audio of the interop collections must not compete: collections run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// ICE-TCP against a real LiveKit SFU (design T-S9 section 4.7): with the server's UDP unreachable and TURN off, two HPD
/// clients join over ICE-TCP to the server's <c>tcp passive</c> candidates (<c>rtc.tcp_port</c>), publish Opus, subscribe to
/// each other, and hear each other at the T-S7 bar (SNR ≥ 30 dB); the selected pair is TCP (events 5740 and 5741, and the
/// <c>hpd.webrtc.ice_tcp.pairs</c> metric).
/// </summary>
[Collection(LiveKitTcpServerCollection.Name)]
public sealed class LiveKitIceTcpInteropTests(LiveKitTcpServerFixture server, ITestOutputHelper output)
{
    private const int IceTcpConnected = 5740;
    private const int IceTcpPairSelected = 5741;
    private const int ToneFrames = 150;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [DockerFact]
    public async Task WithUdpBlocked_TwoClientsJoinOverIceTcp_PublishSubscribe_AndHearEachOtherAtHighSnr()
    {
        string room = "hpd-icetcp-" + Guid.NewGuid().ToString("N")[..8];
        using var meters = new ScopedMeterFactory();
        using var outcomes = new PairOutcomes(meters);
        await using TcpParticipant alice = await TcpParticipant.JoinAsync(server, room, "alice", meters, output);
        await using TcpParticipant bob = await TcpParticipant.JoinAsync(server, room, "bob", meters, output);

        await Task.WhenAll(alice.Room.WaitForMediaConnectedAsync(), bob.Room.WaitForMediaConnectedAsync()).WaitAsync(Timeout);
        Assert.Equal(WebRtcPeerConnectionState.Connected, alice.Room.MediaState);

        // Every selected pair is ICE-TCP to the server's rtc.tcp_port: nothing else can work on this network.
        foreach (TcpParticipant participant in new[] { alice, bob })
        {
            Assert.True(participant.Log.Count(IceTcpConnected) >= 1, $"{participant.Identity} opened no ICE-TCP connection.");
            string selected = participant.Log.Entries.Last(e => e.Event.Id == IceTcpPairSelected).Message;
            Assert.Contains(":" + server.TcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture), selected, StringComparison.Ordinal);
            output.WriteLine($"{participant.Identity}: {selected}");
        }

        Assert.True(outcomes.Count("selected") >= 2, $"{outcomes.Count("selected")} TCP pairs selected.");

        LiveKitLocalAudioTrack aliceTrack = await alice.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "alice-mic", Name = "alice" });
        LiveKitLocalAudioTrack bobTrack = await bob.Room.PublishAudioTrackAsync(new LiveKitAudioTrackOptions { Cid = "bob-mic", Name = "bob" });
        LiveKitRemoteAudioTrack bobAtAlice = (await alice.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == bobTrack.Sid)).Track;
        LiveKitRemoteAudioTrack aliceAtBob = (await bob.NextEventAsync<LiveKitRemoteAudioTrackSubscribedEvent>(e => e.Track.TrackSid == aliceTrack.Sid)).Track;

        var heardByAlice = new PcmCapture();
        var heardByBob = new PcmCapture();
        await using RtpAudioSession aliceSends = await InteropAudio.StartSessionAsync(aliceTrack.Transceiver, null);
        await using RtpAudioSession bobSends = await InteropAudio.StartSessionAsync(bobTrack.Transceiver, null);
        await using RtpAudioSession aliceHears = await InteropAudio.StartSessionAsync(bobAtAlice.Transceiver, heardByAlice);
        await using RtpAudioSession bobHears = await InteropAudio.StartSessionAsync(aliceAtBob.Transceiver, heardByBob);

        await Task.WhenAll(
            InteropAudio.StreamToneAsync(aliceSends.OutboundAudio!, 600, ToneFrames),
            InteropAudio.StreamToneAsync(bobSends.OutboundAudio!, 900, ToneFrames)).WaitAsync(Timeout);
        await Task.Delay(500);

        double atBob = InteropAudio.Snr(heardByBob.Samples(), 600);
        double atAlice = InteropAudio.Snr(heardByAlice.Samples(), 900);
        output.WriteLine($"over ICE-TCP: alice -> bob 600 Hz at {atBob:F1} dB ({bobHears.ReceivedRtpPackets} packets); bob -> alice 900 Hz at {atAlice:F1} dB ({aliceHears.ReceivedRtpPackets} packets)");
        Assert.True(atBob >= 30, $"alice -> bob: {atBob:F1} dB.");
        Assert.True(atAlice >= 30, $"bob -> alice: {atAlice:F1} dB.");
        Assert.Equal(WebRtcPeerConnectionState.Connected, alice.Room.MediaState);
        Assert.Equal(WebRtcPeerConnectionState.Connected, bob.Room.MediaState);
        Assert.Equal(0, outcomes.Count("lost"));
    }

    /// <summary>One HPD client of the ICE-TCP server, with its events collected (as the main interop tests' participant).</summary>
    private sealed class TcpParticipant : IAsyncDisposable
    {
        private readonly Channel<LiveKitRoomEvent> events = Channel.CreateUnbounded<LiveKitRoomEvent>();
        private readonly List<LiveKitRoomEvent> seen = [];
        private Task pump = Task.CompletedTask;

        private TcpParticipant(string identity, EventCapture log)
        {
            Identity = identity;
            Log = log;
        }

        public string Identity { get; }

        public LiveKitRoomConnection Room { get; private set; } = null!;

        public EventCapture Log { get; }

        public static async Task<TcpParticipant> JoinAsync(LiveKitTcpServerFixture server, string room, string identity, IMeterFactory meters, ITestOutputHelper output)
        {
            var log = new EventCapture(line => output.WriteLine($"{identity} {line}"));
            var participant = new TcpParticipant(identity, log);

            // The LiveKit route runs ICE-TCP by default (LiveKitRoomOptions.IceTcp).
            var options = new LiveKitRoomOptions
            {
                Url = server.Url,
                Token = LiveKitServerFixture.Token(identity, room),
                PeerConnection = InteropParticipant.PeerOptions() with { LoggerFactory = log, MeterFactory = meters },
                SubscribeAudio = p => p.Kind == LiveKitParticipantKind.Standard,
                LoggerFactory = log
            };
            Assert.Equal(IceTcpPolicy.Enabled, options.IceTcp);
            participant.Room = await LiveKitRoomConnection.ConnectAsync(options);
            participant.pump = participant.PumpAsync();
            return participant;
        }

        public async Task<T> NextEventAsync<T>(Func<T, bool> match)
            where T : LiveKitRoomEvent
        {
            lock (seen)
            {
                int index = seen.FindIndex(e => e is T typed && match(typed));
                if (index >= 0)
                {
                    var found = (T)seen[index];
                    seen.RemoveAt(index);
                    return found;
                }
            }

            using var cts = new CancellationTokenSource(Timeout);
            while (true)
            {
                LiveKitRoomEvent next = await events.Reader.ReadAsync(cts.Token);
                if (next is T typed && match(typed))
                {
                    return typed;
                }

                lock (seen)
                {
                    seen.Add(next);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Room.DisposeAsync();
            await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (LiveKitRoomEvent next in Room.ReadEventsAsync())
                {
                    await events.Writer.WriteAsync(next);
                }
            }
            finally
            {
                events.Writer.TryComplete();
            }
        }
    }

    /// <summary>Meters only this test listens to.</summary>
    private sealed class ScopedMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
            lock (meters)
            {
                meters.Add(meter);
            }

            return meter;
        }

        public void Dispose()
        {
            lock (meters)
            {
                meters.ForEach(meter => meter.Dispose());
            }
        }
    }

    /// <summary>Counts <c>hpd.webrtc.ice_tcp.pairs</c> by outcome.</summary>
    private sealed class PairOutcomes : IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly Dictionary<string, long> counts = [];

        public PairOutcomes(IMeterFactory scope)
        {
            listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name == "hpd.webrtc.ice_tcp.pairs" && ReferenceEquals(instrument.Meter.Scope, scope))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == "outcome")
                    {
                        lock (counts)
                        {
                            counts[(string)tag.Value!] = counts.GetValueOrDefault((string)tag.Value!) + value;
                        }
                    }
                }
            });
            listener.Start();
        }

        public long Count(string outcome)
        {
            lock (counts)
            {
                return counts.GetValueOrDefault(outcome);
            }
        }

        public void Dispose() => listener.Dispose();
    }
}
