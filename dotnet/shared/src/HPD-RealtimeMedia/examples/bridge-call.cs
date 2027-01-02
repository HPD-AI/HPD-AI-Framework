#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Bridge call: the server pairs two browser callers and joins them with CallBridge: voice, camera,
// and shared screen.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/bridge-call.cs
//
// Then open http://localhost:5206/ in two Chrome tabs and click Call in each. The first caller
// waits; when the second connects, each caller sees and hears the other. "Share screen" shows your
// screen to the other caller. With both tabs on one machine, each tab plays the other tab's
// microphone, which is the same microphone, so wear headphones. Hang up one tab and the bridge
// hangs up the other call too. A third caller waits for the next caller.
//
// A tab that loses its network is waited for, up to about 90 s, and comes back into the same bridge.
// Meanwhile the other caller stays connected and sees no picture. A reloaded tab is a new caller.
//
// The other page must ask for video. A server answers what a page offers and cannot add to it, so a
// camera is seen on the other side only if that page asked to receive video. Here both pages do,
// with `receiveVideo: true`. To a page that does not, no picture is passed or decoded.
//
// The page loads the client's built ES modules from the repository's client package, served at
// /client. Build them once: `npm install && npm run build` in typescript/hpd-realtime-media-client.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/bridge-calls, /getting-started/work-with-audio

using HPD.Calls;
using HPD.Calls.Bridging;
using HPD.RealtimeMedia;
using Microsoft.Extensions.FileProviders;

string client = Path.GetFullPath(Path.Combine(Here(), "..", "..", "..", "..", "..", "typescript", "hpd-realtime-media-client", "dist"));
if (!File.Exists(Path.Combine(client, "index.js")))
{
    Console.Error.WriteLine($"The browser client is not built: {client} has no index.js.");
    Console.Error.WriteLine($"Build it with: cd {Path.GetDirectoryName(client)} && npm install && npm run build");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5206");

var lobby = new Lobby();
builder.Services.AddCalls(BridgeAsync)
    // Video is off without this: VP8, with the bundled libvpx.
    .AddWebRtc(webrtc => webrtc with { Calls = RealtimeMediaDefaults.WebRtc with { Video = RealtimeMediaDefaults.Video } });
var app = builder.Build();

app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(client), RequestPath = "/client" });
app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapCalls(); // POST, PATCH, and DELETE /offer
app.Run();
return 0;

// Runs once each call connects.
async Task BridgeAsync(Call call, CancellationToken ct)
{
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
        await using var bridge = CallBridge.Start(partner, call);
        await bridge.Completion;

        CallBridgeStatistics stats = bridge.Statistics;
        string who = ReferenceEquals(bridge.EndedBy, call) ? "Second" : "First";
        Console.WriteLine($"{who} caller left: bridge ended");
        foreach ((string direction, CallBridgeDirectionStatistics passed) in
            new[] { ("first to second", stats.FirstToSecond), ("second to first", stats.SecondToFirst) })
        {
            Console.WriteLine($"  {direction}: {passed.Voice.Frames} voice frames, {passed.Camera.Frames} camera pictures, {passed.Screen.Frames} screen pictures");
        }
    }
    catch (Exception exception)
    {
        Console.WriteLine($"Bridge failed: {exception.Message}");
    }
}

static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

// Holds at most one waiting caller. The next caller pairs with it; a caller after that waits
// for the one after. One lock keeps pairing and leaving consistent.
sealed class Lobby
{
    private readonly Lock gate = new();
    private Call? waiting;

    // Returns the waiting caller to bridge with, or null when this caller now waits.
    public Call? Join(Call call)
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

    public void Leave(Call call)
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
        <button id="share" disabled>Share screen</button>
        <button id="hang-up" disabled>Hang up</button>
        <p>state: <span id="state">idle</span></p>
        <video id="self" autoplay muted playsinline width="240"></video>
        <video id="other" autoplay playsinline width="640"></video>
        <video id="screen" autoplay muted playsinline width="640"></video>
        <pre id="log"></pre>
        <script type="module">
        import { RealtimeCall, RealtimeMediaError } from '/client/index.js';

        const $ = id => document.getElementById(id);
        const log = text => $('log').textContent += text + '\n';
        const why = error => error instanceof RealtimeMediaError ? `${error.reason}: ${error.message}` : String(error);
        let call = null;

        function show(state) {
          $('state').textContent = state;
          if (state === 'failed' || state === 'closed') {
            $('call').disabled = false;
            $('share').disabled = true;
            $('hang-up').disabled = true;
          }
        }

        $('call').onclick = async () => {
          $('call').disabled = true;
          try {
            call = await RealtimeCall.connect({
              endpoint: '/offer',
              camera: true,
              receiveVideo: true,          // without it, the other caller's picture is not sent here
              videoElement: $('other'),    // their voice and camera
              screenElement: $('screen'),  // their shared screen
              on: {
                local: ({ kind, stream }) => { if (kind === 'video') $('self').srcObject = stream; },
                error: error => log(`error: ${why(error)}`),
              },
            });
          } catch (error) {
            $('call').disabled = false;
            return log(`refused: ${why(error)}`);
          }
          show(call.state);
          call.on('state', show);
          $('share').disabled = false;
          $('hang-up').disabled = false;
        };

        $('share').onclick = () => (call.localScreen ? call.stopScreenShare() : call.shareScreen())
          .catch(error => log(`screen: ${why(error)}`));

        $('hang-up').onclick = async () => {
          await call.close();
          show('closed');
        };
        </script>
        """;
}
