#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Media.Sip;
using Xunit.Abstractions;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Calls.Sip.Tests.Interop;

/// <summary>
/// One <see cref="SipEndpoint"/> PBX scenario (design 12.3): the endpoints it starts (each with its own
/// <see cref="CallHost"/> and a SIP trace with credentials and SDES keys redacted) and their cleanup. When the scenario
/// fails, every trace is written to the test output.
/// </summary>
internal sealed class PbxEndpointScenario : IAsyncDisposable
{
    private readonly ITestOutputHelper output;
    private readonly List<PbxEndpointNode> nodes = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private PbxEndpointScenario(ITestOutputHelper output, PbxEnvironment pbx)
    {
        this.output = output;
        Pbx = pbx;
    }

    public PbxEnvironment Pbx { get; }

    public TimeSpan Elapsed => clock.Elapsed;

    /// <summary>Runs <paramref name="body"/>; on failure writes every SIP trace of the scenario, then rethrows.</summary>
    public static async Task RunAsync(ITestOutputHelper output, Func<PbxEndpointScenario, Task> body)
    {
        PbxEnvironment pbx = PbxEnvironment.Get().Environment ?? throw new InvalidOperationException("No PBX environment.");
        await using var scenario = new PbxEndpointScenario(output, pbx);
        try
        {
            await body(scenario);
            if (Environment.GetEnvironmentVariable("HPD_PBX_TRACE") == "1")
            {
                scenario.WriteTraces();
            }

            output.WriteLine($"[{pbx.Name}] scenario took {scenario.Elapsed.TotalSeconds:0.0} s");
        }
        catch (Exception exception)
        {
            output.WriteLine($"[{pbx.Name}] FAILED after {scenario.Elapsed.TotalSeconds:0.0} s: {exception.GetType().Name}: {exception.Message}");
            scenario.WriteTraces();
            throw;
        }
    }

    public void Log(string line) => output.WriteLine($"[{Pbx.Name} {Elapsed.TotalSeconds,6:0.0}s] {line}");

    /// <summary>
    /// Starts an endpoint with UDP and TCP listeners (and TLS when asked) on ephemeral ports of the media address, the media
    /// address advertised in SDP, and a host that admits at most <paramref name="maxCalls"/> calls.
    /// </summary>
    public async Task<PbxEndpointNode> StartNodeAsync(
        string name,
        Func<SipEndpointOptions, SipEndpointOptions>? configure = null,
        int? maxCalls = null,
        bool tls = false)
    {
        PbxEndpointNode node = await PbxEndpointNode.StartAsync(name, Pbx, configure, maxCalls, tls, Log);
        nodes.Add(node);
        return node;
    }

