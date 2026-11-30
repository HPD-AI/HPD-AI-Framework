#nullable enable

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Endpoint;

/// <summary>
/// A <see cref="SipEndpoint"/> on a loopback listener (UDP, TCP, or TLS) with its own <see cref="AudioCallHost"/>, the calls
/// its handler saw, and its stack trace, for endpoint tests.
/// </summary>
internal sealed class EndpointNode : IAsyncDisposable
{
    private readonly Channel<AudioCall> handled = Channel.CreateUnbounded<AudioCall>();
    private readonly List<SipTraceEntry> traces = [];
    private readonly bool ownsHost;

    private EndpointNode(string name, SipTransportProtocol protocol, AudioCallHost? host, int? maxCalls, AudioCallHandlerStart handlerStart)
    {
        Name = name;
        Protocol = protocol;
        ownsHost = host is null;
        Host = host ?? new AudioCallHost(HandleAsync, new AudioCallHostOptions { MaxCalls = maxCalls, HandlerStart = handlerStart });
    }

    public string Name { get; }

    public SipTransportProtocol Protocol { get; }

    public AudioCallHost Host { get; }

    public SipEndpoint Endpoint { get; private set; } = null!;

    /// <summary>Gets or sets what the handler does with each call after recording it; by default it waits until the call ends.</summary>
    public Func<AudioCall, CancellationToken, Task> OnCall { get; set; } = static (_, token) => Task.Delay(Timeout.Infinite, token);

    public int Port => Endpoint.Stack.Listeners[0].BoundEndPoint.Port;

    /// <summary>Gets the endpoint's address as a trunk's <see cref="SipOutboundTrunk.Address"/>: <c>127.0.0.1:port</c>.</summary>
    public string Address => "127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Starts a node. <paramref name="configure"/> adjusts the options after the listener, loopback call options, and stack
    /// trace are set. <paramref name="handlerStart"/> is <see cref="AudioCallHandlerStart.Admitted"/> for a node whose handler
    /// must see calls before they connect: ringing calls it answers or rejects, and calls that fail before connecting.
    /// </summary>
    public static async Task<EndpointNode> StartAsync(
        string name,
        SipTransportProtocol protocol = SipTransportProtocol.Udp,
        Func<SipEndpointOptions, SipEndpointOptions>? configure = null,
        int? maxCalls = null,
        AudioCallHost? host = null,
        AudioCallHandlerStart handlerStart = AudioCallHandlerStart.Connected)
    {
        var node = new EndpointNode(name, protocol, host, maxCalls, handlerStart);
        SipEndpointOptions options = EndpointKit.Options(protocol, entry =>
        {
            lock (node.traces)
            {
                node.traces.Add(entry);
            }
        });
        options = configure?.Invoke(options) ?? options;
        node.Endpoint = new SipEndpoint(node.Host, options);
        await node.Endpoint.StartAsync();
        return node;
    }

    /// <summary>Gets a SIP URI of this node: <c>sip:user@127.0.0.1:port</c> with the transport parameter for TCP and TLS.</summary>
    public string Uri(string user) => EndpointKit.Uri(user, Port, Protocol);

    /// <summary>An outbound trunk to this node.</summary>
    public SipTrunk TrunkTo(string name = "peer", Func<SipOutboundTrunk, SipOutboundTrunk>? configure = null, SipInboundTrunk? inbound = null)
    {
        var outbound = new SipOutboundTrunk { Address = Address, Transport = Protocol, Numbers = ["+15551110000"] };
        return new SipTrunk { Name = name, Outbound = configure?.Invoke(outbound) ?? outbound, Inbound = inbound };
    }

    /// <summary>Waits for the next call the handler saw.</summary>
    public async Task<AudioCall> NextCallAsync(TimeSpan? timeout = null)
    {
        using var cancel = new CancellationTokenSource(timeout ?? CallKit.Timeout);
        return await handled.Reader.ReadAsync(cancel.Token);
    }

    public async Task<SipAudioCall> NextSipCallAsync(TimeSpan? timeout = null) => (SipAudioCall)await NextCallAsync(timeout);

