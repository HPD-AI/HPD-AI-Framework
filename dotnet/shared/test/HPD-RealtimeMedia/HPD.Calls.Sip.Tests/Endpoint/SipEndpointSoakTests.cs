#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Calls.Sip.Tests.Calls;
using HPD.Media.Sip;
using HPD.Media.Transport;
using Xunit.Abstractions;
using static HPD.Calls.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Calls.Sip.Tests.Endpoint;

[CollectionDefinition("EndpointSoak", DisableParallelization = true)]
public sealed class EndpointSoakCollection;

/// <summary>
/// Design 12.2, the endpoint soak: calls through two endpoints whose SIP signaling crosses lossy UDP links in both directions,
/// with every call ending one of six ways (caller hangs up, callee hangs up, ring then answer, ring then reject, caller cancels
/// while ringing, refused by the decision). Every call must end, and afterwards nothing may be left: no endpoint calls, host
/// entries, trunk slots, SIP sessions or dialogs, or RTP sockets in the media port range. The size, concurrency, and loss come
/// from <c>HPD_SIP_SOAK_CALLS</c> (1000), <c>HPD_SIP_SOAK_CONCURRENCY</c> (40), and <c>HPD_SIP_SOAK_LOSS</c> (0.05).
/// </summary>
[Collection("EndpointSoak")]
public sealed class SipEndpointSoakTests(ITestOutputHelper output)
{
    // Below every platform's ephemeral ports (Linux hands out 32768 and up), so a port still bound here is one of ours.
    private static readonly UdpPortRange MediaPorts = new(29000, 30999);
    private static readonly ConcurrentQueue<(SoakMode Mode, TimeSpan Ended, TimeSpan Closed)> Durations = new();