    public void WriteTraces()
    {
        foreach (PbxEndpointNode node in nodes)
        {
            IReadOnlyList<SipTraceEntry> traces = node.Traces;
            output.WriteLine($"===== SIP trace of endpoint '{node.Name}' ({traces.Count} messages; credentials and SDES keys redacted) =====");
            foreach (SipTraceEntry entry in traces)
            {
                output.WriteLine(entry.ToString());
            }

            // Whether a silent call sent nothing, got nothing back, or sent to the wrong address.
            foreach (SipCall call in node.Calls)
            {
                output.WriteLine($"Media of {call.Id}: remote {call.Transport?.RemoteEndPoint}, {node.Audio(call).Frames} frames read, {call.Transport?.Statistics}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            try
            {
                await nodes[i].DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception exception)
            {
                output.WriteLine($"[{Pbx.Name}] disposing endpoint '{nodes[i].Name}' failed: {exception.GetType().Name}: {exception.Message}");
            }
        }
    }
}

/// <summary>
/// A <see cref="SipEndpoint"/> and its <see cref="CallHost"/> for a PBX scenario. Every call the host admits (inbound
/// and outbound) gets a <see cref="CallAudio"/> recorder before the handler runs, so audio is captured from the first frame
/// (including early media); <see cref="OnCall"/> then runs the call (by default it waits until the call ends).
/// </summary>
internal sealed class PbxEndpointNode : IAsyncDisposable
{
    private static readonly Lazy<X509Certificate2> ListenerCertificate = new(CreateListenerCertificate);
    private readonly Channel<SipCall> inbound = Channel.CreateUnbounded<SipCall>();
    private readonly ConcurrentDictionary<string, Lazy<CallAudio>> audio = new();
    private readonly ConcurrentQueue<SipCall> calls = new();
    private readonly List<SipTraceEntry> traces = [];
    private readonly SemaphoreSlim traced = new(0);
    private readonly Action<string> log;

    private PbxEndpointNode(string name, PbxEnvironment pbx, int? maxCalls, Action<string> log)
    {
        Name = name;
        Pbx = pbx;
        this.log = log;
        // The PBX scenarios ring calls and answer them from the handler, start early media, and watch calls that fail
        // before connecting, so the handler starts on admission.
        Host = new CallHost(HandleAsync, new CallHostOptions
        {
            MaxCalls = maxCalls,
            HandlerStart = CallHandlerStart.Admitted,
            HandlerFailed = (call, exception) => log($"{name}: handler of {call.Id} failed: {exception.GetType().Name}: {exception.Message}")
        });
    }

    public string Name { get; }

    public PbxEnvironment Pbx { get; }

    public CallHost Host { get; }

    public SipEndpoint Endpoint { get; private set; } = null!;

    /// <summary>Gets or sets what the handler does with each call once its recorder runs; by default it waits until the call ends.</summary>
    public Func<SipCall, CancellationToken, Task> OnCall { get; set; } = static (_, token) => Task.Delay(Timeout.Infinite, token);

    public IReadOnlyList<SipTraceEntry> Traces
    {
        get
        {
            lock (traces)
            {
                return [.. traces];
            }
        }
    }

    /// <summary>
    /// Gets the call options every scenario starts from: the defaults (RTCP every 5 s, media timeout on), RTP on all
    /// interfaces, the media address advertised.
    /// </summary>
    public static SipCallOptions CallOptions(PbxEnvironment pbx) => new()
    {
        BindAddress = IPAddress.Any,
        AdvertisedAddress = pbx.MediaAddress
    };

    public static async Task<PbxEndpointNode> StartAsync(
        string name,
        PbxEnvironment pbx,
        Func<SipEndpointOptions, SipEndpointOptions>? configure,
        int? maxCalls,
        bool tls,
        Action<string> log)
    {
        var node = new PbxEndpointNode(name, pbx, maxCalls, log);
        var listeners = new List<SipListenerOptions>
        {
            new() { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(pbx.MediaAddress, 0) },
            new() { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(pbx.MediaAddress, 0) }
        };
        if (tls)
        {
            listeners.Add(new SipListenerOptions
            {
                Protocol = SipTransportProtocol.Tls,
                EndPoint = new IPEndPoint(pbx.MediaAddress, 0),
                Tls = new SipTlsServerOptions { Certificate = ListenerCertificate.Value }
            });
        }

        var options = new SipEndpointOptions
        {
            Listeners = listeners,
            Calls = CallOptions(pbx),
            Stack = new SipStackOptions
            {
                Listeners = [],
                UserAgent = "HPD-Interop-Endpoint",
                TlsClient = PbxSipStack.TlsClient(),
                Trace = entry =>
                {
                    lock (node.traces)
                    {
                        node.traces.Add(entry);
                    }

                    node.traced.Release();
                }
            }
        };
        options = configure?.Invoke(options) ?? options;
        node.Endpoint = new SipEndpoint(node.Host, options);
        try
        {
            await node.Endpoint.StartAsync();
        }
        catch
        {
            await node.Host.DisposeAsync();
            throw;
        }

        return node;
    }

    public SipListener Listener(SipTransportProtocol protocol) => Endpoint.Stack.Listeners.First(listener => listener.Protocol == protocol);

    /// <summary>A SIP URI of one of this endpoint's listeners, for the PBX to dial directly.</summary>
    public string Uri(string user, SipTransportProtocol protocol = SipTransportProtocol.Udp)
    {
        IPEndPoint bound = Listener(protocol).BoundEndPoint;
        string transport = protocol switch
        {
            SipTransportProtocol.Tcp => ";transport=tcp",
            SipTransportProtocol.Tls => ";transport=tls",
            _ => string.Empty
        };
        return $"sip:{user}@{PbxUris.Host(bound.Address)}:{bound.Port.ToString(CultureInfo.InvariantCulture)}{transport}";
    }

    /// <summary>Gets every call the host admitted so far (inbound and outbound), in admission order.</summary>
    public IReadOnlyCollection<SipCall> Calls => calls;

    /// <summary>
    /// Gets the recorder of a call this endpoint admitted. The host starts handlers asynchronously, so the call returned by
    /// <see cref="SipEndpoint.PlaceCallAsync"/> may reach this first; either side creates the one recorder.
    /// </summary>
    public CallAudio Audio(Call call) => audio.GetOrAdd(call.Id, static (_, c) => new Lazy<CallAudio>(() => new CallAudio(c)), call).Value;

    /// <summary>Waits for the next inbound call the handler saw.</summary>
    public async Task<SipCall> NextInboundAsync(TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            return await inbound.Reader.ReadAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Endpoint '{Name}' admitted no inbound call within {timeout.TotalSeconds:0} s.");
        }
    }

    /// <summary>Gets whether an inbound call reached the handler within <paramref name="window"/>.</summary>
    public async Task<bool> AnyInboundAsync(TimeSpan window)
    {
        using var cancel = new CancellationTokenSource(window);
        try
        {
            return await inbound.Reader.WaitToReadAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Traced messages that match (errors excluded).</summary>
    public IReadOnlyList<SipTraceEntry> Find(SipTraceDirection direction, Func<string, bool> match)
    {
        lock (traces)
        {
            return traces.Where(entry => entry.Direction == direction && entry.Error is null && match(entry.Text)).ToList();
        }
    }

    /// <summary>Traced messages of one call (by Call-ID) that match.</summary>
    public IReadOnlyList<SipTraceEntry> OfCall(SipCall call, SipTraceDirection direction, Func<string, bool> match) =>
        Find(direction, text => text.Contains(call.SipSession.CallId, StringComparison.Ordinal) && match(text));

    /// <summary>Waits for a traced message that matches (including ones already traced).</summary>
    public async Task<SipTraceEntry> WaitForAsync(SipTraceDirection direction, Func<string, bool> match, TimeSpan timeout, string what)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (Find(direction, match).FirstOrDefault() is { } found)
            {
                return found;
            }

            TimeSpan left = timeout - deadline.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                throw new TimeoutException($"Endpoint '{Name}' saw no {what} within {timeout.TotalSeconds:0} s.");
            }

            await traced.WaitAsync(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250));
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Endpoint.DisposeAsync();
        }
        finally
        {
            await Host.DisposeAsync();
            foreach (Lazy<CallAudio> recorder in audio.Values)
            {
                await recorder.Value.DisposeAsync();
            }
        }
    }

    private async Task HandleAsync(Call call, CancellationToken cancellationToken)
    {
        var sip = (SipCall)call;
        _ = Audio(sip);
        calls.Enqueue(sip);
        if (call.Direction == CallDirection.Inbound)
        {
            log($"{Name}: inbound call {call.Id} from {sip.Info.CallerUri} to {sip.Info.CalledUri} (trunk {sip.Info.Trunk?.Name ?? "none"})");
            inbound.Writer.TryWrite(sip);
        }

        await OnCall(sip, cancellationToken);
    }

    private static X509Certificate2 CreateListenerCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=hpd.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("hpd.test");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12, "hpd"), "hpd");
    }
}

