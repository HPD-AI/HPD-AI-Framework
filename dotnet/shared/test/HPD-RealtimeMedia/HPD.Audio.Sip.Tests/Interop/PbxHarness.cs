#nullable enable

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>The PBX a <see cref="PbxFactAttribute"/> test runs against.</summary>
public enum PbxKind
{
    /// <summary>Either PBX.</summary>
    Any = 0,

    /// <summary>Asterisk (pjsip), from <c>pbx/docker-compose.yml</c>.</summary>
    Asterisk = 1,

    /// <summary>FreeSWITCH (mod_sofia), from <c>pbx/docker-compose.yml</c>.</summary>
    FreeSwitch = 2
}

/// <summary>
/// The local PBX the interop tests use, from environment variables (see <c>Interop/README.md</c>):
/// <c>HPD_PBX</c> (<c>asterisk</c> or <c>freeswitch</c>), <c>HPD_PBX_HOST</c> (default 127.0.0.1),
/// <c>HPD_PBX_SIP_PORT</c>, <c>HPD_PBX_LATCH_SIP_PORT</c>, <c>HPD_PBX_CONTROL_PORT</c>, <c>HPD_PBX_LOCAL_SIP_PORT</c>
/// (default 5070), <c>HPD_PBX_MEDIA_ADDRESS</c> (default: the address of the interface that routes outward),
/// <c>HPD_PBX_EXPECT_NAT</c> (default 1).
/// </summary>
internal sealed class PbxEnvironment
{
    private static readonly Lazy<(PbxEnvironment? Environment, string? SkipReason)> Current = new(Load);

    private PbxEnvironment(PbxKind kind, IPAddress host)
    {
        Kind = kind;
        Host = host;
        bool asterisk = kind == PbxKind.Asterisk;
        SipPort = Port("HPD_PBX_SIP_PORT", asterisk ? 5060 : 5080);
        // Asterisk selects the advertised address per transport (port 5062); FreeSWITCH per call, in the 'latch' extension.
        LatchSipPort = Port("HPD_PBX_LATCH_SIP_PORT", asterisk ? 5062 : SipPort);
        ControlPort = Port("HPD_PBX_CONTROL_PORT", asterisk ? 5038 : 8022);
        LocalSipPort = Port("HPD_PBX_LOCAL_SIP_PORT", 5070);
        MediaAddress = Get("HPD_PBX_MEDIA_ADDRESS") is { } media ? IPAddress.Parse(media) : DiscoverOutwardAddress();
        ExpectNat = Get("HPD_PBX_EXPECT_NAT") != "0";
        AmiUser = Get("HPD_PBX_AMI_USER") ?? "hpd";
        AmiSecret = Get("HPD_PBX_AMI_SECRET") ?? "hpd-interop";
        EslPassword = Get("HPD_PBX_ESL_PASSWORD") ?? "ClueCon";
    }

    public PbxKind Kind { get; }

    public string Name => Kind == PbxKind.Asterisk ? "asterisk" : "freeswitch";

    public IPAddress Host { get; }

    public int SipPort { get; }

    public int LatchSipPort { get; }

    public int ControlPort { get; }

    public int LocalSipPort { get; }

    /// <summary>The address advertised in Via, Contact, and SDP: the PBX container must be able to reach it.</summary>
    public IPAddress MediaAddress { get; }

    public bool ExpectNat { get; }

    public string AmiUser { get; }

    public string AmiSecret { get; }

    public string EslPassword { get; }

    public IPEndPoint Sip => new(Host, SipPort);

    public IPEndPoint LatchSip => new(Host, LatchSipPort);

    /// <summary>Gets the environment, or null with the reason the PBX tests skip.</summary>
    public static (PbxEnvironment? Environment, string? SkipReason) Get() => Current.Value;

    /// <summary>The From user that selects an endpoint profile: Asterisk identifies endpoints by it; FreeSWITCH ignores it.</summary>
    public string Endpoint(string profile) => Kind == PbxKind.Asterisk ? profile : "hpd";

