#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>The peers a <see cref="PbxFactAttribute"/> test runs against (combinable).</summary>
[Flags]
public enum PbxKind
{
    /// <summary>Asterisk (pjsip), from <c>pbx/docker-compose.yml</c>.</summary>
    Asterisk = 1,

    /// <summary>FreeSWITCH (mod_sofia), from <c>pbx/docker-compose.yml</c>.</summary>
    FreeSwitch = 2,

    /// <summary>Kamailio (proxy and registrar, with Asterisk behind it), from <c>pbx/docker-compose.yml</c>.</summary>
    Kamailio = 4,

    /// <summary>Either PBX (the T-S5 media tests, which need a user agent peer).</summary>
    Pbx = Asterisk | FreeSwitch,

    /// <summary>Any peer.</summary>
    Any = Asterisk | FreeSwitch | Kamailio
}

/// <summary>
/// The local PBX the interop tests use, from environment variables (see <c>Interop/README.md</c>):
/// <c>HPD_PBX</c> (<c>asterisk</c>, <c>freeswitch</c>, or <c>kamailio</c>), <c>HPD_PBX_HOST</c> (default 127.0.0.1),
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
        AsteriskSipPort = Port("HPD_PBX_ASTERISK_SIP_PORT", 5060);
        AsteriskTlsPort = Port("HPD_PBX_ASTERISK_TLS_PORT", 5061);
        AmiPort = Port("HPD_PBX_AMI_PORT", 5038);
        FreeSwitchSipPort = Port("HPD_PBX_FREESWITCH_SIP_PORT", 5080);
        FreeSwitchTlsPort = Port("HPD_PBX_FREESWITCH_TLS_PORT", 5081);
        FreeSwitchAuthPort = Port("HPD_PBX_FREESWITCH_AUTH_PORT", 5090);
        EslPort = Port("HPD_PBX_ESL_PORT", 8022);
        KamailioSipPort = Port("HPD_PBX_KAMAILIO_SIP_PORT", 5066);
        KamailioSha512Port = Port("HPD_PBX_KAMAILIO_SHA512_PORT", 5067);
        KamailioTlsPort = Port("HPD_PBX_KAMAILIO_TLS_PORT", 5069);
        KamailioRpcPort = Port("HPD_PBX_KAMAILIO_RPC_PORT", 8090);
        DnsPort = Port("HPD_PBX_DNS_PORT", 15353);
        (int sip, int control) = kind switch
        {
            PbxKind.Asterisk => (AsteriskSipPort, AmiPort),
            PbxKind.FreeSwitch => (FreeSwitchSipPort, EslPort),
            _ => (KamailioSipPort, KamailioRpcPort)
        };
        SipPort = Port("HPD_PBX_SIP_PORT", sip);
        // Asterisk selects the advertised address per transport (port 5062); FreeSWITCH per call, in the 'latch' extension.
        LatchSipPort = Port("HPD_PBX_LATCH_SIP_PORT", kind == PbxKind.Asterisk ? 5062 : SipPort);
        ControlPort = Port("HPD_PBX_CONTROL_PORT", control);
        LocalSipPort = Port("HPD_PBX_LOCAL_SIP_PORT", 5070);
        MediaAddress = Get("HPD_PBX_MEDIA_ADDRESS") is { } media ? IPAddress.Parse(media) : DiscoverOutwardAddress();
        ExpectNat = Get("HPD_PBX_EXPECT_NAT") != "0";
        AmiUser = Get("HPD_PBX_AMI_USER") ?? "hpd";
        AmiSecret = Get("HPD_PBX_AMI_SECRET") ?? "hpd-interop";
        EslPassword = Get("HPD_PBX_ESL_PASSWORD") ?? "ClueCon";
    }

    public PbxKind Kind { get; }

    public string Name => Kind switch
    {
        PbxKind.Asterisk => "asterisk",
        PbxKind.FreeSwitch => "freeswitch",
        _ => "kamailio"
    };

    /// <summary>Gets the compose container of the peer under test.</summary>
    public string Container => "hpd-interop-" + Name;

    public IPAddress Host { get; }

    public int SipPort { get; }

    public int LatchSipPort { get; }

    public int ControlPort { get; }

    public int LocalSipPort { get; }

    public int AsteriskSipPort { get; }

    public int AsteriskTlsPort { get; }

    public int AmiPort { get; }

    public int FreeSwitchSipPort { get; }

    public int FreeSwitchTlsPort { get; }

    /// <summary>Gets the FreeSWITCH profile that challenges calls (auth-calls) and runs session timers and 100rel.</summary>
    public int FreeSwitchAuthPort { get; }

    public int EslPort { get; }

    public int KamailioSipPort { get; }

    public int KamailioTlsPort { get; }

    /// <summary>Gets the Kamailio that challenges with SHA-512-256 (RFC 8760).</summary>
    public int KamailioSha512Port { get; }

    public int KamailioRpcPort { get; }

    /// <summary>Gets the CoreDNS port (UDP and TCP) serving the zone <c>hpd.test</c>.</summary>
    public int DnsPort { get; }

    /// <summary>Gets the TLS port of the PBX under test (Asterisk or FreeSWITCH).</summary>
    public int TlsPort => Kind switch
    {
        PbxKind.FreeSwitch => FreeSwitchTlsPort,
        PbxKind.Kamailio => KamailioTlsPort,
        _ => AsteriskTlsPort
    };

    /// <summary>The address advertised in Via, Contact, and SDP: the PBX container must be able to reach it.</summary>
    public IPAddress MediaAddress { get; }

    public bool ExpectNat { get; }

    public string AmiUser { get; }

    public string AmiSecret { get; }

    public string EslPassword { get; }

    public IPEndPoint Sip => new(Host, SipPort);

    public IPEndPoint LatchSip => new(Host, LatchSipPort);

    /// <summary>Gets the reason the PBX tests skip, or null when the environment is usable.</summary>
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

    /// <summary>The directory <c>pbx/make-certs.sh</c> writes the TLS material to: <c>Interop/pbx/certs</c> in the source tree.</summary>
    public static string CertificateDirectory([CallerFilePath] string thisFile = "") =>
        Environment.GetEnvironmentVariable("HPD_PBX_CERTS") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Path.GetDirectoryName(thisFile)!, "pbx", "certs");

    private static (PbxEnvironment?, string?) Load()
    {
        string? kindText = Get("HPD_PBX");
        if (kindText is null)
        {
            return (null, "No PBX; start one with `docker compose up -d` in Interop/pbx and set HPD_PBX=asterisk, freeswitch, or kamailio (see Interop/README.md).");
        }

        PbxKind? kind = kindText.ToLowerInvariant() switch
        {
            "asterisk" => PbxKind.Asterisk,
            "freeswitch" => PbxKind.FreeSwitch,
            "kamailio" => PbxKind.Kamailio,
            _ => null
        };

        if (kind is null)
        {
            return (null, $"HPD_PBX='{kindText}' is not 'asterisk', 'freeswitch', or 'kamailio'.");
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

        var environment = new PbxEnvironment(kind.Value, host);
        string? unreachable = Probe(environment, environment.Sip, environment.ControlPort, environment.Name);
        if (unreachable is null && kind == PbxKind.Kamailio)
        {
            // The Kamailio scenarios route calls to Asterisk behind it and originate through its AMI.
            unreachable = Probe(environment, new IPEndPoint(host, environment.AsteriskSipPort), environment.AmiPort, "asterisk");
        }

        return unreachable is null ? (environment, null) : (null, unreachable);
    }

    /// <summary>Returns null when <paramref name="sip"/> answers OPTIONS and <paramref name="controlPort"/> accepts a connection.</summary>
    internal static string? Probe(PbxEnvironment environment, IPEndPoint sip, int controlPort, string name)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            socket.ConnectAsync(new IPEndPoint(environment.Host, controlPort), connect.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return $"HPD_PBX={environment.Name} but the {name} control port {environment.Host}:{controlPort} does not accept connections ({ex.GetType().Name}); is Docker running and `docker compose up -d` done?";
        }

        ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { AdvertisedAddress = environment.MediaAddress });
        try
        {
            string uri = $"sip:echo@{SipWireMessage.FormatHost(sip.Address)}:{sip.Port.ToString(CultureInfo.InvariantCulture)}";
            SipWireMessage? response = peer.PingAsync(sip, uri, environment.Endpoint("hpd"), TimeSpan.FromSeconds(4))
                .GetAwaiter().GetResult();
            return response is null
                ? $"HPD_PBX={environment.Name} but {name} sent no SIP response to OPTIONS from {sip} within 4 s; is `docker compose up -d` done?"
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
    public PbxFactAttribute(PbxKind only = PbxKind.Pbx)
    {
        Skip = PbxSkip.Reason(only);
    }
}