/// <summary>
/// Records a call's decoded inbound audio (the last 60 s) from admission on, and sends and measures tones on it (the T-S5
/// and T-S6 measurement: a 1020 Hz tone at amplitude 8000, the median SNR of 200 ms windows over 3 s).
/// </summary>
internal sealed class CallAudio : IAsyncDisposable
{
    public const double EchoTone = 1020;
    public const short EchoAmplitude = 8000;

    private readonly CancellationTokenSource stop = new();
    private readonly Task reading;

    public CallAudio(Call call)
    {
        Call = call;
        IAudioSource source = call.Audio.Inbound ?? throw new InvalidOperationException($"Call {call.Id} has no inbound audio.");
        reading = Task.Run(() => ReadAsync(source));
    }

    public Call Call { get; }

    public PcmRecorder Recorder { get; } = new();

    /// <summary>Gets the number of inbound frames read so far.</summary>
    public long Frames => Interlocked.Read(ref frames);

    private long frames;

    /// <summary>Sends a tone and measures the echo's median SNR over 3 s.</summary>
    public async Task<double> MeasureEchoSnrAsync(CancellationToken cancellationToken) =>
        await MeasureSnrAsync(this, this, cancellationToken);

    /// <summary>
    /// Sends a 1020 Hz tone on <paramref name="from"/> and measures its median SNR as <paramref name="to"/> receives it over
    /// 3 s: an echo when both are the same call, a path through the PBX when they are two calls it bridges.
    /// </summary>
    public static async Task<double> MeasureSnrAsync(CallAudio from, CallAudio to, CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = ToneAnalysis.SendToneAsync(from.Call.Audio.Outbound!, EchoTone, sending.Token, EchoAmplitude);
        try
        {
            Assert.True(await to.Recorder.WaitForToneAsync(EchoTone, TimeSpan.FromSeconds(10), cancellationToken),
                $"Call {to.Call.Id} never received the {EchoTone} Hz tone sent on {from.Call.Id}.");
            to.Recorder.Clear();
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            short[] recording = to.Recorder.Snapshot();
            List<double> windows = ToneAnalysis.WindowSnrs(recording, to.Recorder.SampleRate, EchoTone, EchoAmplitude);
            Assert.True(windows.Count >= 10, $"The tone arrived in only {windows.Count} of the 200 ms windows of {recording.Length} samples.");
            return ToneAnalysis.Median(windows);
        }
        finally
        {
            await sending.CancelAsync();
            await sends;
        }
    }

