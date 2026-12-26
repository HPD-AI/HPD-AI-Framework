#nullable enable

using System.Net;
using System.Threading.Channels;
using HPD.Media.RtpTransport;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>One HPD client in a room of the real server, with its events collected for the test to wait on.</summary>
internal sealed class InteropParticipant : IAsyncDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public static readonly RtpCodecCapability[] OpusOnly =
    [
        new()
        {
            Kind = RtpMediaKind.Audio,
            MimeType = "audio/opus",
            ClockRate = 48000,
            Channels = 2,
            PayloadType = 111,
            SdpFmtpLine = "minptime=10;useinbandfec=1",

            // A codec offers generic NACK only when it lists it (WebRtcPeerConnectionOptions.Codecs): without it the offer has no
            // a=rtcp-fb line, the server can only answer what was offered, so neither side's buffer creates a NACK queue (livekit
            // pkg/sfu/buffer: the queue exists only for a negotiated nack) and no NACK flows in either direction.
            RtcpFeedback = [RtpRtcpFeedback.Nack]
        }
    ];

    private readonly Channel<LiveKitRoomEvent> events = Channel.CreateUnbounded<LiveKitRoomEvent>();
    private readonly List<LiveKitRoomEvent> seen = [];
    private Task pump = Task.CompletedTask;

    private InteropParticipant(string identity, EventCapture log)
    {
        Identity = identity;
        Log = log;
    }

    public string Identity { get; }

    public LiveKitRoomConnection Room { get; private set; } = null!;

    public EventCapture Log { get; }

    public static Task<InteropParticipant> JoinAsync(
        LiveKitServerFixture server,
        string room,
        string identity,
        ITestOutputHelper output,
        Func<LiveKitRoomOptions, LiveKitRoomOptions>? configure = null) =>
        JoinAsync(server.Url, room, identity, output, configure);

    /// <summary>Joins the server at <paramref name="url"/> (the development keys of every fixture).</summary>
    public static async Task<InteropParticipant> JoinAsync(
        Uri url,
        string room,
        string identity,
        ITestOutputHelper output,
        Func<LiveKitRoomOptions, LiveKitRoomOptions>? configure = null)
    {
        var log = new EventCapture(line => output.WriteLine($"{identity} {line}"));
        var participant = new InteropParticipant(identity, log);
        LiveKitRoomOptions options = new()
        {
            Url = url,
            Token = LiveKitServerFixture.Token(identity, room),
            PeerConnection = PeerOptions() with { LoggerFactory = log },
            Subscriptions = new() { Audio = new() { Participants = p => p.Kind == LiveKitParticipantKind.Standard } },
            LoggerFactory = log
        };
        participant.Room = await LiveKitRoomConnection.ConnectAsync(configure?.Invoke(options) ?? options);
        participant.pump = participant.PumpAsync();
        return participant;
    }

    public static WebRtcPeerConnectionOptions PeerOptions() => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Srtp = new SrtpProvider(),
        FormatRules = AudioSdpFormatRules.Default,
        Codecs = new RtpCodecCapabilities { Audio = OpusOnly },
        BindAddress = IPAddress.Loopback
    };

    /// <summary>Waits for the next event of type <typeparamref name="T"/> that matches; others are kept in order.</summary>
    public async Task<T> NextEventAsync<T>(Func<T, bool>? match = null, TimeSpan? timeout = null)
        where T : LiveKitRoomEvent
    {
        lock (seen)
        {
            int index = seen.FindIndex(e => e is T typed && (match is null || match(typed)));
            if (index >= 0)
            {
                var found = (T)seen[index];
                seen.RemoveAt(index);
                return found;
            }
        }

        using var cts = new CancellationTokenSource(timeout ?? Timeout);
        try
        {
            while (true)
            {
                LiveKitRoomEvent next = await events.Reader.ReadAsync(cts.Token);
                if (next is T typed && (match is null || match(typed)))
                {
                    return typed;
                }

                lock (seen)
                {
                    seen.Add(next);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ChannelClosedException)
        {
            string names;
            lock (seen)
            {
                names = string.Join(", ", seen.Select(e => e.GetType().Name));
            }

            throw new TimeoutException($"{Identity}: no {typeof(T).Name} arrived; seen: {names}.");
        }
    }

    /// <summary>Returns true when an event of type <typeparamref name="T"/> that matches arrives within <paramref name="within"/>.</summary>
    public async Task<bool> ArrivesAsync<T>(Func<T, bool> match, TimeSpan within)
        where T : LiveKitRoomEvent
    {
        try
        {
            await NextEventAsync(match, within);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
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

    private sealed class SrtpProvider : IWebRtcPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
            new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
    }
}