/// <summary>A theory that runs only against a reachable local PBX (see <see cref="PbxEnvironment"/>).</summary>
public sealed class PbxTheoryAttribute : TheoryAttribute
{
    public PbxTheoryAttribute(PbxKind only = PbxKind.Pbx)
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

        return (only & environment.Kind) == 0
            ? $"This test runs against {only} only; HPD_PBX={environment.Name}."
            : null;
    }
}

/// <summary>
/// Controls the compose services: Asterisk AMI, the FreeSWITCH event socket, Kamailio JSON-RPC over HTTP, and the Docker
/// CLI (pause, stop). Credentials are the compose's local test values; nothing here prints them.
/// </summary>
internal static class PbxControl
{
    /// <summary>
    /// Asks the PBX to call <paramref name="target"/> with the given profile and connect the answered call to its echo.
    /// Asterisk: AMI <c>Originate</c> of <c>PJSIP/{profile}/{target}</c> to <c>Echo</c>. FreeSWITCH: <c>bgapi originate</c>
    /// on profile <c>hpd</c> with the channel variables in <paramref name="freeSwitchVariables"/> to <c>&amp;echo()</c>.
    /// </summary>
    public static async Task OriginateAsync(PbxEnvironment environment, string asteriskEndpoint, string freeSwitchVariables, string target, CancellationToken cancellationToken)
    {
        if (environment.Kind == PbxKind.FreeSwitch)
        {
            string variables = "origination_caller_id_number=pbx" + (freeSwitchVariables.Length > 0 ? "," + freeSwitchVariables : string.Empty);
            await EslBackgroundAsync(environment, $"originate {{{variables}}}sofia/hpd/{target} &echo()", cancellationToken);
            return;
        }

        await AmiOriginateAsync(environment, $"PJSIP/{asteriskEndpoint}/{target}", "Echo", null, cancellationToken);
    }

