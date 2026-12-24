#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>A thread-safe resolver for stack tests: IP literals resolve to themselves; names to configured targets.</summary>
internal sealed class LoopResolver : ISipResolver
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<SipTarget>> names = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<(SipTarget Target, TimeSpan? RetryAfter)> Failures { get; } = new();

    public void Add(string host, params SipTarget[] targets) => names[host] = targets;

    public ValueTask<IReadOnlyList<SipTarget>> ResolveAsync(SipUri target, SipResolveRequest request, CancellationToken cancellationToken)
    {
        string host = target.MaddrParameter ?? target.Host;
        if (names.TryGetValue(host, out IReadOnlyList<SipTarget>? configured))
        {
            return ValueTask.FromResult(configured);
        }

        if (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address))
        {
            SipTransportProtocol protocol = target.Transport?.ToLowerInvariant() switch
            {
                "tcp" => SipTransportProtocol.Tcp,
                "tls" => SipTransportProtocol.Tls,
                _ => request.Secure ? SipTransportProtocol.Tls : SipTransportProtocol.Udp
            };
            if (request.Available is { Count: > 0 } available && !available.Contains(protocol))
            {
                protocol = available[0];
            }

            return ValueTask.FromResult<IReadOnlyList<SipTarget>>([new SipTarget(protocol, new IPEndPoint(address, target.Port ?? 5060), null, host)]);
        }

        return ValueTask.FromException<IReadOnlyList<SipTarget>>(new SipResolutionException(SipResolutionFailure.NotFound, host, "Not in the test table."));
    }

    public void ReportFailure(SipTarget target, TimeSpan? retryAfter) => Failures.Enqueue((target, retryAfter));
}

/// <summary>A message a <see cref="LoopPeer"/> received.</summary>
internal sealed record PeerMessage(string Text, SipTransportSource Source)
{
    public SipMessage Message => SipMessageParser.Parse(Encoding.UTF8.GetBytes(Text), Source.IsReliable ? SipParseMode.Stream : SipParseMode.Datagram).Message!;

    public SipRequest Request => (SipRequest)Message;

    public SipResponse Response => (SipResponse)Message;

    public bool IsRequest => !Text.StartsWith("SIP/2.0 ", StringComparison.Ordinal);

    public string StartLine => Text[..Text.IndexOf('\r')];

    public string Method => IsRequest ? StartLine[..StartLine.IndexOf(' ')] : "";

    public int Status => IsRequest ? 0 : int.Parse(StartLine.AsSpan(8, 3), System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// A scripted SIP peer on the loop network (no transaction layer): records what it receives, thread-safely, and answers
/// with a reply function. Registrars, proxies, and misbehaving peers are scripted with it.
/// </summary>
internal sealed class LoopPeer : ISipTransportSink
{
    private readonly ConcurrentQueue<PeerMessage> received = new();
    private readonly SemaphoreSlim arrivals = new(0);

    public LoopPeer(SipLoopNetwork network, IPEndPoint endPoint, params SipTransportProtocol[] protocols)
    {
        EndPoint = endPoint;
        Transport = network.CreateTransport(endPoint, protocols.Length == 0 ? [SipTransportProtocol.Udp, SipTransportProtocol.Tcp] : protocols);
        Transport.Start(this);
    }

    public IPEndPoint EndPoint { get; }

    public SipLoopTransport Transport { get; }

    /// <summary>Gets or sets the reply: given what arrived, the messages to send back to its source.</summary>
    public Func<PeerMessage, IEnumerable<string>>? Reply { get; set; }

    public IReadOnlyList<PeerMessage> Received => [.. received];

    /// <summary>
    /// The requests of a method, each once: a machine that stalls past T1 has its request sent again, byte for byte
    /// (RFC 3261 section 17.1.1.2). <see cref="Received"/> has every datagram.
    /// </summary>
    public IEnumerable<PeerMessage> Requests(string method) =>
        Received.Where(m => m.IsRequest && m.Method == method).DistinctBy(static m => m.Text);

    public IEnumerable<PeerMessage> Responses => Received.Where(m => !m.IsRequest);

    public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        var item = new PeerMessage(Encoding.UTF8.GetString(message), source);
        received.Enqueue(item);
        arrivals.Release();
        if (Reply?.Invoke(item) is { } replies)
        {
            foreach (string reply in replies)
            {
                Send(source, reply);
            }
        }
    }

    public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
    }

