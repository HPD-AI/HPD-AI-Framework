#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj

// SIP answer: answer phone calls from a PBX, a SIP trunk, or a softphone, echo the caller, and run
// a DTMF menu.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-answer.cs
//
// With no trunk configured it listens on 127.0.0.1:5213 (UDP and TCP) and accepts calls from any
// SIP client on this machine, without a trunk. Call sip:echo@127.0.0.1:5213 from a softphone (or run
// sip-dial.cs): the console prints "Call from ... to sip:echo@127.0.0.1:5213 (no trunk)", then
// "Connected", and you hear yourself. Keys on the caller's keypad print as "Key 4 (Rfc4733)" (or
// SipInfo). Digits build an entry; # reads the entry back to the caller as DTMF and prints
// "Entry 1234, sent back"; * turns the echo off and on; 0 hangs up. Ctrl+C stops the endpoint and
// ends its calls.
//
// To take calls from a trunk or PBX instead, configure the trunk; the endpoint then accepts only
// calls that match it (403 for other sources, 404 for other numbers). Settings come from the
// command line (--name value) or the environment:
//
//   --listen  SIP_LISTEN            address to listen on (default 127.0.0.1; 0.0.0.0 for all)
//   --port    SIP_PORT              SIP port, UDP and TCP (default 5213)
//   --public  SIP_PUBLIC_ADDRESS    public IP address for Contact and SDP behind a one-to-one NAT
//   --sources SIP_TRUNK_SOURCES     addresses or CIDR blocks the trunk sends from, comma-separated
//   --numbers SIP_TRUNK_NUMBERS     called numbers to accept, comma-separated (default any)
//   --user    SIP_TRUNK_USER        user name the trunk must prove with digest authentication;
//             SIP_TRUNK_PASSWORD    its password (environment only)
//   --registrar SIP_REGISTRAR       register as a PBX extension instead, such as sip:pbx.example.com;
//             SIP_REGISTER_USER     the extension, SIP_REGISTER_PASSWORD its password (environment only)
//
// For example, a provider that sends from 203.0.113.0/24 to your public address:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-answer.cs -- --listen 0.0.0.0 \
//     --public 198.51.100.7 --sources 203.0.113.0/24 --numbers +15551234567
//
// Listening beyond localhost needs a trunk (sources, a digest user, or a registration); the
// example refuses to start without one.
// In your own app, reference the package instead of the project:
//   dotnet add package HPD-RealtimeMedia
// Docs: /guides/sip-calls, /reference/sip-endpoint, /reference/sip-trunks

using System.Net;
using System.Text;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia;

IPAddress listen = IPAddress.Parse(Setting("listen", "SIP_LISTEN") ?? "127.0.0.1");
int port = int.Parse(Setting("port", "SIP_PORT") ?? "5213");
IPAddress? publicAddress = Setting("public", "SIP_PUBLIC_ADDRESS") is { } text ? IPAddress.Parse(text) : null;
List<SipTrunk> trunks = Trunks();
if (trunks.Count == 0 && !IPAddress.IsLoopback(listen))
{
    Console.WriteLine("Listening beyond localhost needs a trunk: set --sources, --user, or --registrar; see the comment at the top of sip-answer.cs.");
    return 1;
}