    /// <summary>AMI <c>Originate</c> of <paramref name="channel"/> to an application (asynchronous; returns once queued).</summary>
    public static async Task AmiOriginateAsync(PbxEnvironment environment, string channel, string application, string? data, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? variables = null)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Channel", channel),
            new("Application", application),
            new("Async", "true"),
            new("Timeout", "30000"),
            new("CallerID", "\"PBX\" <pbx>")
        };
        if (data is not null)
        {
            headers.Add(new("Data", data));
        }

        foreach (KeyValuePair<string, string> variable in variables ?? new Dictionary<string, string>())
        {
            headers.Add(new("Variable", $"{variable.Key}={variable.Value}"));
        }

        IReadOnlyList<Dictionary<string, string>> reply = await AmiActionAsync(environment, "Originate", headers, null, cancellationToken);
        if (!reply[0].TryGetValue("Response", out string? result) || result != "Success")
        {
            throw new InvalidOperationException($"AMI Originate failed: {string.Join(", ", reply[0])}");
        }
    }

    /// <summary>
    /// Runs one AMI action and returns its response block, followed by the event blocks of the action up to and including
    /// the one named <paramref name="completeEvent"/> (list actions such as <c>PJSIPShowContacts</c>).
    /// </summary>
    public static async Task<IReadOnlyList<Dictionary<string, string>>> AmiActionAsync(
        PbxEnvironment environment,
        string action,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        string? completeEvent,
        CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(environment.Host, environment.AmiPort, cancellationToken);
        await using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\r\n" };
        await reader.ReadLineAsync(cancellationToken); // "Asterisk Call Manager/x.y"
        await writer.WriteAsync($"Action: Login\r\nActionID: login\r\nUsername: {environment.AmiUser}\r\nSecret: {environment.AmiSecret}\r\nEvents: off\r\n\r\n");
        Dictionary<string, string> login = await ReadAmiBlockAsync(reader, "login", cancellationToken);
        if (!login.TryGetValue("Response", out string? loginResult) || loginResult != "Success")
        {
            throw new InvalidOperationException("AMI login failed.");
        }

        var text = new StringBuilder($"Action: {action}\r\nActionID: action\r\n");
        foreach (KeyValuePair<string, string> header in headers)
        {
            text.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        await writer.WriteAsync(text.Append("\r\n").ToString());
        var blocks = new List<Dictionary<string, string>> { await ReadAmiBlockAsync(reader, "action", cancellationToken) };
        if (completeEvent is not null && blocks[0].TryGetValue("Response", out string? response) && response == "Success")
        {
            while (true)
            {
                Dictionary<string, string> block = await ReadAmiBlockAsync(reader, "action", cancellationToken);
                blocks.Add(block);
                if (block.TryGetValue("Event", out string? name) && name == completeEvent)
                {
                    break;
                }
            }
        }

        await writer.WriteAsync("Action: Logoff\r\nActionID: logoff\r\n\r\n");
        return blocks;
    }

    /// <summary>Runs an Asterisk CLI command through AMI (<c>Command</c>) and returns its output.</summary>
    public static async Task<string> AsteriskCommandAsync(PbxEnvironment environment, string command, CancellationToken cancellationToken)
    {
        IReadOnlyList<Dictionary<string, string>> reply = await AmiActionAsync(environment, "Command", [new("Command", command)], null, cancellationToken);
        return string.Join("\n", reply[0].Where(pair => pair.Key.StartsWith("Output", StringComparison.Ordinal)).Select(pair => pair.Value));
    }

    /// <summary>
    /// Gets the contact URIs Asterisk holds for an address of record (AMI <c>PJSIPShowContacts</c>: one <c>ContactList</c>
    /// event per contact, named <c>{aor};@{hash}</c>; an empty table is an error response).
    /// </summary>
    public static async Task<IReadOnlyList<string>> AsteriskContactsAsync(PbxEnvironment environment, string aor, CancellationToken cancellationToken)
    {
        IReadOnlyList<Dictionary<string, string>> blocks = await AmiActionAsync(environment, "PJSIPShowContacts", [], "ContactListComplete", cancellationToken);
        return blocks
            .Where(block => block.TryGetValue("Event", out string? name) && name == "ContactList" &&
                            block.TryGetValue("ObjectName", out string? value) && value.StartsWith(aor + ";@", StringComparison.Ordinal))
            .Select(block => block.TryGetValue("Uri", out string? uri) ? uri : string.Empty)
            .ToList();
    }

    /// <summary>Runs a FreeSWITCH API command over the event socket and returns its output.</summary>
    public static async Task<string> EslApiAsync(PbxEnvironment environment, string command, CancellationToken cancellationToken)
    {
        (TcpClient client, StreamReader reader, StreamWriter writer) = await EslConnectAsync(environment, cancellationToken);
        using (client)
        using (reader)
        await using (writer)
        {
            await writer.WriteAsync($"api {command}\n\n");
            string reply = await ReadEslBlockAsync(reader, cancellationToken);
            int body = reply.IndexOf("\n\n", StringComparison.Ordinal);
            return body >= 0 ? reply[(body + 2)..] : reply;
        }
    }

    /// <summary>Runs a FreeSWITCH API command in the background (<c>bgapi</c>); returns once accepted.</summary>
    public static async Task EslBackgroundAsync(PbxEnvironment environment, string command, CancellationToken cancellationToken)
    {
        (TcpClient client, StreamReader reader, StreamWriter writer) = await EslConnectAsync(environment, cancellationToken);
        using (client)
        using (reader)
        await using (writer)
        {
            await writer.WriteAsync($"bgapi {command}\n\n");
            string reply = await ReadEslBlockAsync(reader, cancellationToken);
            if (!reply.Contains("+OK", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"bgapi {command.Split(' ')[0]} failed: {reply}");
            }
        }
    }

    /// <summary>Calls a Kamailio JSON-RPC method over HTTP (<c>/RPC</c>) and returns the <c>result</c> element.</summary>
    public static async Task<JsonElement> KamailioRpcAsync(PbxEnvironment environment, string method, CancellationToken cancellationToken, params string[] parameters)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        string body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":[" +
                      string.Join(",", parameters.Select(p => "\"" + p + "\"")) + "]}";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        string host = environment.Host.ToString();
        using HttpResponseMessage response = await http.PostAsync($"http://{host}:{environment.KamailioRpcPort}/RPC", content, cancellationToken);
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        using JsonDocument document = JsonDocument.Parse(text);
        if (document.RootElement.TryGetProperty("error", out JsonElement error))
        {
            // ul.lookup reports a missing address of record as an error (404 "AOR not found").
            return error.Clone();
        }

        return document.RootElement.GetProperty("result").Clone();
    }

    /// <summary>Gets the contact URIs Kamailio's location table holds for an address of record (<c>ul.lookup</c>).</summary>
    public static async Task<IReadOnlyList<string>> KamailioContactsAsync(PbxEnvironment environment, string aor, CancellationToken cancellationToken)
    {
        JsonElement result = await KamailioRpcAsync(environment, "ul.lookup", cancellationToken, "location", aor);
        var contacts = new List<string>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("Contacts", out JsonElement list))
        {
            foreach (JsonElement item in list.EnumerateArray())
            {
                JsonElement contact = item.TryGetProperty("Contact", out JsonElement wrapped) ? wrapped : item;
                if (contact.TryGetProperty("Address", out JsonElement address))
                {
                    contacts.Add(address.GetString() ?? string.Empty);
                }
            }
        }

        return contacts;
    }

    /// <summary>Runs the Docker CLI (<c>pause</c>, <c>unpause</c>, <c>stop</c>, <c>start</c>) on a compose container.</summary>
    public static async Task DockerAsync(string verb, string container, CancellationToken cancellationToken)
    {
        string docker = Environment.GetEnvironmentVariable("HPD_PBX_DOCKER") is { Length: > 0 } configured
            ? configured
            : File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker", "bin", "docker"))
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker", "bin", "docker")
                : "docker";
        using var process = Process.Start(new ProcessStartInfo(docker, [verb, container])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("The Docker CLI did not start.");
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {verb} {container} failed: {await process.StandardError.ReadToEndAsync(cancellationToken)}");
        }
    }

    private static async Task<(TcpClient, StreamReader, StreamWriter)> EslConnectAsync(PbxEnvironment environment, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        await client.ConnectAsync(environment.Host, environment.EslPort, cancellationToken);
        NetworkStream stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        await ReadEslBlockAsync(reader, cancellationToken); // Content-Type: auth/request
        await writer.WriteAsync($"auth {environment.EslPassword}\n\n");
        string auth = await ReadEslBlockAsync(reader, cancellationToken);
        if (!auth.Contains("+OK", StringComparison.Ordinal))
        {
            client.Dispose();
            throw new InvalidOperationException("Event socket authentication failed.");
        }

        return (client, reader, writer);
    }

    private static async Task<Dictionary<string, string>> ReadAmiBlockAsync(StreamReader reader, string actionId, CancellationToken cancellationToken)
    {
        while (true)
        {
            var block = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int output = 0;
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
                    string key = line[..colon].Trim();
                    // Command output repeats "Output:" once per line.
                    block[key == "Output" ? $"Output{output++:D4}" : key] = line[(colon + 1)..].Trim();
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
            text.Append('\n');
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
