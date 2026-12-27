#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using HPD.Media.Sip;
using Xunit.Abstractions;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Calls.Sip.Tests.Interop;

/// <summary>The compose's local test credentials (environment variables override them). Never printed.</summary>
internal static class PbxCredentials
{
    public static SipCredentials AsteriskRegistration(string user) => new() { UserName = user, Password = Get("HPD_PBX_REG_PASSWORD", "hpd-reg-interop") };

    public static SipCredentials AsteriskCalls => new() { UserName = "hpd-auth", Password = Get("HPD_PBX_AUTH_PASSWORD", "hpd-auth-interop") };

    public static SipCredentials FreeSwitchUser => new() { UserName = "1000", Password = Get("HPD_PBX_FS_PASSWORD", "hpd-1000-interop") };

    public static SipCredentials KamailioFork => new() { UserName = "hpd-fork", Password = Get("HPD_PBX_KAM_FORK_PASSWORD", "hpd-fork-interop") };

    public static SipCredentials KamailioCaller => new() { UserName = "hpd-kam", Password = Get("HPD_PBX_KAM_PASSWORD", "hpd-kam-interop") };

    private static string Get(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;
}

/// <summary>
/// One PBX interop scenario: the stacks it starts (each traced, credentials and SDES keys redacted), the media handlers,
/// and the cleanup. When the scenario fails, every trace is written to the test output.
/// </summary>
internal sealed class PbxScenario : IAsyncDisposable
{
    private readonly ITestOutputHelper output;
    private readonly List<PbxSipStack> stacks = [];
    private readonly List<IAsyncDisposable> disposables = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();

    private PbxScenario(ITestOutputHelper output, PbxEnvironment pbx)
    {
        this.output = output;
        Pbx = pbx;
    }

    public PbxEnvironment Pbx { get; }

    public TimeSpan Elapsed => clock.Elapsed;