    /// <summary>Sends a tone on this call until <paramref name="cancellationToken"/> is cancelled.</summary>
    public Task SendToneAsync(double frequency, CancellationToken cancellationToken, short amplitude = EchoAmplitude) =>
        ToneAnalysis.SendToneAsync(Call.Audio.Outbound!, frequency, cancellationToken, amplitude);

    /// <summary>Sends a tone until the echo comes back (or 10 s pass).</summary>
    public async Task<bool> HearsEchoAsync(double frequency, CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = SendToneAsync(frequency, sending.Token);
        bool heard = await Recorder.WaitForToneAsync(frequency, TimeSpan.FromSeconds(10), cancellationToken);
        await sending.CancelAsync();
        await sends;
        return heard;
    }

    /// <summary>Gets whether any 100 ms window of the last <paramref name="window"/> was dominated by <paramref name="frequency"/>.</summary>
    public bool HeardRecently(double frequency, TimeSpan window)
    {
        short[] all = Recorder.Snapshot();
        int rate = Recorder.SampleRate;
        int span = Math.Min(all.Length, (int)(window.TotalSeconds * rate));
        int step = rate / 10;
        for (int start = all.Length - span; start + step <= all.Length; start += step / 2)
        {
            if (ToneAnalysis.IsDominant(all.AsSpan(start, step), rate, frequency))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The RMS level of the last <paramref name="window"/> of inbound audio.</summary>
    public double RecentRms(TimeSpan window)
    {
        short[] all = Recorder.Snapshot();
        int span = Math.Min(all.Length, (int)(window.TotalSeconds * Recorder.SampleRate));
        if (span == 0)
        {
            return 0;
        }

        double sum = 0;
        for (int i = all.Length - span; i < all.Length; i++)
        {
            sum += (double)all[i] * all[i];
        }

        return Math.Sqrt(sum / span);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await reading;
        }
        catch (Exception)
        {
        }

        stop.Dispose();
    }

    private async Task ReadAsync(IAudioSource source)
    {
        while (!stop.IsCancellationRequested)
        {
            AudioReadResult result;
            try
            {
                result = await source.ReadAsync(stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or ObjectDisposedException)
            {
                return;
            }

            if (!result.HasFrame)
            {
                return;
            }

            AudioFrame frame = result.Frame;
            Recorder.TryWrite(new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel));
            Interlocked.Increment(ref frames);
        }
    }
}

/// <summary>
/// Trunk configurations for the compose peers (design section 4): the PBX as an IP trunk (Asterisk endpoint
/// <c>hpd-trunk</c> matched by source address; the unauthenticated FreeSWITCH profile <c>hpd</c>; Kamailio with digest, relaying
/// to Asterisk), the PBX extension through <see cref="SipTrunkRegistration"/>, and the targets they dial.
/// </summary>
internal static class PbxTrunks
{
    /// <summary>The caller ID the IP trunks present (Asterisk: not an endpoint name, so the call is matched by address).</summary>
    public const string TrunkNumber = "+15551110000";

