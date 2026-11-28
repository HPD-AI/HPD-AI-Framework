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
// Docs: /getting-started/work-with-audio, /concepts/audio-frames

using System.Buffers.Binary;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5202");
builder.Services.AddWebRtcAudioCalls();
var app = builder.Build();

await using var calls = new AudioCallHost(async (call, ct) =>
{
    try
    {
        // Frames written before the call connects are dropped.
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine("Call connected");
        using var stop = new CancellationTokenSource();
        Task tone = SendToneAsync(call.OutboundAudio!, 440, stop.Token);
        try
        {
            await MeasureLevelAsync(call.InboundAudio!);
        }
        finally
        {
            stop.Cancel();
            await tone;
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

static async Task SendToneAsync(IAudioSink sink, double frequency, CancellationToken cancellationToken)
{
    AudioFormat format = sink.PreferredFormat!.Value;
    int samples = format.SampleRate / 50; // 20 ms
    byte[] pcm = new byte[samples * format.ChannelCount * 2];
    long sample = 0;
    // Nothing paces the output for you: one 20 ms frame per 20 ms tick.
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    try
    {
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            // A running sample counter keeps the sine continuous across frames.
            for (int i = 0; i < samples; i++, sample++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * sample / format.SampleRate) * 8000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            // The frame is encoded during TryWrite, so the buffer can be reused.
            if (!sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }))
            {
                return;
            }
        }
    }
    catch (OperationCanceledException)
    {
    }
}

static async Task MeasureLevelAsync(IAudioSource inbound)
{
    double sumOfSquares = 0;
    long count = 0;
    int samplesThisSecond = 0;
    while (true)
    {
        AudioReadResult result = await inbound.ReadAsync();
        if (!result.HasFrame)
        {
            return; // The call ended.
        }

        AudioFrame frame = result.Frame;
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
