#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj
#:project ../src/HPD-Audio.Carriers.Twilio/HPD-Audio.Carriers.Twilio.csproj

// Native AOT: the echo server written for one native executable, with the slim host, and a check
// at startup that the published binary found its bundled libopus.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/native-aot.cs
//
// File-based apps publish as Native AOT by default, for the current machine's runtime identifier:
//   dotnet publish dotnet/shared/src/HPD-RealtimeMedia/examples/native-aot.cs
// The output lands in artifacts/native-aot/ beside this file; add `-o <dir>` to put it elsewhere.
// libopus is in runtimes/<rid>/native under that folder, so deploy the whole folder, then run:
//   dotnet/shared/src/HPD-RealtimeMedia/examples/artifacts/native-aot/native-aot
// It prints the libopus version first. Then open http://localhost:5210/ in Chrome and click Call.
// You hear yourself. On macOS, allow incoming connections if the firewall asks, or the call fails.
// Phone calls through Twilio reach the same echo at POST /phone/twilio when TWILIO_ACCOUNT_SID,
// TWILIO_AUTH_TOKEN, and PUBLIC_URL are set (see phone-bridge.cs for the tunnel and the webhook).
// Without them the carrier routes are still mapped, so the binary carries them, but they refuse
// every request: the placeholder account has a random auth token nobody can sign with.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/native-aot, /guides/containers

using System.Security.Cryptography;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using HPD.Audio.Carriers.Twilio;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

// Null means libopus did not load (for example, the binary was copied without it) and calls use PCMU.
Console.WriteLine($"libopus: {RealtimeMediaDefaults.OpusVersion ?? "not loaded; offering PCMU"}");

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://localhost:5210");
builder.Services.AddWebRtcAudioCallOpenApi();
var app = builder.Build();
app.UseWebSockets(); // carrier media streams arrive as WebSockets

await using var calls = new AudioCallHost(async (call, ct) =>
{
    try
    {
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine($"{(call is CarrierAudioCall ? "Phone" : "Browser")} call connected");
        while (await call.InboundAudio!.ReadAsync() is { HasFrame: true } read)
        {
            call.OutboundAudio!.TryWrite(read.Frame);
        }

        Console.WriteLine($"Call ended: {call.State} {call.Failure}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Call failed: {exception.GetType().Name}: {exception.Message}");
    }
});
await using var webrtc = new WebRtcAudioCallEndpoint(calls, RealtimeMediaDefaults.WebRtc);

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
app.MapOpenApi();                // /openapi/hpd-realtime-media-v2.json
app.MapCarrierCalls(calls, "/phone", carriers => // POST /phone/twilio, its media socket, and /phone/twilio/status
{
    carriers.PublicBaseUrl = Environment.GetEnvironmentVariable("PUBLIC_URL");
    carriers.AddTwilio(new TwilioCarrierOptions
    {
        AccountSid = Environment.GetEnvironmentVariable("TWILIO_ACCOUNT_SID") ?? "AC00000000000000000000000000000000",
        AuthToken = Environment.GetEnvironmentVariable("TWILIO_AUTH_TOKEN") ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
    });
});
app.Run();

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Echo call</title>
        <button id="call">Call</button>
        <audio id="remote" autoplay></audio>
        <pre id="log"></pre>
        <script type="module">
        const log = text => document.getElementById('log').textContent += text + '\n';
        let pc;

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
          log('pc_id: ' + body.pc_id);
          await pc.setRemoteDescription({ type: body.type, sdp: body.sdp });
        };
        </script>
        """;
}
