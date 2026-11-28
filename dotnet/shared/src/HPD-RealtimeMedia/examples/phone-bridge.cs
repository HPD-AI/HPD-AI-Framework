#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj
#:project ../src/HPD-Audio.Carriers.Twilio/HPD-Audio.Carriers.Twilio.csproj

// Phone bridge: a phone call through Twilio and a browser call, connected with AudioBridge.
//
// You need a Twilio account with a voice number, and a public HTTPS tunnel to this server
// (for example `ngrok http 5211` or `cloudflared tunnel --url http://localhost:5211`):
//
//   export TWILIO_ACCOUNT_SID=AC...        # Twilio console, Account Info
//   export TWILIO_AUTH_TOKEN=...           # Twilio console, Account Info
//   export PUBLIC_URL=https://<your-tunnel-host>
//   export TWILIO_NUMBER=+1...             # optional: your Twilio number, to enable "Call my phone"
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/phone-bridge.cs
//
// In the Twilio console, set the number's voice webhook ("A call comes in") to
// POST {PUBLIC_URL}/phone/twilio. Open http://localhost:5211/ in Chrome and click Call, then dial
// the number from a phone. The browser and the phone hear each other; hang up on either side and
// the bridge hangs up the other. Keys pressed on the phone print on this console. With
// TWILIO_NUMBER set, the page also offers "Call my phone": Twilio dials the number you type, and
// the answered call joins the bridge the same way.
// Twilio signs each webhook over the public URL, so PUBLIC_URL must match the tunnel exactly;
// a mismatch shows as 403 responses in the tunnel's log.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
//   dotnet add package HPD-Audio.Carriers.Twilio
// Docs: /getting-started/answer-a-phone-call, /guides/bridge-calls, /guides/carrier-security

using HPD.Audio.Bridging;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using HPD.Audio.Carriers.Twilio;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