    /// <summary>The dialplans' E.164 alias of the echo extension.</summary>
    public const string EchoNumber = "+15550001000";

    /// <summary>The dialplans' E.164 alias of the DTMF extension (reads digits, sends them back followed by '#').</summary>
    public const string DtmfNumber = "+15550002000";

    /// <summary>
    /// Sources an inbound trunk accepts from the PBX: loopback and the private ranges (calls from containers reach the host
    /// from the compose gateway or, published, from loopback, depending on the Docker runtime).
    /// </summary>
    public static IReadOnlyList<SipAddressRange> PbxSources { get; } =
    [
        SipAddressRange.Parse("127.0.0.0/8"),
        SipAddressRange.Parse("10.0.0.0/8"),
        SipAddressRange.Parse("172.16.0.0/12"),
        SipAddressRange.Parse("192.168.0.0/16")
    ];

    /// <summary>The peer's SIP port for a transport (Kamailio's for the Kamailio scenarios).</summary>
    public static int Port(PbxEnvironment pbx, SipTransportProtocol protocol = SipTransportProtocol.Udp) => pbx.Kind switch
    {
        PbxKind.Asterisk => protocol == SipTransportProtocol.Tls ? pbx.AsteriskTlsPort : pbx.AsteriskSipPort,
        PbxKind.FreeSwitch => protocol == SipTransportProtocol.Tls ? pbx.FreeSwitchTlsPort : pbx.FreeSwitchSipPort,
        _ => protocol == SipTransportProtocol.Tls ? pbx.KamailioTlsPort : pbx.KamailioSipPort
    };

