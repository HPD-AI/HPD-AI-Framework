#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Bridge call: the server pairs two browser callers and connects them with AudioBridge.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/bridge-call.cs
//
// Then open http://localhost:5206/ in two Chrome tabs and click Call in each. The first caller
// waits; when the second connects, AudioBridge forwards each caller's audio to the other,
// converting the sample rate and channel count when the two calls negotiated different codecs.
// With both tabs on one machine, each tab plays the other tab's microphone, which is the same
// microphone, so wear headphones. Hang up one tab and the bridge hangs up the other call too.
// A third caller waits for the next caller.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/place-a-call, /getting-started/work-with-audio, /guides/multiple-endpoints

using HPD.Audio.Bridging;
using HPD.Audio.Calls;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5206");
builder.Services.AddWebRtcAudioCalls();
var app = builder.Build();

var lobby = new Lobby();
await using var calls = new AudioCallHost(BridgeAsync);
await using var webrtc = new WebRtcAudioCallEndpoint(calls, RealtimeMediaDefaults.WebRtc);

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
app.Run();

async Task BridgeAsync(AudioCall call, CancellationToken ct)
{
    try
    {
        await call.WaitForConnectedAsync(ct);
    }
    catch (AudioCallException exception)
    {
        Console.WriteLine($"Call not connected: {exception.Reason}");
        return;
    }

    if (lobby.Join(call) is not { } partner)
    {
        // The first caller waits. The second caller's handler runs the bridge, which hangs up this
        // call when the partner leaves; returning earlier would end this call.
        Console.WriteLine("Caller connected: waiting for a partner");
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

    Console.WriteLine("Second caller connected: bridged");
    try
    {
        // Completion completes when either caller hangs up, after the bridge hangs up the other.
        await using var bridge = AudioBridge.Start(partner, call);
        await bridge.Completion;

        AudioBridgeStatistics stats = bridge.Statistics;
        string who = ReferenceEquals(bridge.EndedBy, call) ? "Second" : "First";
        Console.WriteLine($"{who} caller left: bridge ended ({stats.FirstToSecondFrames} and {stats.SecondToFirstFrames} frames forwarded, {stats.DroppedForLatency} dropped for latency)");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Bridge failed: {exception.Message}");
    }
}

// Holds at most one waiting caller. The next caller pairs with it; a caller after that waits
// for the one after. One lock keeps pairing and leaving consistent.
sealed class Lobby
{
    private readonly Lock gate = new();
    private AudioCall? waiting;

    // Returns the waiting caller to bridge with, or null when this caller now waits.
    public AudioCall? Join(AudioCall call)
    {
        lock (gate)
        {
            if (waiting is { End: null } other)
            {
                waiting = null;
                return other;
            }

            waiting = call;
            return null;
        }
    }

    public void Leave(AudioCall call)
    {
        lock (gate)
        {
            if (waiting == call)
            {
                waiting = null;
            }
        }
    }
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Bridge call</title>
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