    /// <summary>Gets whether a call reached the handler within <paramref name="window"/>.</summary>
    public async Task<bool> AnyCallAsync(TimeSpan window)
    {
        using var cancel = new CancellationTokenSource(window);
        try
        {
            await handled.Reader.WaitToReadAsync(cancel.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public IReadOnlyList<string> Sent(Func<string, bool> match) => Find(SipTraceDirection.Sent, match);

    public IReadOnlyList<string> Received(Func<string, bool> match) => Find(SipTraceDirection.Received, match);

    public async ValueTask DisposeAsync()
    {
        await Endpoint.DisposeAsync();
        if (ownsHost)
        {
            await Host.DisposeAsync();
        }
    }

    private async Task HandleAsync(AudioCall call, CancellationToken cancellationToken)
    {
        handled.Writer.TryWrite(call);
        await OnCall(call, cancellationToken);
    }

    private List<string> Find(SipTraceDirection direction, Func<string, bool> match)
    {
        lock (traces)
        {
            return traces.Where(entry => entry.Direction == direction && entry.Error is null && match(entry.Text)).Select(entry => entry.Text).ToList();
        }
    }
}

/// <summary>Options, URIs, certificates, and waits for endpoint tests.</summary>
internal static class EndpointKit
{
    /// <summary>Loopback media without a media timeout; quick RTCP.</summary>
    public static SipAudioCallOptions CallOptions { get; } = CallKit.Options;

    private static readonly Lazy<X509Certificate2> LazyCertificate = new(CreateCertificate);

    /// <summary>A self-signed server certificate for 127.0.0.1 and localhost.</summary>
    public static X509Certificate2 Certificate => LazyCertificate.Value;

    public static SipEndpointOptions Options(SipTransportProtocol protocol, Action<SipTraceEntry>? trace = null, TimeSpan? t1 = null) => new()
    {
        Listeners = [Listener(protocol)],
        Calls = CallOptions,
        Stack = new SipStackOptions
        {
            Listeners = [],
            UserAgent = "HPD-Endpoint-Test",
            Trace = trace,
            Timers = new SipTimerOptions { T1 = t1 ?? TimeSpan.FromMilliseconds(100) },
            TlsClient = new SipTlsClientOptions
            {
                // Only the test certificate is trusted.
                ServerCertificateValidation = (_, certificate, _, _) => certificate is not null && certificate.GetCertHashString() == Certificate.GetCertHashString()
            }
        }
    };

    public static SipListenerOptions Listener(SipTransportProtocol protocol) => new()
    {
        Protocol = protocol,
        EndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        Tls = protocol == SipTransportProtocol.Tls ? new SipTlsServerOptions { Certificate = Certificate } : null
    };

    public static string Uri(string user, int port, SipTransportProtocol protocol)
    {
        string uri = string.Create(CultureInfo.InvariantCulture, $"sip:{user}@127.0.0.1:{port}");
        return protocol switch
        {
            SipTransportProtocol.Tcp => uri + ";transport=tcp",
            SipTransportProtocol.Tls => uri + ";transport=tls",
            _ => uri
        };
    }

    /// <summary>An inbound trunk accepting loopback sources and any number.</summary>
    public static SipTrunk LoopbackInbound(string name = "loopback", Func<SipInboundTrunk, SipInboundTrunk>? configure = null)
    {
        var inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("127.0.0.0/8")] };
        return new SipTrunk { Name = name, Inbound = configure?.Invoke(inbound) ?? inbound };
    }

    public static SipCredentials Credentials(string user, string password, string realm = "*") => new() { UserName = user, Password = password, Realm = realm };

    /// <summary>Waits until the call has closed (its teardown done).</summary>
    public static Task ClosedAsync(AudioCall call) => CallKit.ClosedAsync(call);

    /// <summary>Waits until the endpoint has no calls left and the host has no entries.</summary>
    public static Task DrainedAsync(EndpointNode node) =>
        CallKit.EventuallyAsync(() => node.Endpoint.ActiveCallCount == 0 && node.Host.ActiveCalls == 0, $"{node.Name} has no calls left");

    /// <summary>Waits for a call's outcome: null when it connected, else its failure.</summary>
    public static async Task<AudioCallFailure?> OutcomeAsync(AudioCall call, TimeSpan? timeout = null)
    {
        try
        {
            await call.WaitForConnectedAsync().WaitAsync(timeout ?? CallKit.Timeout);
            return null;
        }
        catch (AudioCallException exception)
        {
            return exception.Reason;
        }
    }

    public static SipDialRequest Dial(string to, string? trunk = null) => new() { To = to, Trunk = trunk };

    private static X509Certificate2 CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        // SslStream on macOS and Windows needs a key it can use from a PFX-loaded certificate.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