    [Fact]
    public async Task Soak_EveryCallEnds_NothingLeaks()
    {
        int total = Setting("HPD_SIP_SOAK_CALLS", 1000);
        int concurrency = Setting("HPD_SIP_SOAK_CONCURRENCY", 40);
        double loss = double.Parse(Environment.GetEnvironmentVariable("HPD_SIP_SOAK_LOSS") ?? "0.05", CultureInfo.InvariantCulture);
        var clock = Stopwatch.StartNew();

        // Signaling to each endpoint goes through its own lossy link: the endpoint advertises the link's address in Via and
        // Contact, so every request and response toward it crosses the link.
        await using var toCallee = new LossyLink(loss, seed: 7);
        await using var toCaller = new LossyLink(loss, seed: 11);
        SipCallOptions media = SipMediaDefaults with { Ports = MediaPorts };
        await using EndpointNode callee = await EndpointNode.StartAsync("soak-callee", configure: o => o with
        {
            Listeners = [Advertised(toCallee)],
            Calls = media,
            Trunks = [LoopbackInbound()],
            RingingTimeout = TimeSpan.FromSeconds(20),
            Stack = SoakStack(o.Stack!),
            IncomingCall = (incoming, _) => ValueTask.FromResult(Mode(incoming.CalledNumber!) switch
            {
                SoakMode.RingThenAnswer or SoakMode.RingThenReject or SoakMode.CallerCancels => SipCallDecision.Ring,
                SoakMode.Refused => SipCallDecision.Reject(486),
                _ => SipCallDecision.Answer
            })
        }, handlerStart: CallHandlerStart.Admitted);
        toCallee.Server = new IPEndPoint(IPAddress.Loopback, callee.Port);
        callee.OnCall = (call, token) => CalleeAsync((SipCall)call, token);

        await using EndpointNode caller = await EndpointNode.StartAsync("soak-caller", configure: o => o with
        {
            Listeners = [Advertised(toCaller)],
            Calls = media,
            Stack = SoakStack(o.Stack!),
            Trunks = [new SipTrunk { Name = "callee", Outbound = new SipOutboundTrunk { Address = "127.0.0.1:" + toCallee.Port.ToString(CultureInfo.InvariantCulture), Numbers = ["+15551110000"] } }]
        });
        toCaller.Server = new IPEndPoint(IPAddress.Loopback, caller.Port);

        var outcomes = new ConcurrentDictionary<string, int>();
        var unfinished = new ConcurrentBag<string>();
        using var gate = new SemaphoreSlim(concurrency);
        var calls = new List<Task>(total);
        for (int i = 0; i < total; i++)
        {
            await gate.WaitAsync();
            int index = i;
            calls.Add(Task.Run(async () =>
            {
                try
                {
                    string outcome = await RunCallAsync(caller, index);
                    outcomes.AddOrUpdate(outcome, 1, static (_, count) => count + 1);
                }
                catch (Exception exception)
                {
                    unfinished.Add($"call {index}: {exception.GetType().Name}: {exception.Message}");
                }
                finally
                {
                    gate.Release();
                }
            }));
        }

        await Task.WhenAll(calls);
        output.WriteLine($"{total} calls in {clock.Elapsed.TotalSeconds:F1} s, loss {loss:P0} (dropped {toCallee.Dropped} + {toCaller.Dropped} datagrams)");
        foreach (KeyValuePair<string, int> outcome in outcomes.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            output.WriteLine($"  {outcome.Key}: {outcome.Value}");
        }

        foreach (var group in Durations.GroupBy(entry => entry.Mode))
        {
            output.WriteLine($"  {group.Key}: end avg {group.Average(e => e.Ended.TotalMilliseconds):F0} ms max {group.Max(e => e.Ended.TotalMilliseconds):F0}; closed avg {group.Average(e => e.Closed.TotalMilliseconds):F0} max {group.Max(e => e.Closed.TotalMilliseconds):F0}");
        }

        Assert.True(unfinished.IsEmpty, string.Join(Environment.NewLine, unfinished.Take(20)));
        Assert.Equal(total, outcomes.Values.Sum());

        // Nothing left: endpoint calls, host entries, trunk slots, sessions and dialogs, RTP sockets.
        await DrainedAsync(caller);
        await DrainedAsync(callee);
        Assert.All(caller.Endpoint.Trunks.Concat(callee.Endpoint.Trunks), trunk => Assert.Equal(0, trunk.ActiveCalls));
        await CallKit.EventuallyAsync(
            () => caller.Endpoint.Stack.Statistics.SessionsActive == 0 && callee.Endpoint.Stack.Statistics.SessionsActive == 0,
            "no SIP session is left");
        await CallKit.EventuallyAsync(
            () => caller.Endpoint.Stack.Statistics.DialogsActive == 0 && callee.Endpoint.Stack.Statistics.DialogsActive == 0,
            "no SIP dialog is left",
            TimeSpan.FromSeconds(40));
        List<int> busy = BusyPorts(MediaPorts);
        Assert.True(busy.Count == 0, $"RTP ports still bound: {string.Join(", ", busy.Take(20))}");
        output.WriteLine($"drained after {clock.Elapsed.TotalSeconds:F1} s");
    }

