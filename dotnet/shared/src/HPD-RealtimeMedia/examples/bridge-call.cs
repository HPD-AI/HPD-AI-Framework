#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Bridge call: the server pairs two browser callers and forwards each one's audio to the other.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/bridge-call.cs
//
// Then open http://localhost:5206/ in two Chrome tabs and click Call in each. The first caller
// waits; when the second connects, each hears the other. With both tabs on one machine, each tab
// plays the other tab's microphone, which is the same microphone, so wear headphones. Hang up one
// tab and the server ends the other call too. A third caller waits for the next caller.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/place-a-call, /getting-started/work-with-audio, /guides/multiple-endpoints

using HPD.Audio.Calls;
using HPD.Audio.Primitives;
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

    Leg me = lobby.Join(call);
    bool warned = false;
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, me.Ended.Token);
    try
    {
        // Read until this caller hangs up, or until the partner's leg cancels ours.
        while (await call.InboundAudio!.ReadAsync(stop.Token) is { HasFrame: true } read)
        {
            if (me.Partner?.Call.OutboundAudio is not { } other)
            {
                continue; // Nobody to talk to yet: drop the audio.
            }

            // Both legs negotiate their own codec. Same codec, same format: pass the frame
            // through. Otherwise drop it; converting is beyond this example.
            AudioFormat from = read.Frame.Format;
            AudioFormat to = other.PreferredFormat!.Value;
            if (from.SampleRate != to.SampleRate || from.ChannelCount != to.ChannelCount)
            {
                if (!warned)
                {
                    Console.WriteLine($"Dropping audio: {from.SampleRate} Hz {from.ChannelCount} ch does not match {to.SampleRate} Hz {to.ChannelCount} ch");
                    warned = true;
                }

                continue;
            }

            other.TryWrite(read.Frame);
        }

        Console.WriteLine(call.Failure is { } reason ? $"Caller left: {reason}" : "Caller left");
    }
    catch (OperationCanceledException) when (me.Ended.IsCancellationRequested)
    {
        Console.WriteLine("Partner left, ending this call");
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine(call.Failure is { } reason ? $"Caller left: {reason}" : "Caller left");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Bridge failed: {exception.Message}");
    }
    finally
    {
        lobby.Leave(me); // Ends the partner's call too: its handler returns, and the host hangs up.
    }
}

// One caller in the bridge. Ended cancels the caller's read loop when the partner leaves.
sealed class Leg(AudioCall call)
{
    public AudioCall Call { get; } = call;
    public CancellationTokenSource Ended { get; } = new();
    public Leg? Partner { get; set; }
}

// Holds at most one waiting caller. The next caller pairs with it; a caller after that waits
// for the one after. One lock keeps pairing and leaving consistent.
sealed class Lobby
{
    private readonly Lock gate = new();
    private Leg? waiting;

    public Leg Join(AudioCall call)
    {
        var leg = new Leg(call);
        lock (gate)
        {
            if (waiting is { } other)
            {
                waiting = null;
                leg.Partner = other;
                other.Partner = leg;
                Console.WriteLine("Second caller connected: bridged");
            }
            else
            {
                waiting = leg;
                Console.WriteLine("Caller connected: waiting for a partner");
            }
        }

        return leg;
    }

    public void Leave(Leg leg)
    {
        Leg? partner;
        lock (gate)
        {
            leg.Ended.Cancel();
            if (waiting == leg)
            {
                waiting = null;
            }

            partner = leg.Partner;
        }

        partner?.Ended.Cancel();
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
