#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace HPD.Media.Sip.Tests.Transport;

/// <summary>
/// A thread-safe manual clock for transport tests: real sockets create and re-arm timers from receive loops and the
/// thread pool while the test thread advances time. Callbacks run on the advancing thread, outside the lock, in due order.
/// </summary>
internal sealed class ConcurrentManualTime : TimeProvider
{
    private readonly object gate = new();
    private readonly List<Timer> timers = [];
    private long elapsedTicks;
    private DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return start + TimeSpan.FromTicks(elapsedTicks);
        }
    }

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return elapsedTicks;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public TimeSpan Elapsed => TimeSpan.FromTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Gets whether a timer is due at exactly <paramref name="elapsed"/>.</summary>
    public bool IsArmedAt(TimeSpan elapsed)
    {
        lock (gate)
        {
            return timers.Any(timer => timer.Due == elapsed.Ticks);
        }
    }

    /// <summary>Moves time forward, firing every timer that falls due on the way.</summary>
    public void Advance(TimeSpan by)
    {
        long target;
        lock (gate)
        {
            target = elapsedTicks + by.Ticks;
        }

        while (true)
        {
            Timer? next = null;
            lock (gate)
            {
                foreach (Timer timer in timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    elapsedTicks = target;
                    return;
                }

                elapsedTicks = Math.Max(elapsedTicks, next.Due!.Value);
                next.Due = next.Period > 0 ? next.Due + next.Period : null;
            }

            next.Fire();
        }
    }

    /// <summary>Advances in steps, letting real I/O complete between them.</summary>
    public async Task AdvanceInStepsAsync(TimeSpan total, TimeSpan step, int settleMilliseconds = 5)
    {
        TimeSpan moved = TimeSpan.Zero;
        while (moved < total)
        {
            TimeSpan by = total - moved < step ? total - moved : step;
            Advance(by);
            moved += by;
            await Task.Delay(settleMilliseconds);
        }
    }

    private sealed class Timer(ConcurrentManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }

        public long Period { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (!owner.timers.Contains(this))
                {
                    return false;
                }

                Period = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero ? 0 : period.Ticks;
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.elapsedTicks + Math.Max(0, dueTime.Ticks);
                return true;
            }
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner.gate)
            {
                Due = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A sink that records everything the transport delivers.</summary>
internal sealed class RecordingSink : ISipTransportSink
{
    private readonly ConcurrentQueue<Received> messages = new();
    private readonly SemaphoreSlim messageSignal = new(0);
    private readonly ConcurrentQueue<FramingFailure> framingErrors = new();
    private readonly SemaphoreSlim framingSignal = new(0);
    private readonly ConcurrentQueue<Closed> closed = new();
    private readonly SemaphoreSlim closedSignal = new(0);

    /// <summary>Gets or sets an action run during <see cref="OnMessage"/> (for replies on the receive path).</summary>
    public Action<string, SipTransportSource>? OnMessageAction { get; set; }

    /// <summary>Gets or sets an action run during <see cref="OnFramingError"/>.</summary>
    public Action<SipFramingError, string, SipTransportSource>? OnFramingAction { get; set; }

    public IReadOnlyCollection<Received> Messages => messages;

    public IReadOnlyCollection<Closed> ClosedConnections => closed;

    public void OnMessage(ReadOnlySpan<byte> message, in SipTransportSource source)
    {
        string text = Encoding.UTF8.GetString(message);
        OnMessageAction?.Invoke(text, source);
        messages.Enqueue(new Received(text, source));
        messageSignal.Release();
    }

    public void OnFramingError(SipFramingError error, ReadOnlySpan<byte> head, in SipTransportSource source)
    {
        string text = Encoding.UTF8.GetString(head);
        OnFramingAction?.Invoke(error, text, source);
        framingErrors.Enqueue(new FramingFailure(error, text, source));
        framingSignal.Release();
    }

    public void OnConnectionClosed(SipStreamConnection connection, SipConnectionCloseReason reason, Exception? error)
    {
        closed.Enqueue(new Closed(connection, reason, error));
        closedSignal.Release();
    }

    public async Task<Received> NextMessageAsync(int timeoutMilliseconds = 5000)
    {
        if (!await messageSignal.WaitAsync(timeoutMilliseconds))
        {
            throw new TimeoutException("No SIP message arrived.");
        }

        Received? result = null;
        // The queue may hold earlier messages already consumed by count; take in arrival order.
        lock (consumedGate)
        {
            result = messages.ElementAt(consumedMessages++);
        }

        return result;
    }

    public async Task<FramingFailure> NextFramingErrorAsync(int timeoutMilliseconds = 5000)
    {
        if (!await framingSignal.WaitAsync(timeoutMilliseconds))
        {
            throw new TimeoutException("No framing error arrived.");
        }

        lock (consumedGate)
        {
            return framingErrors.ElementAt(consumedFraming++);
        }
    }

    public async Task<Closed> NextClosedAsync(int timeoutMilliseconds = 5000)
    {
        if (!await closedSignal.WaitAsync(timeoutMilliseconds))
        {
            throw new TimeoutException("No connection closed.");
        }

        lock (consumedGate)
        {
            return closed.ElementAt(consumedClosed++);
        }
    }

    public async Task<bool> NoMessageWithinAsync(int milliseconds)
    {
        if (await messageSignal.WaitAsync(milliseconds))
        {
            messageSignal.Release();
            return false;
        }

        return true;
    }

    private readonly object consumedGate = new();
    private int consumedMessages;
    private int consumedFraming;
    private int consumedClosed;

    internal sealed record Received(string Text, SipTransportSource Source);

    internal sealed record FramingFailure(SipFramingError Error, string Head, SipTransportSource Source);

    internal sealed record Closed(SipStreamConnection Connection, SipConnectionCloseReason Reason, Exception? Error);
}

/// <summary>Test certificates generated at run time with <see cref="CertificateRequest"/>.</summary>
internal static class TestCertificates
{
    private static readonly Lazy<X509Certificate2> LazyAuthority = new(() => CreateAuthority("HPD SIP Test CA"));

    public static X509Certificate2 Authority => LazyAuthority.Value;

    public static X509Certificate2 CreateAuthority(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return Reload(created);
    }

    /// <summary>Issues a leaf certificate signed by <paramref name="issuer"/> (the test CA by default).</summary>
    public static X509Certificate2 Issue(
        string commonName,
        IEnumerable<string>? dnsNames = null,
        IEnumerable<string>? uris = null,
        IEnumerable<IPAddress>? addresses = null,
        bool client = false,
        X509Certificate2? issuer = null)
    {
        issuer ??= Authority;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [client ? new Oid("1.3.6.1.5.5.7.3.2") : new Oid("1.3.6.1.5.5.7.3.1"), new Oid(client ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2")],
            false));
        bool any = false;
        var san = new SubjectAlternativeNameBuilder();
        foreach (string dns in dnsNames ?? [])
        {
            san.AddDnsName(dns);
            any = true;
        }

        foreach (string uri in uris ?? [])
        {
            san.AddUri(new Uri(uri));
            any = true;
        }

        foreach (IPAddress address in addresses ?? [])
        {
            san.AddIpAddress(address);
            any = true;
        }

        if (any)
        {
            request.CertificateExtensions.Add(san.Build());
        }

        byte[] serial = RandomNumberGenerator.GetBytes(12);
        serial[0] &= 0x7F;
        using X509Certificate2 signed = request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(29), serial);
        using X509Certificate2 withKey = signed.CopyWithPrivateKey(key);
        return Reload(withKey);
    }

    /// <summary>A chain policy trusting only the test CA.</summary>
    public static X509ChainPolicy TrustTestAuthority(X509Certificate2? authority = null)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(authority ?? Authority);
        return policy;
    }

    // SslStream on macOS and Windows needs a key it can use from a persisted or PFX-loaded certificate.
    private static X509Certificate2 Reload(X509Certificate2 certificate) =>
        X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
}