    public static string Address(PbxEnvironment pbx, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        $"{PbxUris.Host(pbx.Host)}:{Port(pbx, protocol).ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The PBX as an IP trunk, both directions: outbound to its SIP port (Kamailio answers its 407 with <c>hpd-kam</c>), inbound
    /// from <see cref="PbxSources"/>.
    /// </summary>
    public static SipTrunk IpTrunk(
        PbxEnvironment pbx,
        string name = "pbx",
        Func<SipOutboundTrunk, SipOutboundTrunk>? configure = null,
        SipTransportProtocol protocol = SipTransportProtocol.Udp,
        SipCallOptions? media = null)
    {
        SipOutboundTrunk outbound = pbx.Kind == PbxKind.Kamailio
            ? new SipOutboundTrunk
            {
                Address = Address(pbx, protocol),
                Transport = protocol,
                Credentials = PbxCredentials.KamailioCaller,
                FromHost = "hpd.test"
            }
            : new SipOutboundTrunk { Address = Address(pbx, protocol), Transport = protocol, Numbers = [TrunkNumber] };
        return new SipTrunk
        {
            Name = name,
            Outbound = configure?.Invoke(outbound) ?? outbound,
            Inbound = new SipInboundTrunk { AllowedSources = PbxSources },
            Media = media
        };
    }

    /// <summary>The caller ID a dial request through <see cref="IpTrunk"/> presents (Kamailio: the digest user; else the trunk's).</summary>
    public static string? Caller(PbxEnvironment pbx) => pbx.Kind == PbxKind.Kamailio ? PbxCredentials.KamailioCaller.UserName : null;

    /// <summary>A dial request through <see cref="IpTrunk"/>.</summary>
    public static SipDialRequest Dial(PbxEnvironment pbx, string to, string? trunk = null) => new() { To = to, Trunk = trunk, From = Caller(pbx) };

    /// <summary>A dialplan extension by name, as a SIP URI at the peer under test (Kamailio relays it to Asterisk).</summary>
    public static string Extension(PbxEnvironment pbx, string extension, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        $"sip:{extension}@{Address(pbx, protocol)}" + protocol switch
        {
            SipTransportProtocol.Tcp => ";transport=tcp",
            SipTransportProtocol.Tls => ";transport=tls",
            _ => string.Empty
        };

    /// <summary>
    /// The PBX extension through registration: Asterisk <c>hpd-reg</c>, FreeSWITCH <c>1000@hpd.test</c>, Kamailio
    /// <c>hpd-fork</c> (the T-S6 accounts), 120 s (every registrar's minimum).
    /// </summary>
    public static SipTrunk RegistrationTrunk(PbxEnvironment pbx, string name = "extension", SipTransportProtocol protocol = SipTransportProtocol.Udp)
    {
        PbxRegistrationTarget target = PbxRegistrationTarget.For(pbx, protocol);
        return new SipTrunk
        {
            Name = name,
            Registration = new SipTrunkRegistration
            {
                Registrar = target.Registrar,
                AddressOfRecord = target.AddressOfRecord,
                Credentials = target.Credentials,
                Expires = TimeSpan.FromSeconds(120),
                Advanced = new SipRegistrationOptions
                {
                    Registrar = target.Registrar,
                    AddressOfRecord = target.AddressOfRecord,
                    Transport = protocol
                }
            }
        };
    }

    /// <summary>The AMI/ESL/JSON-RPC key of <see cref="RegistrationTrunk"/>'s address of record.</summary>
    public static string RegistrationKey(PbxEnvironment pbx, SipTransportProtocol protocol = SipTransportProtocol.Udp) =>
        PbxRegistrationTarget.For(pbx, protocol).AorKey;
}

/// <summary>Originating calls from the PBX to an endpoint, and reading PBX state, per peer.</summary>
internal static class PbxOriginate
{
    /// <summary>
    /// The PBX calls <paramref name="target"/> (a SIP URI of the endpoint) and runs <paramref name="extension"/> of the hpd
    /// dialplan on the answered call (Asterisk: AMI Originate to Context/Exten; FreeSWITCH: originate ... XML hpd).
    /// <paramref name="uuid"/> names the FreeSWITCH channel (for <c>uuid_hold</c>, <c>uuid_deflect</c>);
    /// <paramref name="freeSwitchVariables"/> adds channel variables (<c>name=value,...</c>).
    /// </summary>
    public static async Task ToExtensionAsync(PbxEnvironment pbx, string target, string extension, CancellationToken cancellationToken, string? uuid = null, string? freeSwitchVariables = null)
    {
        switch (pbx.Kind)
        {
            case PbxKind.FreeSwitch:
                string variables = "origination_caller_id_number=pbx" + (uuid is null ? string.Empty : ",origination_uuid=" + uuid) +
                                   (freeSwitchVariables is null ? string.Empty : "," + freeSwitchVariables);
                await PbxControl.EslBackgroundAsync(pbx, $"originate {{{variables}}}sofia/hpd/{target} {extension} XML hpd", cancellationToken);
                break;
            default:
                await AmiOriginateAsync(pbx, $"PJSIP/hpd/{target}", extension, cancellationToken);
                break;
        }
    }

    /// <summary>The PBX calls its registered extension and runs <paramref name="extension"/> on the answered call.</summary>
    public static async Task ToRegisteredAsync(PbxEnvironment pbx, string extension, CancellationToken cancellationToken)
    {
        switch (pbx.Kind)
        {
            case PbxKind.Asterisk:
                await AmiOriginateAsync(pbx, $"PJSIP/{PbxTrunks.RegistrationKey(pbx)}", extension, cancellationToken);
                break;
            case PbxKind.FreeSwitch:
                await PbxControl.EslBackgroundAsync(pbx, $"originate {{origination_caller_id_number=pbx}}user/1000@hpd.test {extension} XML hpd", cancellationToken);
                break;
            default:
                // Asterisk calls the address of record through Kamailio, which looks up the registered contacts.
                await AmiOriginateAsync(pbx, "PJSIP/kamailio/sip:hpd-fork@172.29.250.12:5068", extension, cancellationToken);
                break;
        }
    }

    /// <summary>AMI <c>Originate</c> of <paramref name="channel"/> into the hpd dialplan (asynchronous; returns once queued).</summary>
    public static async Task AmiOriginateAsync(PbxEnvironment pbx, string channel, string extension, CancellationToken cancellationToken)
    {
        IReadOnlyList<Dictionary<string, string>> reply = await PbxControl.AmiActionAsync(pbx, "Originate",
        [
            new("Channel", channel),
            new("Context", "hpd"),
            new("Exten", extension),
            new("Priority", "1"),
            new("Async", "true"),
            new("Timeout", "30000"),
            new("CallerID", "\"PBX\" <pbx>")
        ], null, cancellationToken);
        if (!reply[0].TryGetValue("Response", out string? result) || result != "Success")
        {
            throw new InvalidOperationException($"AMI Originate failed: {string.Join(", ", reply[0])}");
        }
    }

    /// <summary>An Asterisk global variable (AMI <c>Getvar</c> without a channel).</summary>
    public static async Task<string?> AsteriskGlobalAsync(PbxEnvironment pbx, string name, CancellationToken cancellationToken)
    {
        IReadOnlyList<Dictionary<string, string>> reply = await PbxControl.AmiActionAsync(pbx, "Getvar", [new("Variable", name)], null, cancellationToken);
        return reply[0].TryGetValue("Value", out string? value) ? value : null;
    }
}

/// <summary>Waits and SIP text checks for endpoint scenarios.</summary>
internal static class PbxEndpointWait
{
    /// <summary>Waits for a call's outcome: null when it connected, else its failure.</summary>
    public static async Task<CallFailure?> OutcomeAsync(Call call, TimeSpan timeout)
    {
        try
        {
            await call.WaitForConnectedAsync().WaitAsync(timeout);
            return null;
        }
        catch (CallException exception)
        {
            return exception.Reason;
        }
    }

    /// <summary>Waits until <paramref name="condition"/> holds.</summary>
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > timeout)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0} s waiting for: {what}.");
            }

