#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Echo call: answer a call from Chrome and send the caller's voice straight back.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/echo-call.cs
//
// Then open http://localhost:5201/ in Chrome and click Call. Wear headphones: you hear your own
// voice a moment after you speak, and the server prints "Call connected".
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /getting-started/answer-a-browser-call

using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5201");
builder.Services.AddWebRtcAudioCallOpenApi();
var app = builder.Build();

await using var calls = new WebRtcAudioCallEndpoint(WebRtcAudioCallDefaults.Options, async call =>
{
    // The endpoint discards handler exceptions, so log them here.
    try
    {
        await call.WaitForConnectedAsync();
        Console.WriteLine("Call connected");
        while (true)
        {
            AudioReadResult frame = await call.InboundAudio!.ReadAsync();
            if (!frame.HasFrame)
            {
                Console.WriteLine($"Call ended: {call.State} {call.Failure}");
                return;
            }

            call.OutboundAudio!.TryWrite(frame.Frame);
        }
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Call ended: {call.State} {call.Failure} ({exception.Message})");
    }
});

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapWebRtcAudioCalls(calls); // POST and PATCH /offer
app.MapOpenApi();               // /openapi/hpd-realtime-media-v1.json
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
