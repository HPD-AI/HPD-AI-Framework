#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Browser client: a page that calls with @hpd/realtime-media-client, restarts ICE by hand, and
// shows the client's stats() next to the server's own quality numbers for the same call.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/browser-client.cs
//
// Then open http://localhost:5208/ in Chrome and click Call. You hear yourself; the page shows the
// state, the pc_id, and once a second the round-trip time, loss, jitter, and codec. Restart ICE
// keeps the call and the echo going. The server prints a quality line every 5 seconds per call.
//
// The page loads the client's built ES modules from the repository's client package, served at
// /client. Build them once: `npm install && npm run build` in typescript/hpd-realtime-media-client.
// In your own app, install the client with `npm install @hpd/realtime-media-client` and bundle it.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /getting-started/call-from-the-browser, /clients/typescript/, /guides/restart-and-recovery,
// /guides/call-quality

using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.Extensions.FileProviders;

string client = Path.GetFullPath(Path.Combine(Here(), "..", "..", "..", "..", "..", "typescript", "hpd-realtime-media-client", "dist"));
if (!File.Exists(Path.Combine(client, "index.js")))
{
    Console.Error.WriteLine($"The browser client is not built: {client} has no index.js.");
    Console.Error.WriteLine($"Build it with: cd {Path.GetDirectoryName(client)} && npm install && npm run build");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5208");
builder.Services.AddWebRtcAudioCallOpenApi();
var app = builder.Build();

// A Sender Report every 2 seconds or so, instead of 5, so round-trip time shows up sooner.
WebRtcAudioCallOptions options = RealtimeMediaDefaults.WebRtc with
{
    RtcpInterval = TimeSpan.FromSeconds(2)
};

int callCount = 0;
await using var calls = new AudioCallHost(async (call, ct) =>
{
    int number = Interlocked.Increment(ref callCount);
    try
    {
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine($"call {number}: connected");
        using var stop = new CancellationTokenSource();
        Task quality = LogQualityAsync(number, (RtpAudioCall)call, TimeSpan.FromSeconds(5), stop.Token);
        try
        {
            // An ICE restart happens while this loop runs; frames keep arriving.
            while (await call.InboundAudio!.ReadAsync() is { HasFrame: true } read)
            {
                call.OutboundAudio!.TryWrite(read.Frame);
            }
        }
        finally
        {
            stop.Cancel();
            await quality;
        }

        Console.WriteLine($"call {number}: ended: {call.State} {call.Failure}");
    }
    catch (Exception exception)
    {
        Console.WriteLine($"call {number}: {exception.GetType().Name}: {exception.Message}");
    }
});
await using var webrtc = new WebRtcAudioCallEndpoint(calls, options);

app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(client), RequestPath = "/client" });
app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapWebRtcAudioCalls(webrtc); // POST, PATCH, and DELETE /offer
app.Run();
return 0;

static async Task LogQualityAsync(int number, RtpAudioCall call, TimeSpan every, CancellationToken cancellationToken)
{
    // The server's jitter is in RTP clock units; for Opus, PCMU, and PCMA the clock is the sample rate.
    int clockRate = call.OutboundAudio!.PreferredFormat!.Value.SampleRate;
    using var timer = new PeriodicTimer(every);
    try
    {
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            AudioCallStatistics statistics = call.Statistics;
            string rtt = statistics.RoundTripTime is { } time ? $"{time.TotalMilliseconds:F1} ms" : "none yet";
            string toBrowser = "no report yet";
            if (call.Session?.RemoteReceptionReport is { } report)
            {
                double lost = report.FractionLost / 256.0;
                double jitterMs = report.InterarrivalJitter * 1000.0 / clockRate;
                toBrowser = $"lost {lost:P1} ({report.CumulativePacketsLost} total), jitter {jitterMs:F1} ms, highest seq {report.ExtendedHighestSequenceNumberReceived}";
            }

            Console.WriteLine($"call {number}: rtt {rtt}; to browser: {toBrowser}; from browser: {statistics.ReceivedPackets} received, {statistics.DroppedPackets} dropped");
        }
    }
    catch (OperationCanceledException)
    {
    }
}

static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Browser client</title>
        <button id="call">Call</button>
        <button id="restart" disabled>Restart ICE</button>
        <button id="hang-up" disabled>Hang up</button>
        <p>state: <span id="state">idle</span>, pc_id: <span id="pc-id">none</span></p>
        <p id="stats">no stats yet</p>
        <pre id="log"></pre>
        <script type="module">
        import { RealtimeAudioCall, RealtimeMediaError } from '/client/index.js';

        const $ = id => document.getElementById(id);
        const log = text => $('log').textContent += text + '\n';
        const ms = seconds => seconds === undefined ? 'none yet' : `${(seconds * 1000).toFixed(1)} ms`;
        let call = null;
        let timer = null;

        function show(state) {
          $('state').textContent = state;
          if (state === 'failed' || state === 'closed') {
            clearInterval(timer);
            $('call').disabled = false;
            $('restart').disabled = true;
            $('hang-up').disabled = true;
          }
        }

        $('call').onclick = async () => {
          $('call').disabled = true;
          try {
            call = await RealtimeAudioCall.connect({ endpoint: '/offer' });
          } catch (error) {
            $('call').disabled = false;
            log(error instanceof RealtimeMediaError ? `refused: ${error.reason}: ${error.message}` : String(error));
            return;
          }
          show(call.state);
          call.on('state', show);
          call.on('error', error => log(`error: ${error.reason}: ${error.message}`));
          $('pc-id').textContent = call.pcId;
          $('restart').disabled = false;
          $('hang-up').disabled = false;
          timer = setInterval(async () => {
            const stats = await call.stats();
            $('stats').textContent =
              `rtt ${ms(stats.roundTripTime)}, lost ${stats.packetsLost ?? 0}, jitter ${ms(stats.jitter)}, codec ${stats.codec ?? 'none yet'}`;
          }, 1000);
        };

        $('restart').onclick = async () => {
          try {
            await call.restart();
            log('restart answered, pc_id ' + call.pcId);
          } catch (error) {
            log(error instanceof RealtimeMediaError ? `restart refused: ${error.reason}: ${error.message}` : String(error));
          }
        };

        $('hang-up').onclick = async () => {
          // close() sends nothing; the server's call ends when ICE consent expires.
          await call.close();
        };
        </script>
        """;
}