            await Task.Delay(50);
        }
    }

    /// <summary>Waits until the call is closed (its teardown, BYE or CANCEL included, is done).</summary>
    public static Task ClosedAsync(Call call, TimeSpan? timeout = null) =>
        UntilAsync(() => call.State == CallState.Closed, timeout ?? TimeSpan.FromSeconds(20), $"call {call.Id} closes (state {call.State})");

    /// <summary>Reads digits until <paramref name="count"/> arrived or the timeout passed.</summary>
    public static async Task<List<DtmfEvent>> ReadDigitsAsync(Call call, int count, TimeSpan timeout)
    {
        var digits = new List<DtmfEvent>();
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            await foreach (DtmfEvent digit in call.Dtmf.ReadAsync(cancel.Token))
            {
                digits.Add(digit);
                if (digits.Count >= count)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return digits;
    }

    public static string Digits(IEnumerable<DtmfEvent> digits) => new([.. digits.Select(digit => DtmfDigits.ToChar(digit.Digit))]);

    public static string StartLine(string text) => PbxSipStack.StartLine(text);

    public static bool IsRequest(string text, string method) => PbxSipStack.IsRequest(text, method);

    public static bool IsResponse(string text, int status, string method) => PbxSipStack.IsResponse(text, status, method);

    public static string? Header(string text, string name) => PbxSipStack.HeaderValues(text, name).FirstOrDefault();

    public static string Body(string text)
    {
        int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return end < 0 ? string.Empty : text[(end + 4)..];
    }
}
