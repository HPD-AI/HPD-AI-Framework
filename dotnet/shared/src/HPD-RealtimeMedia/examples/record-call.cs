#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Record call: write each caller's audio to a WAV file, one file per call.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/record-call.cs
//
// Then open http://localhost:5203/ in Chrome, click Call, and speak. You hear nothing back. Close
// the tab: when the call ends (up to about 16 s later, when ICE consent expires), the server
// prints the recording's path and length.
// Recordings go to a recordings folder next to this file, as 16-bit PCM WAV at the call's sample
// rate and channel count (48000 Hz, 2 channels on an Opus call).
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
builder.WebHost.UseUrls("http://localhost:5203");
builder.Services.AddWebRtcAudioCalls();
var app = builder.Build();

string folder = Path.Combine(Here(), "recordings");

await using var calls = new AudioCallHost(async (call, ct) =>
{
    try
    {
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine("Call connected");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}.wav");
        TimeSpan duration = await RecordAsync(call.InboundAudio!, path);
        Console.WriteLine($"Call ended: {call.State} {call.Failure}");
        Console.WriteLine($"Recorded {duration.TotalSeconds:F1} s to {path}");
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

// Reads frames until the call ends, then returns the recorded duration.
static async Task<TimeSpan> RecordAsync(IAudioSource inbound, string path)
{
    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
    // The sizes are unknown until the call ends: write a placeholder header and patch it then.
    file.Write(new byte[WavHeaderSize]);

    AudioFormat format = inbound.Format;
    long dataBytes = 0;
    while (true)
    {
        AudioReadResult result = await inbound.ReadAsync();
        if (!result.HasFrame)
        {
            break; // The call ended.
        }

        AudioFrame frame = result.Frame;
        if (dataBytes == 0)
        {
            format = frame.Format;
        }
        else if (frame.Format.SampleRate != format.SampleRate || frame.Format.ChannelCount != format.ChannelCount)
        {
            continue; // A WAV file has one format.
        }

        // Frames are already 16-bit little-endian interleaved PCM: the WAV data layout.
        await file.WriteAsync(frame.Data);
        dataBytes += frame.Data.Length;
    }

    file.Position = 0;
    file.Write(WavHeader(format, dataBytes));
    return TimeSpan.FromSeconds((double)dataBytes / (format.SampleRate * format.ChannelCount * 2));
}

static byte[] WavHeader(AudioFormat format, long dataBytes)
{
    int blockAlign = format.ChannelCount * 2;
    byte[] header = new byte[WavHeaderSize];
    Span<byte> h = header;
    "RIFF"u8.CopyTo(h);
    BinaryPrimitives.WriteUInt32LittleEndian(h[4..], (uint)(36 + dataBytes));
    "WAVE"u8.CopyTo(h[8..]);
    "fmt "u8.CopyTo(h[12..]);
    BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 16);           // fmt chunk size
    BinaryPrimitives.WriteUInt16LittleEndian(h[20..], 1);            // PCM
    BinaryPrimitives.WriteUInt16LittleEndian(h[22..], (ushort)format.ChannelCount);
    BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)format.SampleRate);
    BinaryPrimitives.WriteUInt32LittleEndian(h[28..], (uint)(format.SampleRate * blockAlign)); // bytes per second
    BinaryPrimitives.WriteUInt16LittleEndian(h[32..], (ushort)blockAlign);
    BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 16);           // bits per sample
    "data"u8.CopyTo(h[36..]);
    BinaryPrimitives.WriteUInt32LittleEndian(h[40..], (uint)dataBytes);
    return header;
}

// The folder this file is in; the working directory is wherever dotnet run was started.
static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

partial class Program
{
    const int WavHeaderSize = 44;

    const string Page = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Record call</title>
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
