#nullable enable

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia;

/// <summary>
/// The SIP call block of the AOT smoke app: three <see cref="SipEndpoint"/>s on loopback UDP, each with its own
/// <see cref="AudioCallHost"/>. The caller places a call through an outbound trunk to the callee (an outbound call on one
/// side, an inbound call on the other) and audio frames cross both ways; the caller holds and resumes; the callee blind
/// transfers the caller to a third endpoint (REFER, accepted, a new call, NOTIFY) and both original calls end transferred;
/// and a call the callee refuses with 486 fails with <see cref="AudioCallFailure.RemoteBusy"/>.
/// </summary>
internal static class SipCallSmoke
{
    private const string CalledNumber = "+15550001000";
    private const string BusyNumber = "+15550004860";
    private const string CallerNumber = "+15550002000";

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = timeout.Token;

        SipAudioCallOptions calls = RealtimeMediaDefaults.Sip with
        {
            BindAddress = IPAddress.Loopback,
            RtcpInterval = TimeSpan.FromMilliseconds(500)
        };
        var loopback = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("127.0.0.0/8")] };

        await using var callee = new Node("callee");
        await using var caller = new Node("caller");
        await using var target = new Node("target");

        await target.StartAsync(Options(calls) with { Trunks = [new SipTrunk { Name = "loopback", Inbound = loopback }] }, token);
        await callee.StartAsync(Options(calls) with
        {
            Trunks = [new SipTrunk { Name = "loopback", Inbound = loopback with { Numbers = [CalledNumber, BusyNumber] } }],
            IncomingCall = (incoming, _) => ValueTask.FromResult(
                incoming.CalledNumber?.Matches(SipPhoneNumber.Parse(BusyNumber)) == true ? SipCallDecision.Reject(486) : SipCallDecision.Answer)
        }, token);
        await caller.StartAsync(Options(calls) with
        {
            Trunks =
            [
                new SipTrunk
                {
                    Name = "callee",
                    Outbound = new SipOutboundTrunk
                    {
                        Address = "127.0.0.1:" + callee.Port.ToString(CultureInfo.InvariantCulture),
                        Transport = SipTransportProtocol.Udp,
                        Numbers = [CallerNumber],
                        MaxConcurrentCalls = 4
                    }
                }
            ],
            TransferRequested = (request, _) => ValueTask.FromResult(request.Target.User == "agent")
        }, token);

        // An outbound call through the trunk; the callee's handler sees it as an inbound call.
        SipAudioCall outgoing = await caller.Endpoint.PlaceCallAsync(new SipDialRequest { To = CalledNumber }, token);
        Require(outgoing.Direction == AudioCallDirection.Outbound, "The placed SIP call is not outbound.");
        SipAudioCall incoming = await callee.NextCallAsync(token);
        Require(incoming.Direction == AudioCallDirection.Inbound, "The answered SIP call is not inbound.");
        Require(ReferenceEquals(await caller.NextCallAsync(token), outgoing), "The caller's handler did not run the placed call.");
        await outgoing.WaitForConnectedAsync(token);
        await incoming.WaitForConnectedAsync(token);
        Require(incoming.Info.CalledNumber?.Matches(SipPhoneNumber.Parse(CalledNumber)) == true, "The callee did not see the called number.");
        Require(incoming.Info.CallerNumber?.Matches(SipPhoneNumber.Parse(CallerNumber)) == true, "The callee did not see the caller ID.");
        Require(incoming.Info.Trunk?.Name == "loopback" && outgoing.Info.Trunk?.Name == "callee", "The calls did not record their trunks.");
        Require(await CarriesToneAsync(outgoing, incoming, token), "The callee did not hear the caller.");
        Require(await CarriesToneAsync(incoming, outgoing, token), "The caller did not hear the callee.");
        Require(outgoing.Statistics.ReceivedPackets > 0 && incoming.Statistics.ReceivedPackets > 0, "The SIP calls counted no received packets.");

        // Hold and resume: re-INVITEs with sendonly, then sendrecv; the callee sees the peer's hold come and go.
        await outgoing.HoldAsync(token);
        Require(outgoing.IsOnHold, "The caller does not report its hold.");
        await WaitUntilAsync(() => incoming.IsRemoteHold, token, "the callee seeing the hold");
        await outgoing.ResumeAsync(token);
        Require(!outgoing.IsOnHold, "The caller still reports its hold.");
        await WaitUntilAsync(() => !incoming.IsRemoteHold, token, "the callee seeing the resume");
        Require(await CarriesToneAsync(outgoing, incoming, token), "Audio did not flow again after the resume.");

        // Blind transfer: the callee REFERs the caller to the target; the caller accepts and places a new call there.
        string agent = "sip:agent@127.0.0.1:" + target.Port.ToString(CultureInfo.InvariantCulture);
        SipTransferOutcome transfer = await incoming.TransferAsync(agent, cancellationToken: token);
        Require(transfer.Kind == SipTransferOutcomeKind.Succeeded && transfer.Transferred, $"The blind transfer did not succeed: {transfer.Kind} {transfer.StatusCode}.");
        SipAudioCall placed = await caller.NextCallAsync(token);
        Require(placed.Direction == AudioCallDirection.Outbound && ReferenceEquals(placed.Info.TransferredFrom, outgoing), "The transfer's new call is not the caller's outbound call from the original.");
        SipAudioCall reached = await target.NextCallAsync(token);
        Require(reached.Info.CalledUri.User == "agent", "The target was not called at the Refer-To address.");
        await placed.WaitForConnectedAsync(token);
        await reached.WaitForConnectedAsync(token);
        await incoming.WaitForEndAsync(token);
        await outgoing.WaitForEndAsync(token);
        Require(incoming.End == AudioCallEnd.Transferred && outgoing.End == AudioCallEnd.Transferred, $"The transferred calls ended {incoming.End} and {outgoing.End}.");
        Require(await CarriesToneAsync(placed, reached, token), "The transferred call carried no audio.");
        await placed.HangUpAsync(cancellationToken: token);
        await reached.WaitForEndAsync(token);
        Require(reached.End == AudioCallEnd.RemoteHungUp, $"The target's call ended {reached.End}, not RemoteHungUp.");

        // A busy outcome: the callee refuses the number with 486, so the call never reaches its handler.
        SipAudioCall busy = await caller.Endpoint.PlaceCallAsync(new SipDialRequest { To = BusyNumber }, token);
        try
        {
            await busy.WaitForConnectedAsync(token);
            throw new InvalidOperationException("A call refused with 486 connected.");
        }
        catch (AudioCallException exception) when (exception.Reason == AudioCallFailure.RemoteBusy)
        {
        }

        await busy.WaitForEndAsync(token);
        Require(busy.Failure == AudioCallFailure.RemoteBusy && busy.Termination?.StatusCode == 486, "The busy call did not record 486.");
        Require(caller.Endpoint.Trunks.Single().RefusedCalls == 0, "The trunk limiter refused a call.");
        Console.WriteLine("SIP call smoke: three endpoints on loopback; outbound and inbound call with audio both ways, hold and resume, blind transfer to a third endpoint, busy (486) outcome.");
    }

    private static SipEndpointOptions Options(SipAudioCallOptions calls) => new()
    {
        Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
        Calls = calls,
        Stack = new SipStackOptions { Listeners = [], UserAgent = "HPD-AotSmoke", Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100) } }
    };

    /// <summary>Plays a 440 Hz tone into <paramref name="from"/> until <paramref name="to"/> hears it, for at most 5 s.</summary>
    private static async Task<bool> CarriesToneAsync(AudioCall from, AudioCall to, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        Task sending = SendToneAsync(from.OutboundAudio!, stop.Token);
        try
        {
            while (true)
            {
                AudioReadResult read = await to.InboundAudio!.ReadAsync(stop.Token);
                if (!read.HasFrame)
                {
                    return false;
                }

                if (Rms(read.Frame) > 1000)
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            await stop.CancelAsync();
            await sending;
        }
    }

    private static async Task SendToneAsync(IAudioSink sink, CancellationToken cancellationToken)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            for (int frame = 0; await timer.WaitForNextTickAsync(cancellationToken); frame++)
            {
                byte[] pcm = new byte[samples * format.ChannelCount * 2];
                for (int i = 0; i < samples; i++)
                {
                    short value = (short)(Math.Sin(2 * Math.PI * 440 * ((frame * samples) + i) / format.SampleRate) * 10000);
                    for (int channel = 0; channel < format.ChannelCount; channel++)
                    {
                        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                    }
                }

                sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static double Rms(in AudioFrame frame)
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        int count = data.Length / 2;
        if (count == 0)
        {
            return 0;
        }

        double sum = 0;
        for (int i = 0; i < count; i++)
        {
            double sample = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]);
            sum += sample * sample;
        }

        return Math.Sqrt(sum / count);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what + ".");
            }

            await Task.Delay(10, cancellationToken);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("SIP call smoke: " + message);
        }
    }

    /// <summary>One endpoint with its own host; the host's handler records each call and holds it until it ends.</summary>
    private sealed class Node(string name) : IAsyncDisposable
    {
        private readonly Channel<SipAudioCall> handled = Channel.CreateUnbounded<SipAudioCall>();
        private AudioCallHost? host;

        public SipEndpoint Endpoint { get; private set; } = null!;

        public int Port => Endpoint.Stack.Listeners[0].BoundEndPoint.Port;

        public async Task StartAsync(SipEndpointOptions options, CancellationToken cancellationToken)
        {
            host = new AudioCallHost(async (call, token) =>
            {
                handled.Writer.TryWrite((SipAudioCall)call);
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException)
                {
                }
            });
            Endpoint = new SipEndpoint(host, options);
            await Endpoint.StartAsync(cancellationToken);
        }

        public async Task<SipAudioCall> NextCallAsync(CancellationToken cancellationToken)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                return await handled.Reader.ReadAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"SIP call smoke: no call reached the {name} handler.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Endpoint is not null)
            {
                await Endpoint.DisposeAsync();
            }

            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
    }
}