    /// <summary>Runs <paramref name="body"/>; on failure writes every SIP trace of the scenario, then rethrows.</summary>
    public static async Task RunAsync(ITestOutputHelper output, Func<PbxScenario, Task> body, bool alwaysTrace = false)
    {
        PbxEnvironment pbx = PbxEnvironment.Get().Environment ?? throw new InvalidOperationException("No PBX environment.");
        await using var scenario = new PbxScenario(output, pbx);
        try
        {
            await body(scenario);
            if (alwaysTrace || Environment.GetEnvironmentVariable("HPD_PBX_TRACE") == "1")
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

    /// <summary>Starts a stack with UDP and TCP listeners (and TLS when asked) on ephemeral ports of the media address.</summary>
    public async Task<PbxSipStack> StartStackAsync(string name, Func<SipStackOptions, SipStackOptions>? configure = null, bool tls = false)
    {
        PbxSipStack stack = await PbxSipStack.StartAsync(name, Pbx, configure, tls);
        stacks.Add(stack);
        return stack;
    }

    /// <summary>Creates a media handler (RTP bound on all interfaces, the media address advertised) owned by the scenario.</summary>
    public SipStackMediaHandler CreateMedia(SipMediaOptions? options = null)
    {
        var handler = new SipStackMediaHandler(options ?? new SipMediaOptions { Sdes = SdesMode.Off }, Pbx.MediaAddress);
        disposables.Add(handler);
        return handler;
    }

    /// <summary>Registers something to dispose with the scenario (before its stacks).</summary>
    public T Own<T>(T disposable)
        where T : IAsyncDisposable
    {
        disposables.Add(disposable);
        return disposable;
    }

    public void WriteTraces()
    {
        foreach (PbxSipStack stack in stacks)
        {
            output.WriteLine($"===== SIP trace of stack '{stack.Name}' ({stack.Traces.Count} messages; credentials and SDES keys redacted) =====");
            foreach (SipTraceEntry entry in stack.Traces)
            {
                output.WriteLine(entry.ToString());
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        for (int i = disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                await disposables[i].DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        foreach (PbxSipStack stack in stacks)
        {
            try
            {
                await stack.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }
    }
}

/// <summary>A <see cref="SipStack"/> started for a PBX scenario, with its trace and incoming INVITEs.</summary>
internal sealed class PbxSipStack : IAsyncDisposable
{
    private static readonly Lazy<X509Certificate2> ListenerCertificate = new(CreateListenerCertificate);
    private readonly Channel<SipIncomingInvite> invites = Channel.CreateUnbounded<SipIncomingInvite>();
    private readonly ConcurrentQueue<SipTraceEntry> traces = new();
    private readonly SemaphoreSlim traced = new(0);

    private PbxSipStack(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public SipStack Stack { get; private set; } = null!;

    public IReadOnlyCollection<SipTraceEntry> Traces => traces;

    /// <summary>Gets the INVITEs received outside a dialog, in arrival order.</summary>
    public ChannelReader<SipIncomingInvite> Invites => invites.Reader;

    public static async Task<PbxSipStack> StartAsync(string name, PbxEnvironment pbx, Func<SipStackOptions, SipStackOptions>? configure, bool tls)
    {
        var stack = new PbxSipStack(name);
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

        var options = new SipStackOptions
        {
            Listeners = listeners,
            UserAgent = "HPD-Interop-Stack",
            TlsClient = TlsClient(),
            Trace = entry =>
            {
                stack.traces.Enqueue(entry);
                stack.traced.Release();
            }
        };
        options = configure?.Invoke(options) ?? options;
        stack.Stack = await SipStack.StartAsync(options);
        stack.Stack.IncomingInvite = (invite, _) =>
        {
            stack.invites.Writer.TryWrite(invite);
            return ValueTask.CompletedTask;
        };
        return stack;
    }

    /// <summary>TLS client settings that trust the compose's test CA (<c>pbx/certs/ca.crt</c>).</summary>
    public static SipTlsClientOptions TlsClient()
    {
        string ca = Path.Combine(PbxEnvironment.CertificateDirectory(), "ca.crt");
        if (!File.Exists(ca))
        {
            return new SipTlsClientOptions();
        }

        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck
        };
        policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificateFromFile(ca));
        return new SipTlsClientOptions { ChainPolicy = policy };
    }

    /// <summary>Gets whether the TLS material of <c>pbx/make-certs.sh</c> exists.</summary>
    public static bool HasTestCa => File.Exists(Path.Combine(PbxEnvironment.CertificateDirectory(), "ca.crt"));

    public SipListener Listener(SipTransportProtocol protocol) => Stack.Listeners.First(listener => listener.Protocol == protocol);

    /// <summary>A URI of this stack's listener (for the PBX to dial directly).</summary>
    public string Uri(string user, SipTransportProtocol protocol = SipTransportProtocol.Udp)
    {
        SipListener listener = Listener(protocol);
        string transport = protocol switch
        {
            SipTransportProtocol.Tcp => ";transport=tcp",
            SipTransportProtocol.Tls => ";transport=tls",
            _ => string.Empty
        };
        return $"sip:{user}@{listener.BoundEndPoint.Address}:{listener.BoundEndPoint.Port.ToString(CultureInfo.InvariantCulture)}{transport}";
    }

    /// <summary>Messages traced so far that match.</summary>
    public IEnumerable<SipTraceEntry> Find(SipTraceDirection direction, Func<string, bool> match) =>
        traces.Where(entry => entry.Direction == direction && entry.Error is null && match(entry.Text));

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
                throw new TimeoutException($"Stack '{Name}' saw no {what} within {timeout.TotalSeconds:0} s.");
            }

            await traced.WaitAsync(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250));
        }
    }

    /// <summary>Waits for the next incoming INVITE.</summary>
    public async Task<SipIncomingInvite> NextInviteAsync(TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            return await invites.Reader.ReadAsync(cancel.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Stack '{Name}' received no INVITE within {timeout.TotalSeconds:0} s.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Stack is not null)
        {
            await Stack.DisposeAsync();
        }
    }

    public static string StartLine(string text) => text.Length == 0 ? string.Empty : text[..Math.Max(0, text.IndexOf('\r') is var end and > 0 ? end : text.Length)];

    public static bool IsRequest(string text, string method) => text.StartsWith(method + " ", StringComparison.Ordinal);

    public static bool IsResponse(string text, int status, string cseqMethod) =>
        text.StartsWith($"SIP/2.0 {status.ToString(CultureInfo.InvariantCulture)} ", StringComparison.Ordinal) &&
        HeaderValues(text, "CSeq").Any(value => value.EndsWith(" " + cseqMethod, StringComparison.OrdinalIgnoreCase));

    /// <summary>The values of a header in a traced message (full and compact names; no folding in what the peers send).</summary>
    public static IEnumerable<string> HeaderValues(string text, string name, string? compact = null)
    {
        int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string head = end >= 0 ? text[..end] : text;
        foreach (string line in head.Split("\r\n").Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string key = line[..colon].Trim();
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase) || (compact is not null && key.Equals(compact, StringComparison.OrdinalIgnoreCase)))
            {
                yield return line[(colon + 1)..].Trim();
            }
        }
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
        // macOS needs the key in an exportable store for SslStream servers.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12, "hpd"), "hpd");
    }
}

/// <summary>
/// Reads a session's events in the background and lets a test wait for one. When the session ends it closes the call's media,
/// as an application must: a stream that goes on after the BYE may reach the PBX's next call on the same port, which then
/// hears two streams and locks onto neither.
/// </summary>
internal sealed class SessionMonitor
{
    private readonly ConcurrentQueue<SipSessionEvent> events = new();
    private readonly SemaphoreSlim arrived = new(0);
    private readonly Task reading;

