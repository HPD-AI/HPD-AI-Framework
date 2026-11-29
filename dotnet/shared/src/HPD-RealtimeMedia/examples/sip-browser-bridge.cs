#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// SIP browser bridge: a browser call over WebRTC, bridged to a SIP call. One handler runs both
// kinds of call: the browser's, and the SIP call it places.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/sip-browser-bridge.cs
//
// Start sip-answer.cs first: by default each browser call dials sip:echo@127.0.0.1:5213, from this
// server's SIP endpoint on 127.0.0.1:5216. Open http://localhost:5215/ in Chrome, wear headphones,
// and click Call. The console prints "Browser call connected: dialing sip:echo@127.0.0.1:5213",
// "SIP call connected: bridged", and you hear your own voice come back through the SIP call (the
// browser's Opus at 48 kHz and the SIP call's G.711 at 8 kHz are converted by the bridge). Keys on
// the page's keypad cross the bridge as DTMF: sip-answer prints them, and 1 2 3 # makes it send
// 123 back, which you hear as tones. Hang up on either side and the bridge hangs up the other. A
// SIP call that fails ("SIP call failed: remote_busy", "not_found", ...) ends the browser call.
//
// Settings come from the command line (--name value) or the environment:
//
//   --to      SIP_TO                  whom each browser call dials (default sip:echo@127.0.0.1:5213)
//   --trunk   SIP_TRUNK_ADDRESS       dial through a trunk: host[:port]; then --to may be a number
//   --from    SIP_FROM                caller ID for the trunk
//   --user    SIP_TRUNK_USER          user name for the trunk's digest challenges;
//             SIP_TRUNK_PASSWORD      its password (environment only)
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/sip-calls, /guides/sip-outbound-calls, /guides/bridge-calls

using System.Net;
using HPD.Audio.Bridging;
using HPD.Audio.Calls;
using HPD.Audio.Sip;
using HPD.Audio.WebRTC;
using HPD.Media.Sip;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

string to = Setting("to", "SIP_TO") ?? "sip:echo@127.0.0.1:5213";
string? trunkAddress = Setting("trunk", "SIP_TRUNK_ADDRESS");
string? from = Setting("from", "SIP_FROM");

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5215");
builder.Services.AddWebRtcAudioCalls();

// One host and one handler for both kinds of call. The SIP endpoint is a hosted service: it starts
// with the application and ends its calls when the application stops.
builder.Services.AddSingleton(services => new AudioCallHost((call, ct) => HandleAsync(call, services.GetRequiredService<SipEndpoint>(), ct)));
builder.Services.AddSipEndpoint(_ => new SipEndpointOptions
{
    Listeners =
    [
        new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 5216) },
        new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(IPAddress.Loopback, 5216) }
    ],
    Trunks = trunkAddress is null ? [] : [Trunk(trunkAddress)],
    Calls = RealtimeMediaDefaults.Sip with { BindAddress = IPAddress.Loopback }
});
var app = builder.Build();

// The browser leg feeds a phone call in real time: the jitter buffer smooths its audio first.
await using var webrtc = new WebRtcAudioCallEndpoint(app.Services.GetRequiredService<AudioCallHost>(), RealtimeMediaDefaults.WebRtc with { JitterBuffer = new() });

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
app.Run();
return 0;