/// <summary>Helpers for building transports, messages, and raw peers.</summary>
internal static class TransportTest
{
    public static readonly IPEndPoint LoopbackAny = new(IPAddress.Loopback, 0);

    public static SipTransportOptions Options(params SipListenerOptions[] listeners) => new() { Listeners = listeners };

    public static SipListenerOptions Udp(IPAddress? address = null, int port = 0) =>
        new() { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(address ?? IPAddress.Loopback, port) };

    public static SipListenerOptions Tcp(IPAddress? address = null, int port = 0) =>
        new() { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(address ?? IPAddress.Loopback, port) };

    public static SipListenerOptions Tls(X509Certificate2 certificate, IPAddress? address = null, bool requireClientCertificate = false, X509ChainPolicy? chainPolicy = null) =>
        new()
        {
            Protocol = SipTransportProtocol.Tls,
            EndPoint = new IPEndPoint(address ?? IPAddress.Loopback, 0),
            Tls = new SipTlsServerOptions
            {
                Certificate = certificate,
                RequireClientCertificate = requireClientCertificate,
                ChainPolicy = chainPolicy
            }
        };

    /// <summary>A small request with a Content-Length body.</summary>
    public static string Request(string method = "OPTIONS", string body = "", string callId = "c1", int extraHeaderBytes = 0)
    {
        string padding = extraHeaderBytes > 0 ? $"X-Padding: {new string('p', extraHeaderBytes)}\r\n" : string.Empty;
        return $"{method} sip:bob@example.test SIP/2.0\r\n" +
            "Via: SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKabc;rport\r\n" +
            "Max-Forwards: 70\r\n" +
            "From: <sip:alice@example.test>;tag=1\r\n" +
            "To: <sip:bob@example.test>\r\n" +
            $"Call-ID: {callId}\r\n" +
            $"CSeq: 1 {method}\r\n" +
            padding +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n" +
            body;
    }

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>An encoder writing a request with a Via for the route.</summary>
    public static readonly SipMessageEncoder<string> ViaEncoder = static (in SipSendRoute route, string tail, System.Buffers.IBufferWriter<byte> destination) =>
    {
        string alias = route.AdvertiseAlias ? ";alias" : string.Empty;
        string host = route.SentByHost.Contains(':') ? $"[{route.SentByHost}]" : route.SentByHost;
        string text = $"OPTIONS sip:peer@example.test SIP/2.0\r\nVia: SIP/2.0/{route.ViaTransport} {host}:{route.SentByPort};branch=z9hG4bKx;rport{alias}\r\n{tail}";
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        bytes.CopyTo(destination.GetSpan(bytes.Length));
        destination.Advance(bytes.Length);
    };

