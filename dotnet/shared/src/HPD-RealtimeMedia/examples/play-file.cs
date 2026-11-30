#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Play file: play a WAV file into each call, converted to the call's format, until the caller hangs up.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/play-file.cs [path/to/file.wav]
//
// Then open http://localhost:5204/ in Chrome and click Call. You hear the file on a loop. Without
// a path, the example plays a C-major arpeggio of generated tones. Files must be 16-bit PCM WAV,
// mono or stereo, at 8, 16, 24, 32, 44.1, or 48 kHz; the example refuses any other file at startup
// with the reason, such as "24-bit PCM WAV is not supported; only 16-bit PCM is."
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/play-audio, /getting-started/work-with-audio, /concepts/audio-frames

using HPD.Audio.Calls;
using HPD.Audio.Primitives;

string? file = args.ElementAtOrDefault(0);
if (file is not null)
{
    try
    {
        // Opening reads the header, so an unsupported file fails here rather than in a call.
        await using var wav = new WavAudioSource(file);
        if (wav.Format.SampleRate is not (8000 or 16000 or 24000 or 32000 or 44100 or 48000))
        {
            throw new NotSupportedException($"{wav.Format.SampleRate} Hz is not a rate calls play; use 8, 16, 24, 32, 44.1, or 48 kHz.");
        }

        Console.WriteLine($"Playing {file}: {wav.Duration?.TotalSeconds:F1} s, {wav.Format.SampleRate} Hz, {wav.Format.ChannelCount} ch");
    }
    catch (Exception exception) when (exception is NotSupportedException or InvalidDataException or IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Cannot play {file}: {exception.Message}");
        return 1;
    }
}
else
{
    Console.WriteLine("Playing a generated arpeggio");
}

// No args here: the file path is ours, not ASP.NET Core configuration.
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls("http://localhost:5204");

builder.Services.AddAudioCalls(async (call, ct) =>
{
    Console.WriteLine($"Call connected; sending {call.OutboundAudio.PreferredFormat?.SampleRate} Hz, {call.OutboundAudio.PreferredFormat?.ChannelCount} ch");

    // Each playback returns once its audio played. It ends early with CallEnded when the caller hangs up.
    AudioPlaybackOutcome outcome = AudioPlaybackOutcome.Completed;
    while (outcome == AudioPlaybackOutcome.Completed)
    {
        outcome = file is null ? await PlayArpeggioAsync(call, ct) : await PlayFileAsync(call, file, ct);
    }

    Console.WriteLine($"Call ended: {call.End} {call.Failure}");
})
    .AddWebRtc();
var app = builder.Build();

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapAudioCalls();
app.Run();
return 0;

static async Task<AudioPlaybackOutcome> PlayFileAsync(AudioCall call, string path, CancellationToken ct)
{
    // A source plays once; open the file again for each loop.
    await using var wav = new WavAudioSource(path);
    return (await call.PlayAsync(wav, ct)).Outcome;
}

// C4 to C6 and back, half a second a note.
static async Task<AudioPlaybackOutcome> PlayArpeggioAsync(AudioCall call, CancellationToken ct)
{
    var format = new AudioFormat { SampleRate = 48000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
    foreach (double note in (double[])[261.63, 329.63, 392.00, 523.25, 659.25, 783.99, 1046.50, 783.99, 659.25, 523.25])
    {
        await using IAudioSource tone = AudioSources.Tone(note, format, TimeSpan.FromMilliseconds(500));
        if ((await call.PlayAsync(tone, ct)).Outcome is not AudioPlaybackOutcome.Completed and var outcome)
        {
            return outcome;
        }
    }

    return AudioPlaybackOutcome.Completed;
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Play file</title>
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