    public string Uri(string extension, bool latch = false) =>
        $"sip:{extension}@{SipWireMessage.FormatHost(Host)}:{(latch ? LatchSipPort : SipPort).ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The URI the PBX dials to reach the test's UAS.</summary>
    public string CallbackUri =>
        $"sip:hpd@{SipWireMessage.FormatHost(MediaAddress)}:{LocalSipPort.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The directory captured PBX offers are written to: <c>Interop/captured</c> in the source tree.</summary>
    public static string CapturedSourceDirectory([CallerFilePath] string thisFile = "") =>
        Path.Combine(Path.GetDirectoryName(thisFile)!, "captured");

    private static (PbxEnvironment?, string?) Load()
    {
        string? kindText = Get("HPD_PBX");
        if (kindText is null)
        {
            return (null, "No PBX; start one with `docker compose up -d` in Interop/pbx and set HPD_PBX=asterisk or HPD_PBX=freeswitch (see Interop/README.md).");
        }

        PbxKind kind = kindText.ToLowerInvariant() switch
        {
            "asterisk" => PbxKind.Asterisk,
            "freeswitch" => PbxKind.FreeSwitch,
            _ => PbxKind.Any
        };

        if (kind == PbxKind.Any)
        {
            return (null, $"HPD_PBX='{kindText}' is not 'asterisk' or 'freeswitch'.");
        }

        string hostText = Get("HPD_PBX_HOST") ?? "127.0.0.1";
        IPAddress host;
        try
        {
            host = IPAddress.TryParse(hostText, out IPAddress? literal)
                ? literal
                : Dns.GetHostAddresses(hostText).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        catch (Exception ex)
        {
            return (null, $"HPD_PBX_HOST '{hostText}' does not resolve: {ex.Message}");
        }

        var environment = new PbxEnvironment(kind, host);
        string? unreachable = Probe(environment);
        return unreachable is null ? (environment, null) : (null, unreachable);
    }

    private static string? Probe(PbxEnvironment environment)
    {
        // Any SIP response to OPTIONS proves the PBX runs; the control port must accept a connection too.
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            socket.ConnectAsync(new IPEndPoint(environment.Host, environment.ControlPort), connect.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return $"HPD_PBX={environment.Name} but its control port {environment.Host}:{environment.ControlPort} does not accept connections ({ex.GetType().Name}); is Docker running and `docker compose up -d {environment.Name}` done?";
        }

        ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { AdvertisedAddress = environment.MediaAddress });
        try
        {
            SipWireMessage? response = peer.PingAsync(environment.Sip, environment.Uri("echo"), environment.Endpoint("hpd"), TimeSpan.FromSeconds(4))
                .GetAwaiter().GetResult();
            return response is null
                ? $"HPD_PBX={environment.Name} but no SIP response to OPTIONS from {environment.Sip} within 4 s; is `docker compose up -d {environment.Name}` done?"
                : null;
        }
        finally
        {
            peer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static int Port(string name, int fallback) =>
        int.TryParse(Get(name), NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is > 0 and < 65536 ? port : fallback;

    private static string? Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value.Trim() : null;

    private static IPAddress DiscoverOutwardAddress()
    {
        // Connecting a UDP socket sends nothing; it selects the interface that routes outward. Containers on Docker
        // Desktop and on a Linux bridge both reach the host at this address.
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            probe.Connect(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 9));
            if (probe.LocalEndPoint is IPEndPoint { Address: { } address } && !address.Equals(IPAddress.Any))
            {
                return address;
            }
        }
        catch (SocketException)
        {
        }

        return IPAddress.Loopback;
    }
}

/// <summary>A test that runs only against a reachable local PBX (see <see cref="PbxEnvironment"/>).</summary>
public sealed class PbxFactAttribute : FactAttribute
{
    public PbxFactAttribute(PbxKind only = PbxKind.Any)
    {
        Skip = PbxSkip.Reason(only);
    }
}

/// <summary>A theory that runs only against a reachable local PBX (see <see cref="PbxEnvironment"/>).</summary>
public sealed class PbxTheoryAttribute : TheoryAttribute
{
    public PbxTheoryAttribute(PbxKind only = PbxKind.Any)
    {
        Skip = PbxSkip.Reason(only);
    }
}

internal static class PbxSkip
{
    public static string? Reason(PbxKind only)
    {
        (PbxEnvironment? environment, string? reason) = PbxEnvironment.Get();
        if (environment is null)
        {
            return reason;
        }

        return only != PbxKind.Any && environment.Kind != only
            ? $"This test runs against {(only == PbxKind.Asterisk ? "Asterisk" : "FreeSWITCH")} only; HPD_PBX={environment.Name}."
            : null;
    }
}

/// <summary>Originates calls from the PBX toward the test's UAS: Asterisk AMI or the FreeSWITCH event socket.</summary>
internal static class PbxControl
{
    /// <summary>
    /// Asks the PBX to call <paramref name="target"/> with the given profile and connect the answered call to its echo.
    /// Asterisk: AMI <c>Originate</c> of <c>PJSIP/{profile}/{target}</c> to <c>Echo</c>. FreeSWITCH: <c>bgapi originate</c>
    /// on profile <c>hpd</c> with the channel variables in <paramref name="freeSwitchVariables"/> to <c>&amp;echo()</c>.
    /// </summary>
    public static async Task OriginateAsync(PbxEnvironment environment, string asteriskEndpoint, string freeSwitchVariables, string target, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(environment.Host, environment.ControlPort, cancellationToken);
        await using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
        if (environment.Kind == PbxKind.Asterisk)
        {
            await reader.ReadLineAsync(cancellationToken); // "Asterisk Call Manager/x.y"
            await writer.WriteAsync($"Action: Login\r\nActionID: login\r\nUsername: {environment.AmiUser}\r\nSecret: {environment.AmiSecret}\r\nEvents: off\r\n\r\n");
            Dictionary<string, string> login = await ReadAmiBlockAsync(reader, "login", cancellationToken);
            if (!login.TryGetValue("Response", out string? loginResult) || loginResult != "Success")
            {
                throw new InvalidOperationException($"AMI login failed: {string.Join(", ", login)}");
            }

            await writer.WriteAsync(
                "Action: Originate\r\nActionID: originate\r\n" +
                $"Channel: PJSIP/{asteriskEndpoint}/{target}\r\n" +
                "Application: Echo\r\nAsync: true\r\nTimeout: 30000\r\nCallerID: \"PBX\" <pbx>\r\n\r\n");
            Dictionary<string, string> originate = await ReadAmiBlockAsync(reader, "originate", cancellationToken);
            if (!originate.TryGetValue("Response", out string? result) || result != "Success")
            {
                throw new InvalidOperationException($"AMI Originate failed: {string.Join(", ", originate)}");
            }

            await writer.WriteAsync("Action: Logoff\r\nActionID: logoff\r\n\r\n");
        }
        else
        {
            await ReadEslBlockAsync(reader, cancellationToken); // Content-Type: auth/request
            await writer.WriteAsync($"auth {environment.EslPassword}\n\n");
            string auth = await ReadEslBlockAsync(reader, cancellationToken);
            if (!auth.Contains("+OK", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Event socket authentication failed: {auth}");
            }

            string variables = "origination_caller_id_number=pbx" + (freeSwitchVariables.Length > 0 ? "," + freeSwitchVariables : string.Empty);
            await writer.WriteAsync($"bgapi originate {{{variables}}}sofia/hpd/{target} &echo()\n\n");
            string reply = await ReadEslBlockAsync(reader, cancellationToken);
            if (!reply.Contains("+OK", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"bgapi originate failed: {reply}");
            }
        }
    }

    private static async Task<Dictionary<string, string>> ReadAmiBlockAsync(StreamReader reader, string actionId, CancellationToken cancellationToken)
    {
        while (true)
        {
            var block = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                string line = await reader.ReadLineAsync(cancellationToken) ?? throw new InvalidOperationException("AMI closed the connection.");
                if (line.Length == 0)
                {
                    break;
                }

                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    block[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
            }

            if (block.TryGetValue("ActionID", out string? id) && id == actionId)
            {
                return block;
            }
        }
    }

    private static async Task<string> ReadEslBlockAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        // Headers end with an empty line; a Content-Length body follows.
        var text = new StringBuilder();
        int length = 0;
        while (await reader.ReadLineAsync(cancellationToken) is { } line && line.Length > 0)
        {
            text.AppendLine(line);
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                length = int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            }
        }

        if (length > 0)
        {
            char[] body = new char[length];
            int read = 0;
            while (read < length)
            {
                int count = await reader.ReadAsync(body.AsMemory(read, length - read), cancellationToken);
                if (count == 0)
                {
                    break;
                }

                read += count;
            }

            text.Append(body, 0, read);
        }

        return text.ToString();
    }
}
