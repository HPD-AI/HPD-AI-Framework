#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Dial and bridge: a browser call over WebRTC places a phone call with IAudioCallDialer and is
// bridged to it with AudioBridge. The same code dials a SIP address, a number through a SIP trunk,
// or a number through Twilio; the route comes from configuration.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/dial-and-bridge.cs
//
// Start sip-answer.cs first: by default each browser call dials sip:echo@127.0.0.1:5213, from this
// server's SIP endpoint on 127.0.0.1:5216. Open http://localhost:5215/ in Chrome, wear headphones,
// and click Call. The console prints "Browser call connected: dialing sip:echo@127.0.0.1:5213",
// "sip call connected: bridged", and you hear your own voice come back through the SIP call (the
// browser's Opus at 48 kHz and the SIP call's G.711 at 8 kHz are converted by the bridge). Keys on
// the page's keypad cross the bridge as DTMF: sip-answer prints them, and 1 2 3 # makes it send
// 123 back, which you hear as tones. Hang up on either side and the bridge hangs up the other. A
// call that fails ("Phone call failed: RemoteBusy", "NotFound", ...) ends the browser call.
//
// The call to place is configuration, here from environment variables:
//
//   Dial__To      whom each browser call dials: a SIP URI or an E.164 number (default sip:echo@127.0.0.1:5213)
//   Dial__From    caller ID: a number the route lets you present
//   Dial__Route   the route, when several can dial: sip, sip:<trunk>, or twilio
//
// To dial a phone through Twilio, add the Twilio section (and a public HTTPS tunnel to port 5215,
// as answer-phone-call.cs describes); Twilio places the call and its media stream joins the bridge:
//
//   export Twilio__AccountSid=AC... Twilio__AuthToken=... Twilio__PublicBaseUrl=https://<your-tunnel-host>
//   export Dial__Route=twilio Dial__To=+15551234567 Dial__From=+15557654321
//
// A SIP trunk works the same way with Sip__Trunks__0__... settings and Dial__Route=sip:<trunk>.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /getting-started/place-a-phone-call, /guides/bridge-calls, /reference/audio-call-dialer,
// /guides/choose-a-route

using System.Net;
using HPD.Audio.Bridging;
using HPD.Audio.Calls;
using HPD.RealtimeMedia.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5215");
IConfigurationSection sip = builder.Configuration.GetSection("Sip");
sip["Listen"] ??= "127.0.0.1:5216";
sip["Media:BindAddress"] ??= IPEndPoint.Parse(sip["Listen"]!).Address.ToString();

// One handler for every call: the browser's, and the phone call it places.
IAudioCallsBuilder calls = builder.Services.AddAudioCalls<Bridge>()

    // The browser leg feeds a phone call in real time: the jitter buffer smooths its audio first.
    .AddWebRtc(webrtc => webrtc with { Calls = webrtc.Calls with { JitterBuffer = new() } })
    .AddSip(sip);
if (builder.Configuration.GetSection("Twilio").Exists())
{
    calls.AddTwilio(builder.Configuration.GetSection("Twilio"));
}

var app = builder.Build();
app.UseWebSockets(); // Twilio's media stream is a WebSocket

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapAudioCalls(); // POST, PATCH, and DELETE /offer; with Twilio, POST /phone/twilio and its media socket
app.Run();

// Runs once each call connects, in a scope of its own.
sealed class Bridge(IAudioCallDialer dialer, IConfiguration configuration) : IAudioCallHandler
{
    public async Task HandleAsync(AudioCall call, CancellationToken ct)
    {
        if (call.Direction == AudioCallDirection.Outbound)
        {
            // The leg a browser call placed: that call's handler runs the bridge, which hangs up this
            // call when the browser leaves; returning earlier would end this call.
            await call.WaitForEndAsync(CancellationToken.None);
            return;
        }

        string to = configuration["Dial:To"] ?? "sip:echo@127.0.0.1:5213";
        Console.WriteLine($"Browser call connected: dialing {to}");
        AudioCall phone;
        try
        {
            // Admitted and connecting: the bridge waits for the answer.
            phone = await dialer.DialAsync(new AudioCallDialRequest { To = to, From = configuration["Dial:From"], Route = configuration["Dial:Route"] }, ct);
        }
        catch (Exception exception) when (exception is AudioCallException or ArgumentException)
        {
            Console.WriteLine($"Phone call not placed: {exception.Message}");
            return; // hangs up the browser call
        }

        _ = phone.WaitForConnectedAsync(ct).ContinueWith(
            connected => Console.WriteLine(connected.IsCompletedSuccessfully
                ? $"{phone.Route} call connected: bridged"
                : $"Phone call failed: {phone.Failure}"),
            TaskScheduler.Default);

        var options = new AudioBridgeOptions
        {
            // Each key crosses as DTMF: RFC 4733 from Chrome, then the phone route's own way, and back.
            Dtmf = AudioBridgeDtmf.ForwardWhenSupported,
            DtmfReceived = (leg, dtmf) => Console.WriteLine($"{(leg == call ? "Browser" : "Phone")} pressed {DtmfDigits.ToChar(dtmf.Digit)} (not forwarded)")
        };

        // Returns when either side hangs up, after hanging up the other. A phone call that fails
        // ends the bridge and the browser call.
        await AudioBridge.RunAsync(call, phone, options, ct);
        Console.WriteLine($"Bridge ended: browser {call.End}, phone {phone.End} {phone.Failure}");
    }
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Dial and bridge</title>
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
          // insertDTMF queues the key as RFC 4733 telephone-events; the bridge forwards them to the phone call.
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
