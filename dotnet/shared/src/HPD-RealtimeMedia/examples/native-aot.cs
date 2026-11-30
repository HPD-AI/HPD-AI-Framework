#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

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
// Phone calls through Twilio reach the same echo at POST /phone/twilio when Twilio__AccountSid,
// Twilio__AuthToken, and Twilio__PublicBaseUrl are set (see answer-phone-call.cs for the tunnel
// and the webhook). The configuration binds through the source generator, so it is trim-safe too.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/native-aot, /guides/configuration, /guides/containers

using HPD.Audio.Primitives;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.Hosting;

// Null means libopus did not load (for example, the binary was copied without it) and calls use PCMU.
Console.WriteLine($"libopus: {RealtimeMediaDefaults.OpusVersion ?? "not loaded; offering PCMU"}");

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls("http://localhost:5210");
IAudioCallsBuilder calls = builder.Services.AddAudioCalls(async (call, ct) =>
{
    Console.WriteLine($"Call connected on the {call.Route} route");
    await foreach (AudioFrame frame in call.ReadAudioAsync())
    {
        call.OutboundAudio.TryWrite(frame);
    }

    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddWebRtc(webrtc => webrtc with { OpenApi = true });
if (builder.Configuration.GetSection("Twilio").Exists())
{
    calls.AddTwilio(builder.Configuration.GetSection("Twilio"));
}

var app = builder.Build();
app.UseWebSockets(); // carrier media streams arrive as WebSockets

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapAudioCalls(); // POST, PATCH, and DELETE /offer; with Twilio, POST /phone/twilio, its media socket, and /phone/twilio/status
app.MapOpenApi();    // /openapi/hpd-realtime-media-v2.json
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