async Task HandleAsync(AudioCall call, SipEndpoint sip, CancellationToken ct)
{
    if (call is SipAudioCall phone)
    {
        // The SIP leg a browser call placed: the browser call's handler runs the bridge, which hangs
        // up this call when the browser leaves; returning earlier would end this call.
        await phone.WaitForEndAsync(CancellationToken.None);
        Console.WriteLine($"SIP call ended: {phone.End} {phone.Failure}{(phone.Termination is { StatusCode: { } status } ? $" (SIP {status})" : "")}");
        return;
    }

    try
    {
        await call.WaitForConnectedAsync(ct);
    }
    catch (AudioCallException exception)
    {
        Console.WriteLine($"Browser call not connected: {exception.Reason}");
        return;
    }

    Console.WriteLine($"Browser call connected: dialing {to}");
    SipAudioCall placed;
    try
    {
        placed = await sip.PlaceCallAsync(new SipDialRequest { To = to, From = from }, ct);
    }
    catch (Exception exception) when (exception is AudioCallException or ArgumentException)
    {
        Console.WriteLine($"SIP call not placed: {exception.Message}");
        await call.HangUpAsync(cancellationToken: CancellationToken.None);
        return;
    }

    _ = placed.WaitForConnectedAsync(ct).ContinueWith(
        connected => Console.WriteLine(connected.IsCompletedSuccessfully
            ? "SIP call connected: bridged"
            : $"SIP call failed: {(connected.Exception?.GetBaseException() as AudioCallException)?.Reason}"),
        TaskScheduler.Default);

    var options = new AudioBridgeOptions
    {
        // Each key crosses as DTMF: RFC 4733 from Chrome, RFC 4733 to the SIP side, and back.
        Dtmf = AudioBridgeDtmf.ForwardWhenSupported,
        DtmfReceived = (leg, dtmf) => Console.WriteLine($"{(leg == call ? "Browser" : "SIP side")} pressed {DtmfDigits.ToChar(dtmf.Digit)} (not forwarded)")
    };
    try
    {
        // Waits for the SIP call to connect, then bridges; returns when either side hangs up, after
        // hanging up the other. A SIP call that fails ends the bridge and the browser call.
        await AudioBridge.RunAsync(call, placed, options, ct);
        Console.WriteLine($"Bridge ended: browser {call.End}, SIP {placed.End} {placed.Failure}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Bridge failed: {exception.Message}");
    }
}

SipTrunk Trunk(string address)
{
    string? user = Setting("user", "SIP_TRUNK_USER");
    return new SipTrunk
    {
        Name = "trunk",
        Outbound = new SipOutboundTrunk
        {
            Address = address,
            Credentials = user is null ? null : new SipCredentials { UserName = user, Password = Environment.GetEnvironmentVariable("SIP_TRUNK_PASSWORD") },
            Numbers = from is null ? [] : [from]
        }
    };
}

string? Setting(string name, string variable)
{
    int index = Array.IndexOf(args, "--" + name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : Environment.GetEnvironmentVariable(variable);
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>SIP browser bridge</title>
        <button id="call">Call</button> <button id="hangup" disabled>Hang up</button>
        <div id="keypad" style="display:grid;grid-template-columns:repeat(3,3em);gap:.4em;margin:1em 0"></div>
        <audio id="remote" autoplay></audio>
        <pre id="log"></pre>
        <script type="module">
        const log = text => document.getElementById('log').textContent += text + '\n';
        let pc, pcId, sender;

        for (const key of '123456789*0#') {
          const button = document.createElement('button');
          button.textContent = key;
          // insertDTMF queues the key as RFC 4733 telephone-events; the bridge forwards them to the SIP call.
          button.onclick = () => sender?.dtmf?.canInsertDTMF ? sender.dtmf.insertDTMF(key, 100, 70) : log('not connected');
          document.getElementById('keypad').append(button);
        }

        document.getElementById('call').onclick = async () => {
          pc = new RTCPeerConnection();
          pc.onconnectionstatechange = () => log('connection: ' + pc.connectionState);
          pc.ontrack = event => {
            document.getElementById('remote').srcObject = event.streams[0] ?? new MediaStream([event.track]);
          };

          const microphone = await navigator.mediaDevices.getUserMedia({ audio: true });
          microphone.getTracks().forEach(track => { sender = pc.addTrack(track, microphone); });

          await pc.setLocalDescription(await pc.createOffer());
          await new Promise(resolve => {
            if (pc.iceGatheringState === 'complete') return resolve();
            pc.onicegatheringstatechange = () => pc.iceGatheringState === 'complete' && resolve();
            setTimeout(resolve, 1000);
          });

          const response = await fetch('/offer', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ sdp: pc.localDescription.sdp, type: 'offer', pc_id: null }),
          });
          const body = await response.json();
          if (!response.ok) return log(`refused (${response.status}): ${body.reason}: ${body.detail}`);
          pcId = body.pc_id;
          log('pc_id: ' + pcId);
          await pc.setRemoteDescription({ type: body.type, sdp: body.sdp });
          document.getElementById('hangup').disabled = false;
        };

        document.getElementById('hangup').onclick = async () => {
          await fetch('/offer', {
            method: 'DELETE',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ pc_id: pcId }),
          });
          pc.close();
          document.getElementById('hangup').disabled = true;
          log('hung up');
        };
        </script>
        """;
}
