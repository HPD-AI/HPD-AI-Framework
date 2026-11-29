#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// DTMF menu: read the keys a caller presses and answer with keys of your own.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/dtmf-ivr.cs
//
// Then open http://localhost:5212/ in Chrome, click Call, and press keys on the page's keypad. The
// browser sends each key as an RFC 4733 telephone-event; the server prints it, for example
// "1 (Rfc4733, 120 ms)". Press # to end an entry: the server reads the entry back to you as DTMF
// tones you hear in the browser, and prints "Entry 1234, sent back". * clears the entry.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/dtmf

using System.Text;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5212");
builder.Services.AddWebRtcAudioCalls();
var app = builder.Build();

await using var calls = new AudioCallHost(async (call, ct) =>
{
    try
    {
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine($"Call connected; the server can send DTMF: {call.CanSendDtmf}");
        var entry = new StringBuilder();

        // ReadDtmfAsync ends when the call closes. Each digit arrives once, when its key is released.
        await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(ct))
        {
            char key = DtmfDigits.ToChar(dtmf.Digit);
            Console.WriteLine($"{key} ({dtmf.Source}, {dtmf.Duration?.TotalMilliseconds:F0} ms)");
            switch (key)
            {
                case '#' when entry.Length > 0:
                    string digits = entry.ToString();
                    entry.Clear();
                    // Sent as RFC 4733 telephone-events; Chrome plays them as tones. Returns after the
                    // last digit's end packets went out.
                    await call.SendDtmfAsync(digits, TimeSpan.FromMilliseconds(120), ct);
                    Console.WriteLine($"Entry {digits}, sent back");
                    break;
                case '*':
                    entry.Clear();
                    Console.WriteLine("Entry cleared");
                    break;
                default:
                    entry.Append(key);
                    break;
            }
        }

        Console.WriteLine($"Call ended: {call.State} {call.Failure}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Call ended: {call.State} {call.Failure} ({exception.Message})");
    }
});
await using var webrtc = new WebRtcAudioCallEndpoint(calls, RealtimeMediaDefaults.WebRtc);

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapWebRtcAudioCalls(webrtc);
app.Run();

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>DTMF menu</title>
        <button id="call">Call</button>
        <div id="keypad" style="display:grid;grid-template-columns:repeat(3,3em);gap:.4em;margin:1em 0"></div>
        <audio id="remote" autoplay></audio>
        <pre id="log"></pre>
        <script type="module">
        const log = text => document.getElementById('log').textContent += text + '\n';
        let pc;
        let sender;

        for (const key of '123456789*0#') {
          const button = document.createElement('button');
          button.textContent = key;
          // insertDTMF queues the key as RFC 4733 telephone-events: 100 ms tone, 70 ms gap.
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
          log('pc_id: ' + body.pc_id);
          await pc.setRemoteDescription({ type: body.type, sdp: body.sdp });
        };
        </script>
        """;
}