    private static async Task<string> RunCallAsync(EndpointNode caller, int index)
    {
        SoakMode mode = (SoakMode)(index % 6);
        var started = Stopwatch.StartNew();
        string number = "+1555200" + index.ToString("D4", CultureInfo.InvariantCulture) + ((int)mode).ToString(CultureInfo.InvariantCulture);
        SipCall call;
        while (true)
        {
            try
            {
                call = await caller.Endpoint.PlaceCallAsync(new SipDialRequest { To = number, RingingTimeout = TimeSpan.FromSeconds(20) });
                break;
            }
            catch (CallException exception) when (exception.Reason == CallFailure.Busy)
            {
                // No free RTP pair this instant: try again shortly.
                await Task.Delay(20);
            }
        }

        if (mode == SoakMode.CallerCancels)
        {
            // A lost 180 is not repeated for a while (the stack refreshes it every 150 s): hang up after 1 s regardless.
            using var ringing = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await foreach (SipCallProgress progress in call.ReadProgressAsync(ringing.Token))
                {
                    if (progress == SipCallProgress.Ringing)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }

            await call.HangUpAsync();
        }
        else
        {
            try
            {
                await call.WaitForConnectedAsync().WaitAsync(TimeSpan.FromSeconds(30));
                if (mode is SoakMode.CallerHangsUp or SoakMode.RingThenAnswer)
                {
                    await Task.Delay(Random.Shared.Next(20, 120));
                    await call.HangUpAsync();
                }
            }
            catch (CallException)
            {
            }
        }

        // Every call ends: the callee's hang-up, a refusal, or this side's.
        await call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(45));
        TimeSpan ended = started.Elapsed;
        await call.HangUpAsync();
        Durations.Enqueue((mode, ended, started.Elapsed));
        return mode + " -> " + (call.Failure?.ToString() ?? call.End?.ToString());
    }

    private static async Task CalleeAsync(SipCall call, CancellationToken token)
    {
        SoakMode mode = Mode(call.Info.CalledNumber!);
        switch (mode)
        {
            case SoakMode.CalleeHangsUp:
                await call.WaitForConnectedAsync(token);
                await Task.Delay(Random.Shared.Next(20, 120), token);
                return;
            case SoakMode.RingThenAnswer:
                await Task.Delay(Random.Shared.Next(10, 60), token);
                await call.AnswerAsync(token);
                break;
            case SoakMode.RingThenReject:
                await Task.Delay(Random.Shared.Next(10, 60), token);
                await call.RejectAsync(486, cancellationToken: token);
                break;
        }

        await Task.Delay(Timeout.Infinite, token);
    }

    private static SoakMode Mode(PhoneNumber called)
    {
        string text = called.ToString();
        return (SoakMode)(text[^1] - '0');
    }

    private static SipListenerOptions Advertised(LossyLink link) => new()
    {
        Protocol = SipTransportProtocol.Udp,
        EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        PublicHost = "127.0.0.1",
        PublicPort = link.Port
    };

    private static SipStackOptions SoakStack(SipStackOptions stack) => stack with
    {
        Trace = null,
        Limits = new SipLimits { NewRequestsPerSecondPerSource = 100_000, NewRequestBurstPerSource = 100_000, StatelessErrorsPerSecondPerSource = 100_000 }
    };

    private static List<int> BusyPorts(UdpPortRange range)
    {
        var busy = new List<int>();
        for (int port = range.First; port <= range.Last; port++)
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            }
            catch (SocketException)
            {
                busy.Add(port);
            }
        }

        return busy;
    }

    private static int Setting(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0 ? value : fallback;

    private enum SoakMode
    {
        CallerHangsUp = 0,
        CalleeHangsUp = 1,
        RingThenAnswer = 2,
        RingThenReject = 3,
        CallerCancels = 4,
        Refused = 5
    }
}

/// <summary>
/// A UDP link in front of one SIP endpoint that drops a fraction of the datagrams in both directions: peers send to
/// <see cref="Port"/>, the link forwards to <see cref="Server"/> from its own socket, and forwards the server's datagrams back
/// to the peer that last sent to it.
/// </summary>
internal sealed class LossyLink : IAsyncDisposable
{
    private readonly Socket socket;
    private readonly double loss;
    private readonly Random random;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task loop;
    private IPEndPoint? peer;
    private int dropped;

    public LossyLink(double loss, int seed)
    {
        this.loss = loss;
        random = new Random(seed);
        socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        loop = Task.Run(RunAsync);
    }

    public int Port { get; }

    /// <summary>Gets or sets the endpoint the link forwards to; datagrams arriving before it is set are dropped.</summary>
    public IPEndPoint? Server { get; set; }

    public int Dropped => Volatile.Read(ref dropped);

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        socket.Dispose();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
        }

        stopping.Dispose();
    }

    private async Task RunAsync()
    {
        byte[] buffer = new byte[65535];
        while (!stopping.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stopping.Token);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }

            var source = (IPEndPoint)received.RemoteEndPoint;
            IPEndPoint? server = Server;
            IPEndPoint? destination;
            if (server is not null && source.Equals(server))
            {
                destination = peer;
            }
            else
            {
                peer = source;
                destination = server;
            }

            bool drop;
            lock (random)
            {
                drop = random.NextDouble() < loss;
            }

            if (destination is null || drop)
            {
                Interlocked.Increment(ref dropped);
                continue;
            }

            try
            {
                await socket.SendToAsync(buffer.AsMemory(0, received.ReceivedBytes), SocketFlags.None, destination);
            }
            catch (SocketException)
            {
            }
        }
    }
}
