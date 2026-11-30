#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Tone call: send your own audio, a 440 Hz tone, and measure the level of the caller's audio.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/tone-call.cs
//
// Then open http://localhost:5202/ in Chrome and click Call. You hear a steady 440 Hz tone, and
// the server prints a line a second such as "48000 Hz, 2 ch, level -21.7 dBFS"; the level rises
// when you speak.
// In your own app, reference the packages instead of the projects:
//   dotnet add package HPD-RealtimeMedia
//   dotnet add package HPD-RealtimeMedia.AspNetCore
// Docs: /guides/play-audio, /getting-started/work-with-audio, /concepts/audio-frames

using System.Buffers.Binary;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5202");

builder.Services.AddAudioCalls(async (call, ct) =>
{
    Console.WriteLine("Call connected");

    // PlayAsync paces the tone in real time and converts it to the call's format. A tone with no
    // duration plays until the call ends.
    await using IAudioSource tone = AudioSources.Tone(440, new AudioFormat { SampleRate = 48000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 });
    Task<AudioPlaybackResult> playing = call.PlayAsync(tone, ct);
    await MeasureLevelAsync(call);
    Console.WriteLine($"Call ended: {call.End} {call.Failure}; the tone played {(await playing).Played.TotalSeconds:F1} s");
})
    .AddWebRtc();
var app = builder.Build();

app.MapGet("/", () => Results.Content(Page, "text/html"));
app.MapAudioCalls();
app.Run();

// Prints the level of the caller's audio once a second until the call ends.
static async Task MeasureLevelAsync(AudioCall call)
{
    double sumOfSquares = 0;
    long count = 0;
    int samplesThisSecond = 0;
    await foreach (AudioFrame frame in call.ReadAudioAsync())
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        for (int offset = 0; offset < data.Length; offset += 2)
        {
            double value = BinaryPrimitives.ReadInt16LittleEndian(data[offset..]) / 32768.0;
            sumOfSquares += value * value;
            count++;
        }

        samplesThisSecond += frame.SamplesPerChannel;
        if (samplesThisSecond >= frame.Format.SampleRate)
        {
            double dbfs = 20 * Math.Log10(Math.Sqrt(sumOfSquares / count) + 1e-9);
            Console.WriteLine($"{frame.Format.SampleRate} Hz, {frame.Format.ChannelCount} ch, level {dbfs:F1} dBFS");
            sumOfSquares = 0;
            count = 0;
            samplesThisSecond = 0;
        }
    }
}

partial class Program
{
    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Tone call</title>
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