await using var calls = new AudioCallHost(AnswerAsync);
var options = new SipEndpointOptions
{
    Listeners =
    [
        new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(listen, port), PublicHost = publicAddress?.ToString() },
        new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(listen, port), PublicHost = publicAddress?.ToString() }
    ],
    Trunks = trunks,

    // Without a trunk, any SIP client that reaches the listener may call: only on localhost.
    AcceptCallsWithoutTrunk = trunks.Count == 0,
    Calls = RealtimeMediaDefaults.Sip with { BindAddress = listen, AdvertisedAddress = publicAddress },
    IncomingCall = (incoming, _) =>
    {
        // Runs before the call is admitted, after the trunk, digest, and offer checks passed.
        string from = incoming.CallerNumber?.ToString() ?? incoming.Info.CallerUri.ToString();
        Console.WriteLine($"Call from {from} to {incoming.Info.CalledUri} ({incoming.Trunk?.Name ?? "no trunk"}, {incoming.Source.Protocol} from {incoming.Source.RemoteEndPoint})");
        return ValueTask.FromResult(SipCallDecision.Answer);
    }
};
await using var endpoint = new SipEndpoint(calls, options);
await endpoint.StartAsync();
Console.WriteLine($"Answering SIP calls on {listen}:{port} (UDP, TCP){(trunks.Count == 0 ? ", any caller on this machine" : $", trunk {trunks[0].Name}")}. Ctrl+C stops.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
try
{
    await Task.Delay(Timeout.Infinite, stop.Token);
}
catch (OperationCanceledException)
{
}

foreach (SipTrunkStatus status in endpoint.Trunks)
{
    Console.WriteLine($"Trunk {status.Name}: registration {status.RegistrationState?.ToString() ?? "none"}, {status.ActiveCalls} active calls");
}

return 0;

async Task AnswerAsync(AudioCall call, CancellationToken ct)
{
    var sip = (SipAudioCall)call;
    try
    {
        await call.WaitForConnectedAsync(ct);
    }
    catch (AudioCallException exception)
    {
        Console.WriteLine($"Call not connected: {exception.Reason}");
        return;
    }

    Console.WriteLine("Connected: you hear yourself; digits then # read them back, * toggles the echo, 0 hangs up");
    bool echo = true;

    // The echo: every inbound frame goes straight back out. Both endpoints use the call's PCM format.
    Task echoing = Task.Run(async () =>
    {
        try
        {
            while (true)
            {
                AudioReadResult read = await call.InboundAudio!.ReadAsync(ct);
                if (!read.HasFrame)
                {
                    return;
                }

                if (Volatile.Read(ref echo))
                {
                    call.OutboundAudio!.TryWrite(read.Frame);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }, CancellationToken.None);

    var entry = new StringBuilder();
    try
    {
        // ReadDtmfAsync ends when the call closes; a digit sent both as RFC 4733 and SIP INFO arrives once.
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(ct))
        {
            char key = DtmfDigits.ToChar(dtmf.Digit);
            Console.WriteLine($"Key {key} ({dtmf.Source})");
            switch (key)
            {
                case '#' when entry.Length > 0:
                    string digits = entry.ToString();
                    entry.Clear();
                    await call.SendDtmfAsync(digits, TimeSpan.FromMilliseconds(120), ct);
                    Console.WriteLine($"Entry {digits}, sent back");
                    break;
                case '*':
                    Volatile.Write(ref echo, !Volatile.Read(ref echo));
                    if (!Volatile.Read(ref echo))
                    {
                        await call.ClearOutboundAudioAsync(ct);
                    }

                    Console.WriteLine($"Echo {(Volatile.Read(ref echo) ? "on" : "off")}");
                    break;
                case '0':
                    await call.HangUpAsync(cancellationToken: ct);
                    break;
                case '#':
                    break;
                default:
                    entry.Append(key);
                    break;
            }
        }
    }
    catch (Exception exception) when (exception is OperationCanceledException or AudioCallException)
    {
        // The call ended, possibly while digits were being sent back.
    }

    await echoing;
    Console.WriteLine($"Call ended: {call.End} {call.Failure}{(sip.Termination is { StatusCode: { } status } ? $" (SIP {status})" : "")}");
}

List<SipTrunk> Trunks()
{
    string? sources = Setting("sources", "SIP_TRUNK_SOURCES");
    string? numbers = Setting("numbers", "SIP_TRUNK_NUMBERS");
    string? user = Setting("user", "SIP_TRUNK_USER");
    string? registrar = Setting("registrar", "SIP_REGISTRAR");
    if (registrar is not null)
    {
        // A PBX extension: register, and take the calls the PBX delivers to the registered contact.
        SipUri registrarUri = SipUri.Parse(registrar);
        string extension = Environment.GetEnvironmentVariable("SIP_REGISTER_USER") ?? throw new InvalidOperationException("Set SIP_REGISTER_USER.");
        return
        [
            new SipTrunk
            {
                Name = "pbx",
                Registration = new SipTrunkRegistration
                {
                    Registrar = registrarUri,
                    AddressOfRecord = new SipNameAddress(SipUri.Parse($"sip:{extension}@{registrarUri.Host}")),
                    Credentials = new SipCredentials { UserName = extension, Password = Environment.GetEnvironmentVariable("SIP_REGISTER_PASSWORD") ?? "" }
                }
            }
        ];
    }

    if (sources is null && user is null)
    {
        return [];
    }

    return
    [
        new SipTrunk
        {
            Name = "trunk",
            Inbound = new SipInboundTrunk
            {
                AllowedSources = sources is null ? [] : [.. sources.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(SipAddressRange.Parse)],
                Numbers = numbers is null ? [] : numbers.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                Authentication = user is null ? null : new SipCredentials { UserName = user, Password = Environment.GetEnvironmentVariable("SIP_TRUNK_PASSWORD") ?? "" }
            }
        }
    ];
}

string? Setting(string name, string variable)
{
    int index = Array.IndexOf(args, "--" + name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : Environment.GetEnvironmentVariable(variable);
}
