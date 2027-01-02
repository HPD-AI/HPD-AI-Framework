#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Listen to a tab: an agent that hears what a shared browser tab plays, apart from the person's own voice.
//
// Video needs libvpx (HPD-Video.Codecs.Vpx.Native ships it), and a shared screen is video. Run:
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/listen-to-tab.cs
//
// Open http://localhost:5228/ in Chrome, click Call, then Share a tab, and choose a tab that plays something,
// with "Also share tab audio" on. Once a second the console prints how loud the tab is on the left and on the
// right, and how loud the person is:
//
//   tab -21 dB left, -24 dB right; voice -48 dB
//
// The two never mix: call.ScreenAudio is the tab, in stereo, and call.Audio the microphone. So an agent can
// transcribe a video that is being watched and still know what the person said about it. The pictures are not
// asked for, so the page sends none and the server decodes none.
//
// Chrome and Edge share a tab's sound. Firefox and Safari share the picture only: the agent then hears no tab.
//
// The page loads the client's built ES modules from the repository's client package, served at /client. Build
// them once: `npm install && npm run build` in typescript/hpd-realtime-media-client.

using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.RealtimeMedia;
using HPD.Video.Primitives;
using Microsoft.Extensions.FileProviders;

string client = Path.GetFullPath(Path.Combine(Here(), "..", "..", "..", "..", "..", "typescript", "hpd-realtime-media-client", "dist"));
if (!File.Exists(Path.Combine(client, "index.js")))
{
    Console.Error.WriteLine($"The browser client is not built: {client} has no index.js.");
    Console.Error.WriteLine($"Build it with: cd {Path.GetDirectoryName(client)} && npm install && npm run build");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5228");
builder.Services.AddCalls(ListenAsync)
    // The sound of a shared screen is on wherever video is on.
    .AddWebRtc(webrtc => webrtc with { Calls = RealtimeMediaDefaults.WebRtc with { Video = RealtimeMediaDefaults.Video } });
var app = builder.Build();

app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(client), RequestPath = "/client" });
app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapCalls(); // POST, PATCH, and DELETE /offer
app.Run();
return 0;

static async Task ListenAsync(Call call, CancellationToken ct)
{
    call.Screen.ReceiveRequest = VideoReceiveRequest.Paused;

    var tab = new Meter();
    var voice = new Meter();
    Task[] reading = [MeasureAsync(call.ScreenAudio, tab, ct), MeasureAsync(call.Audio, voice, ct)];

    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    bool heard = false;
    while (call.End is null && await timer.WaitForNextTickAsync(ct))
    {
        // Null when nothing came in this second: nothing is shared, or the tab has no sound to share.
        if (tab.Take() is not var (left, right))
        {
            if (heard)
            {
                Console.WriteLine("the tab is no longer heard");
            }

            heard = false;
            continue;
        }

        heard = true;
        string said = voice.Take() is var (level, _) ? $"{level:F0} dB" : "off";
        Console.WriteLine($"tab {left:F0} dB left, {right:F0} dB right; voice {said}");
    }

    await Task.WhenAll(reading);
}

// Reads one sound of the call until the call ends. A speech recognizer would take the frames here.
static async Task MeasureAsync(CallAudio audio, Meter meter, CancellationToken ct)
{
    await foreach (AudioFrame frame in audio.ReadAsync(ct))
    {
        meter.Add(MemoryMarshal.Cast<byte, short>(frame.Data.Span), frame.Format.ChannelCount);
    }
}

static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

// How loud each side was since it was last asked, in dB of full scale.
sealed class Meter
{
    private readonly Lock gate = new();
    private double left;
    private double right;
    private long samples;

    public void Add(ReadOnlySpan<short> pcm, int channels)
    {
        lock (gate)
        {
            for (int i = 0; i + channels <= pcm.Length; i += channels)
            {
                double first = pcm[i] / 32768.0;
                double last = pcm[i + channels - 1] / 32768.0;
                left += first * first;
                right += last * last;
                samples++;
            }
        }
    }

    public (double Left, double Right)? Take()
    {
        lock (gate)
        {
            if (samples == 0)
            {
                return null;
            }

            (double, double) level = (Decibels(left / samples), Decibels(right / samples));
            (left, right, samples) = (0, 0, 0);
            return level;
        }
    }

    private static double Decibels(double power) => 10 * Math.Log10(Math.Max(power, 1e-9));
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Listen to a tab</title>
        <button id="call">Call</button>
        <button id="share" disabled>Share a tab</button>
        <button id="hang-up" disabled>Hang up</button>
        <p>state: <span id="state">idle</span></p>
        <pre id="log"></pre>
        <script type="module">
        import { RealtimeCall, RealtimeMediaError } from '/client/index.js';

        const $ = id => document.getElementById(id);
        const log = text => $('log').textContent += text + '\n';
        const why = error => error instanceof RealtimeMediaError ? `${error.reason}: ${error.message}` : String(error);
        let call = null, tabSound = false;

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
              on: {
                // The picture (screen) and the sound (screenAudio) of what is shared are told apart.
                local: ({ kind, stream }) => { if (kind === 'screenAudio') tabSound = !!stream; },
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

        // Asks for the tab's sound by itself; the person decides in the browser's dialog.
        $('share').onclick = () => (call.localScreen ? call.stopScreenShare() : call.shareScreen())
          .then(() => log(call.localScreen
            ? `shared, ${tabSound ? 'with its sound' : 'without sound: choose a tab and turn on its audio'}`
            : 'no longer shared'))
          .catch(error => log(`screen: ${why(error)}`));

        $('hang-up').onclick = async () => {
          await call.close();
          show('closed');
        };
        </script>
        """;
}