    /// <summary>The tail of a request (after Via) with a body of <paramref name="bodyBytes"/> bytes.</summary>
    public static string Tail(int bodyBytes = 0, string callId = "tail")
    {
        string body = new('b', bodyBytes);
        return $"Max-Forwards: 70\r\nFrom: <sip:a@example.test>;tag=1\r\nTo: <sip:p@example.test>\r\nCall-ID: {callId}\r\nCSeq: 1 OPTIONS\r\nContent-Length: {bodyBytes}\r\n\r\n{body}";
    }

    public static async Task<byte[]> ReadAtLeastAsync(Stream stream, int count, int timeoutMilliseconds = 5000)
    {
        byte[] buffer = new byte[count];
        using var cts = new CancellationTokenSource(timeoutMilliseconds);
        await stream.ReadExactlyAsync(buffer, cts.Token);
        return buffer;
    }

    public static async Task<string> ReadUntilAsync(Stream stream, string terminator, int timeoutMilliseconds = 5000)
    {
        var builder = new StringBuilder();
        byte[] one = new byte[4096];
        using var cts = new CancellationTokenSource(timeoutMilliseconds);
        while (!builder.ToString().Contains(terminator, StringComparison.Ordinal))
        {
            int read = await stream.ReadAsync(one, cts.Token);
            if (read == 0)
            {
                break;
            }

            builder.Append(Encoding.UTF8.GetString(one, 0, read));
        }

        return builder.ToString();
    }

    /// <summary>Reads until the peer closes; returns everything read.</summary>
    public static async Task<string> ReadToCloseAsync(Stream stream, int timeoutMilliseconds = 5000)
    {
        var builder = new StringBuilder();
        byte[] buffer = new byte[4096];
        using var cts = new CancellationTokenSource(timeoutMilliseconds);
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, cts.Token);
                if (read == 0)
                {
                    break;
                }

                builder.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }
        catch (IOException)
        {
        }

        return builder.ToString();
    }

    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMilliseconds = 5000, string? what = null)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Condition not met: {what ?? "(unnamed)"}.");
            }

            await Task.Delay(5);
        }
    }

    public static bool IPv6LoopbackAvailable()
    {
        if (!Socket.OSSupportsIPv6)
        {
            return false;
        }

        try
        {
            using var probe = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}

/// <summary>A fact that runs only in Release builds (allocation gates; design 13.1).</summary>
internal sealed class ReleaseFactAttribute : FactAttribute
{
    public ReleaseFactAttribute()
    {
#if DEBUG
        Skip = "Allocation gates run in Release builds.";
#endif
    }
}