string? accountSid = Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID");
string? authToken = Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN");
string? publicUrl = Environment.GetEnvironmentVariable("PUBLIC_URL")?.TrimEnd('/');
string? twilioNumber = Environment.GetEnvironmentVariable("TWILIO_NUMBER");
if (accountSid is null || authToken is null || publicUrl is null)
{
    Console.WriteLine("Set TWILIO_ACCOUNT_SID, TWILIO_AUTH_TOKEN, and PUBLIC_URL; see the comment at the top of phone-bridge.cs.");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5211");
builder.Services.AddWebRtcAudioCalls();
var app = builder.Build();
app.UseWebSockets(); // Twilio's media streams arrive as WebSockets

var lobby = new Lobby();
await using var calls = new AudioCallHost(BridgeAsync);

// The browser leg feeds a phone in real time: the jitter buffer smooths its audio first.
await using var webrtc = new WebRtcAudioCallEndpoint(calls, RealtimeMediaDefaults.WebRtc with { JitterBuffer = new() });

TwilioCarrier? twilio = null;
app.MapGet("/", () => Results.Content(twilioNumber is null ? Page.Replace("<!--dial-->", "") : Page.Replace("<!--dial-->", DialForm), "text/html"));
app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
app.MapCarrierCalls(calls, "/phone", carriers => // POST /phone/twilio, its media socket, and /phone/twilio/status
{
    carriers.PublicBaseUrl = publicUrl;
    twilio = carriers.AddTwilio(new TwilioCarrierOptions { AccountSid = accountSid, AuthToken = authToken });
});
app.MapPost("/dial", async (HttpRequest request) =>
{
    // The number travels in the form body, not the URL, so it stays out of request logs.
    IFormCollection form = await request.ReadFormAsync();
    if (twilioNumber is null || form["to"].ToString() is not { Length: > 0 } to)
    {
        return Results.BadRequest();
    }

    TwilioOutboundCall placed = await twilio!.DialAsync(new TwilioDialRequest
    {
        To = to,
        From = twilioNumber,
        WebhookUrl = publicUrl + "/phone/twilio" // answered, the call posts here like an incoming one
    });
    Console.WriteLine($"Dialing: Twilio call {placed.CallSid} is {placed.Status}");
    return Results.Text(placed.Status);
});
app.Run();
return 0;

async Task BridgeAsync(AudioCall call, CancellationToken ct)
{
    string kind = call is CarrierAudioCall ? "Phone" : "Browser";
    try
    {
        await call.WaitForConnectedAsync(ct);
    }
    catch (AudioCallException exception)
    {
        Console.WriteLine($"{kind} call not connected: {exception.Reason}");
        return;
    }

    if (lobby.Join(call) is not { } partner)
    {
        // This call waits for a call of the other kind. That call's handler runs the bridge, which
        // hangs up this call when the partner leaves; returning earlier would end this call.
        Console.WriteLine($"{kind} call connected: waiting for the {(call is CarrierAudioCall ? "browser" : "phone")}");
        try
        {
            await call.WaitForEndAsync();
        }
        finally
        {
            lobby.Leave(call);
        }

        return;
    }

    Console.WriteLine($"{kind} call connected: bridged");
    AudioCall phone = call is CarrierAudioCall ? call : partner;
    AudioCall browser = call is CarrierAudioCall ? partner : call;
    var options = new AudioBridgeOptions
    {
        // Keep the digits here rather than forwarding them to the browser, and print them.
        Dtmf = AudioBridgeDtmf.Drop,
        DtmfReceived = (from, dtmf) => Console.WriteLine($"{(from == phone ? "Phone" : "Browser")} pressed {DtmfDigits.ToChar(dtmf.Digit)}")
    };
    try
    {
        // Returns when either side hangs up, after the bridge hangs up the other.
        await AudioBridge.RunAsync(phone, browser, options, ct);
        Console.WriteLine($"Bridge ended: phone {phone.End}, browser {browser.End}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Bridge failed: {exception.Message}");
    }
}

// Holds at most one waiting phone call and one waiting browser call. A call pairs with a waiting
// call of the other kind; otherwise it waits. One lock keeps pairing and leaving consistent.
sealed class Lobby
{
    private readonly Lock gate = new();
    private AudioCall? waitingPhone;
    private AudioCall? waitingBrowser;

    // Returns the waiting call of the other kind to bridge with, or null when this call now waits.
    public AudioCall? Join(AudioCall call)
    {
        bool isPhone = call is CarrierAudioCall;
        lock (gate)
        {
            ref AudioCall? other = ref isPhone ? ref waitingBrowser : ref waitingPhone;
            if (other is { End: null } partner)
            {
                other = null;
                return partner;
            }

            if (isPhone)
            {
                waitingPhone = call;
            }
            else
            {
                waitingBrowser = call;
            }

            return null;
        }
    }

    public void Leave(AudioCall call)
    {
        lock (gate)
        {
            if (waitingPhone == call)
            {
                waitingPhone = null;
            }

            if (waitingBrowser == call)
            {
                waitingBrowser = null;
            }
        }
    }
}

partial class Program
{
    const string DialForm = """
        <form id="dial"><input name="to" type="tel" placeholder="+15551234567" required> <button>Call my phone</button></form>
        """;

    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Phone bridge</title>
        <button id="call">Call</button> <button id="hangup" disabled>Hang up</button>
        <!--dial-->
        <audio id="remote" autoplay></audio>
        <pre id="log"></pre>
        <script type="module">
        const log = text => document.getElementById('log').textContent += text + '\n';
        let pc, pcId;

        document.getElementById('call').onclick = async () => {
          pc = new RTCPeerConnection();
          pc.onconnectionstatechange = () => log('connection: ' + pc.connectionState);
          pc.ontrack = event => {
            document.getElementById('remote').srcObject = event.streams[0] ?? new MediaStream([event.track]);
          };

          const microphone = await navigator.mediaDevices.getUserMedia({ audio: true });
          microphone.getTracks().forEach(track => pc.addTrack(track, microphone));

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
          log('pc_id: ' + pcId + '; now dial your Twilio number');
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

        document.getElementById('dial')?.addEventListener('submit', async event => {
          event.preventDefault();
          const response = await fetch('/dial', { method: 'POST', body: new FormData(event.target) });
          log(response.ok ? 'dialing: ' + await response.text() : 'dial failed: ' + response.status);
        });
        </script>
        """;
}