    public SessionMonitor(SipInviteSession session, SipStackMediaHandler media)
    {
        Session = session;
        reading = Task.Run(async () =>
        {
            await foreach (SipSessionEvent item in session.ReadEventsAsync())
            {
                if (item is SipSessionEvent.Terminated)
                {
                    await media.DisposeAsync();
                }

                events.Enqueue(item);
                arrived.Release();
            }
        });
    }

    public SipInviteSession Session { get; }

    public IReadOnlyCollection<SipSessionEvent> Events => events;

    public async Task<T> WaitForAsync<T>(TimeSpan timeout, Func<T, bool>? match = null, string? what = null)
        where T : SipSessionEvent
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (events.OfType<T>().FirstOrDefault(e => match?.Invoke(e) ?? true) is { } found)
            {
                return found;
            }

            TimeSpan left = timeout - deadline.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                throw new TimeoutException($"No {what ?? typeof(T).Name} event within {timeout.TotalSeconds:0} s; events: {string.Join(", ", events.Select(Describe))}.");
            }

            await arrived.WaitAsync(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250));
        }
    }

    public Task<SipSessionEvent.Terminated> TerminatedAsync(TimeSpan timeout) => WaitForAsync<SipSessionEvent.Terminated>(timeout);

    public static string Describe(SipSessionEvent item) => item switch
    {
        SipSessionEvent.Provisional p => $"Provisional({p.Response.StatusCode})",
        SipSessionEvent.Connected => "Connected",
        SipSessionEvent.RemoteModified m => $"RemoteModified({m.Kind}, changed {m.BodyChanged})",
        SipSessionEvent.SessionRefreshed r => $"SessionRefreshed({r.Interval.TotalSeconds:0} s)",
        SipSessionEvent.Terminated t => $"Terminated({t.Termination.Cause}, {t.Termination.EndedBy}, {t.Termination.StatusCode})",
        _ => item.GetType().Name
    };
}

/// <summary>Audio checks over a <see cref="SipStackMediaHandler"/>'s RTP session.</summary>
internal static class StackAudio
{
    public const double EchoTone = 1020;
    public const short EchoAmplitude = 8000;

    /// <summary>Sends a tone and measures the echo's median SNR over 3 s (the T-S5 measurement).</summary>
    public static async Task<double> MeasureEchoSnrAsync(SipStackMediaHandler media, CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = ToneAnalysis.SendToneAsync(media.Pipeline.OutboundAudio!, EchoTone, sending.Token, EchoAmplitude);
        await media.Inbound.WaitForToneAsync(EchoTone, TimeSpan.FromSeconds(10), cancellationToken);
        media.Inbound.Clear();
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        short[] recording = media.Inbound.Snapshot();
        await sending.CancelAsync();
        await sends;
        List<double> windows = ToneAnalysis.WindowSnrs(recording, media.Inbound.SampleRate, EchoTone, EchoAmplitude);
        Assert.True(windows.Count >= 10, $"The echo carried the tone in only {windows.Count} of the 200 ms windows of {recording.Length} samples.");
        return ToneAnalysis.Median(windows);
    }

    /// <summary>Sends a tone until it comes back (or 10 s pass).</summary>
    public static async Task<bool> HearsEchoAsync(SipStackMediaHandler media, double frequency, CancellationToken cancellationToken)
    {
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sends = ToneAnalysis.SendToneAsync(media.Pipeline.OutboundAudio!, frequency, sending.Token);
        bool heard = await media.Inbound.WaitForToneAsync(frequency, TimeSpan.FromSeconds(10), cancellationToken);
        await sending.CancelAsync();
        await sends;
        return heard;
    }
}

/// <summary>Builders for the URIs and addresses the scenarios use.</summary>
internal static class PbxUris
{
    public static SipUri Parse(string text) => SipUri.Parse(text);

    public static SipNameAddress Address(string uri, string? display = null) =>
        SipNameAddress.Parse(display is null ? $"<{uri}>" : $"\"{display}\" <{uri}>");

    public static string Host(IPAddress address) => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();

    /// <summary><c>sip:user@host:port</c> with an optional transport parameter.</summary>
    public static SipUri At(string user, IPAddress host, int port, string? transport = null, bool secure = false) =>
        SipUri.Parse($"{(secure ? "sips" : "sip")}:{user}@{Host(host)}:{port.ToString(CultureInfo.InvariantCulture)}{(transport is null ? string.Empty : ";transport=" + transport)}");

    /// <summary><c>sip:host:port</c> (a registrar or proxy) with an optional transport parameter.</summary>
    public static SipUri Server(IPAddress host, int port, string? transport = null) =>
        SipUri.Parse($"sip:{Host(host)}:{port.ToString(CultureInfo.InvariantCulture)}{(transport is null ? string.Empty : ";transport=" + transport)}");
}