    public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
    }

    public void Send(SipTransportSource to, string text) =>
        Transport.SendToSourceAsync(to, Encoding.UTF8.GetBytes(text), default).AsTask().GetAwaiter().GetResult();

    public void Send(IPEndPoint to, string text, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        Transport.SendAsync(new SipSendTarget(protocol, to), Encoding.UTF8.GetBytes(text), default).AsTask().GetAwaiter().GetResult();

    public void Send(IPEndPoint to, byte[] bytes, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        Transport.SendAsync(new SipSendTarget(protocol, to), bytes, default).AsTask().GetAwaiter().GetResult();

    /// <summary>Builds a response to a received request (status, To tag, extra header lines, optional replacement of the top Via).</summary>
    public static string Respond(SipRequest request, int status, string? toTag = "peer1", params string[] extraHeaders)
    {
        SipResponse response = SipResponse.Create(request, status);
        if (toTag is not null && request.To.Tag is null && status > 100)
        {
            response.Headers.Set("To", request.Headers.Get("To") + ";tag=" + toTag);
        }

        foreach (string header in extraHeaders)
        {
            int colon = header.IndexOf(':');
            response.Headers.Add(header[..colon], header[(colon + 1)..].Trim());
        }

        return Encoding.UTF8.GetString(SipMessageWriter.ToArray(response));
    }

    /// <summary>Waits until a received message satisfies <paramref name="predicate"/> and returns it.</summary>
    public async Task<PeerMessage> WaitForAsync(Func<PeerMessage, bool> predicate, int timeoutMilliseconds = 10_000, [CallerArgumentExpression(nameof(predicate))] string? what = null)
    {
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        while (true)
        {
            if (Received.FirstOrDefault(predicate) is { } found)
            {
                return found;
            }

            try
            {
                await arrivals.WaitAsync(50, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"The peer did not receive: {what}. Received:\n{string.Join("\n---\n", Received.Select(m => m.StartLine))}");
            }
        }
    }

    /// <summary>Waits until <paramref name="count"/> received messages satisfy <paramref name="predicate"/>.</summary>
    public async Task<IReadOnlyList<PeerMessage>> WaitForCountAsync(Func<PeerMessage, bool> predicate, int count, int timeoutMilliseconds = 10_000)
    {
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        while (true)
        {
            PeerMessage[] found = Received.Where(predicate).ToArray();
            if (found.Length >= count)
            {
                return found;
            }

            try
            {
                await arrivals.WaitAsync(50, timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Expected {count} messages, got {found.Length}. Received:\n{string.Join("\n", Received.Select(m => m.StartLine))}");
            }
        }
    }
}

/// <summary>
/// A stack over the loop network with a scripted peer: the stack at 192.0.2.1:5060 (UDP and TCP), the peer at
/// 192.0.2.10:5060. With the system clock every loop delivery is immediate; with a <see cref="ConcurrentManualTime"/>
/// the test pumps deliveries and advances time.
/// </summary>
internal sealed class StackHarness : IAsyncDisposable
{
    public static readonly IPEndPoint StackEndPoint = new(IPAddress.Parse("192.0.2.1"), 5060);
    public static readonly IPEndPoint PeerEndPoint = new(IPAddress.Parse("192.0.2.10"), 5060);

    private StackHarness(TimeProvider time, SipLoopNetwork network, SipLoopTransport transport, LoopResolver resolver, SipStack stack, LoopPeer peer)
    {
        Time = time;
        Network = network;
        StackTransport = transport;
        Resolver = resolver;
        Stack = stack;
        Peer = peer;
    }

    public TimeProvider Time { get; }

    public ConcurrentManualTime? Clock => Time as ConcurrentManualTime;

    public SipLoopNetwork Network { get; }

    public SipLoopTransport StackTransport { get; }

    public LoopResolver Resolver { get; }

    public SipStack Stack { get; }

    public LoopPeer Peer { get; }

    public static StackHarness Create(Func<SipStackOptions, SipStackOptions>? configure = null, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var network = new SipLoopNetwork(time);
        SipLoopTransport transport = network.CreateTransport(StackEndPoint, SipTransportProtocol.Udp, SipTransportProtocol.Tcp);
        var resolver = new LoopResolver();
        var options = new SipStackOptions
        {
            Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = StackEndPoint }],
            TimeProvider = time,
            UserAgent = "HPD-Test"
        };
        options = configure?.Invoke(options) ?? options;
        SipStack stack = SipStack.Start(options, transport, resolver);
        var peer = new LoopPeer(network, PeerEndPoint);
        return new StackHarness(time, network, transport, resolver, stack, peer);
    }

    /// <summary>Sends a raw request text (CRLF normalized) from the peer to the stack over UDP.</summary>
    public void SendToStack(string text, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        Peer.Send(StackEndPoint, Crlf(text), protocol);

    /// <summary>Pumps loop deliveries (manual clock only) until <paramref name="condition"/> holds.</summary>
    public async Task PumpUntilAsync(Func<bool> condition, int timeoutMilliseconds = 10_000, [CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }

            Clock?.Advance(TimeSpan.Zero);
            await Task.Delay(2);
        }
    }

    /// <summary>Advances the manual clock in steps, pumping deliveries between them.</summary>
    public async Task AdvanceAsync(TimeSpan total, TimeSpan? step = null)
    {
        ConcurrentManualTime clock = Clock ?? throw new InvalidOperationException("The harness runs on the system clock.");
        TimeSpan by = step ?? TimeSpan.FromMilliseconds(100);
        TimeSpan moved = TimeSpan.Zero;
        while (moved < total)
        {
            TimeSpan next = total - moved < by ? total - moved : by;
            clock.Advance(next);
            moved += next;
            await Task.Delay(1);
            clock.Advance(TimeSpan.Zero);
        }
    }

    public static byte[] Crlf(string text) =>
        Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));

    /// <summary>A request from the peer to the stack, with the given method, extra header lines, and body.</summary>
    public static string Request(string method, string requestUri = "sip:ua@192.0.2.1", string? toTag = null, string callId = "call-1", uint cseq = 1, string extraHeaders = "", string body = "", string? contentType = null)
    {
        string branch = "z9hG4bK" + Guid.NewGuid().ToString("N")[..16];
        string to = toTag is null ? "<sip:ua@192.0.2.1>" : $"<sip:ua@192.0.2.1>;tag={toTag}";
        var builder = new StringBuilder();
        builder.Append($"{method} {requestUri} SIP/2.0\n");
        builder.Append($"Via: SIP/2.0/UDP 192.0.2.10:5060;branch={branch};rport\n");
        builder.Append("Max-Forwards: 70\n");
        builder.Append("From: <sip:peer@192.0.2.10>;tag=peer-tag\n");
        builder.Append($"To: {to}\n");
        builder.Append($"Call-ID: {callId}\n");
        builder.Append($"CSeq: {cseq} {method}\n");
        builder.Append("Contact: <sip:peer@192.0.2.10:5060>\n");
        foreach (string line in extraHeaders.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            builder.Append(line.TrimEnd('\r')).Append('\n');
        }

        if (contentType is not null)
        {
            builder.Append($"Content-Type: {contentType}\n");
        }

        builder.Append($"Content-Length: {Encoding.UTF8.GetByteCount(body.Replace("\n", "\r\n", StringComparison.Ordinal))}\n\n");
        builder.Append(body);
        return builder.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Clock is { } clock)
        {
            Task dispose = Stack.DisposeAsync().AsTask();
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (!dispose.IsCompleted && DateTime.UtcNow < deadline)
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(2);
            }

            await dispose.WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            // Bounded so a stuck disposal fails the test instead of hanging the run.
            await Stack.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
}

/// <summary>Waiting helpers for tests on the system clock.</summary>
internal static class UaWait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMilliseconds = 10_000, [CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}");
            }

            await Task.Delay(5);
        }
    }

    public static async Task<T> WithTimeout<T>(this Task<T> task, int milliseconds = 10_000) => await task.WaitAsync(TimeSpan.FromMilliseconds(milliseconds));

    public static async Task WithTimeout(this Task task, int milliseconds = 10_000) => await task.WaitAsync(TimeSpan.FromMilliseconds(milliseconds));

    public static Task WithTimeout(this ValueTask task, int milliseconds = 10_000) => task.AsTask().WithTimeout(milliseconds);

    public static Task<T> WithTimeout<T>(this ValueTask<T> task, int milliseconds = 10_000) => task.AsTask().WithTimeout(milliseconds);
}
