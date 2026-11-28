#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj
#:project ../src/HPD-RealtimeMedia.AspNetCore/HPD-RealtimeMedia.AspNetCore.csproj

// Play file: play a WAV file into each call, converted to the call's format, until the caller hangs up.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/play-file.cs [path/to/file.wav]
//
// Then open http://localhost:5204/ in Chrome and click Call. You hear the file on a loop. Without
// a path, the example plays a 5-second C-major arpeggio it generates. Only 16-bit PCM WAV files
// are read; the example refuses any other kind at startup.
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

Clip clip;
try
{
    clip = args.Length > 0 ? ReadWav(File.ReadAllBytes(args[0])) : ReadWav(Arpeggio());
}
catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Cannot play {args[0]}: {exception.Message}");
    return 1;
}

Console.WriteLine($"Playing {(args.Length > 0 ? args[0] : "a generated arpeggio")}: " +
    $"{(double)clip.Samples.Length / clip.ChannelCount / clip.SampleRate:F1} s, {clip.SampleRate} Hz, {clip.ChannelCount} ch");

// No args here: the file path is ours, not ASP.NET Core configuration.
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls("http://localhost:5204");
builder.Services.AddWebRtcAudioCalls();
var app = builder.Build();

await using var calls = new AudioCallHost(async (call, ct) =>
{
    try
    {
        // Frames written before the call connects are dropped.
        await call.WaitForConnectedAsync(ct);
        Console.WriteLine("Call connected");
        IAudioSink sink = call.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;
        short[] pcm = ConvertClip(clip, format);
        Console.WriteLine($"Sending {format.SampleRate} Hz, {format.ChannelCount} ch");

        using var stop = new CancellationTokenSource();
        Task playing = PlayAsync(sink, pcm, stop.Token);
        try
        {
            // The caller's audio is read only to learn when the call ends.
            while ((await call.InboundAudio!.ReadAsync()).HasFrame)
            {
            }
        }
        finally
        {
            stop.Cancel();
            await playing;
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
return 0;

// Sends 20 ms frames in real time, looping over the samples until canceled.
static async Task PlayAsync(IAudioSink sink, short[] pcm, CancellationToken cancellationToken)
{
    AudioFormat format = sink.PreferredFormat!.Value;
    int samples = format.SampleRate / 50; // 20 ms
    byte[] buffer = new byte[samples * format.ChannelCount * 2];
    int position = 0;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    try
    {
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            for (int offset = 0; offset < buffer.Length; offset += 2)
            {
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset), pcm[position]);
                position = (position + 1) % pcm.Length; // pcm holds whole frames, so channels stay aligned
            }

            if (!sink.TryWrite(new AudioFrame { Data = buffer, Format = format, SamplesPerChannel = samples }))
            {
                return;
            }
        }
    }
    catch (OperationCanceledException)
    {
    }
}

// Matches the channel count (average down to mono, otherwise copy, repeating the last channel),
// then the sample rate, by linear interpolation between neighboring samples.
static short[] ConvertClip(Clip clip, AudioFormat target)
{
    int sourceChannels = clip.ChannelCount;
    int targetChannels = target.ChannelCount;
    int sourceFrames = clip.Samples.Length / sourceChannels;
    int targetFrames = (int)((long)sourceFrames * target.SampleRate / clip.SampleRate);
    double step = (double)clip.SampleRate / target.SampleRate;
    short[] output = new short[targetFrames * targetChannels];

    for (int i = 0; i < targetFrames; i++)
    {
        double position = i * step;
        int before = (int)position;
        int after = Math.Min(before + 1, sourceFrames - 1);
        double fraction = position - before;
        for (int channel = 0; channel < targetChannels; channel++)
        {
            double a = Sample(before, channel);
            double b = Sample(after, channel);
            output[(i * targetChannels) + channel] = (short)Math.Round(a + ((b - a) * fraction));
        }
    }

    return output;

    double Sample(int frame, int channel)
    {
        int start = frame * sourceChannels;
        if (targetChannels == 1 && sourceChannels > 1)
        {
            double sum = 0;
            for (int c = 0; c < sourceChannels; c++)
            {
                sum += clip.Samples[start + c];
            }

            return sum / sourceChannels;
        }

        return clip.Samples[start + Math.Min(channel, sourceChannels - 1)];
    }
}

// Reads a RIFF/WAVE file holding 16-bit PCM; anything else is refused.
static Clip ReadWav(byte[] file)
{
    ReadOnlySpan<byte> bytes = file;
    if (bytes.Length < 12 || !bytes[..4].SequenceEqual("RIFF"u8) || !bytes[8..12].SequenceEqual("WAVE"u8))
    {
        throw new InvalidDataException("not a RIFF/WAVE file.");
    }

    int formatTag = 0, channels = 0, sampleRate = 0, bitsPerSample = 0;
    ReadOnlySpan<byte> data = default;
    bool hasFormat = false, hasData = false;
    int offset = 12;
    while (offset + 8 <= bytes.Length)
    {
        ReadOnlySpan<byte> id = bytes.Slice(offset, 4);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
        int body = offset + 8;
        int available = (int)Math.Min(size, bytes.Length - body);
        if (id.SequenceEqual("fmt "u8) && available >= 16)
        {
            formatTag = BinaryPrimitives.ReadUInt16LittleEndian(bytes[body..]);
            channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(body + 2)..]);
            sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[(body + 4)..]);
            bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(body + 14)..]);
            hasFormat = true;
        }
        else if (id.SequenceEqual("data"u8))
        {
            data = bytes.Slice(body, available);
            hasData = true;
        }

        offset = (int)Math.Min(bytes.Length, body + size + (size & 1)); // chunks are word-aligned
    }

    if (!hasFormat || !hasData)
    {
        throw new InvalidDataException("the file has no fmt or no data chunk.");
    }

    if (formatTag != 1 || bitsPerSample != 16)
    {
        throw new InvalidDataException($"only 16-bit PCM WAV is supported; this file has format tag {formatTag} and {bitsPerSample} bits per sample.");
    }

    if (channels < 1 || sampleRate < 1)
    {
        throw new InvalidDataException($"invalid format: {channels} channels at {sampleRate} Hz.");
    }

    int frames = data.Length / (2 * channels);
    if (frames == 0)
    {
        throw new InvalidDataException("the data chunk holds no audio.");
    }

    short[] samples = new short[frames * channels];
    for (int i = 0; i < samples.Length; i++)
    {
        samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]);
    }

    return new Clip(samples, sampleRate, channels);
}

// A 5-second C-major arpeggio as a 48 kHz mono 16-bit WAV file, so the example runs with no input.
static byte[] Arpeggio()
{
    const int rate = 48000;
    double[] notes = [261.63, 329.63, 392.00, 523.25, 659.25, 783.99, 1046.50, 783.99, 659.25, 523.25]; // C4 to C6 and back
    int perNote = rate / 2; // 0.5 s each
    byte[] file = new byte[44 + (notes.Length * perNote * 2)];
    Span<byte> h = file;
    "RIFF"u8.CopyTo(h);
    BinaryPrimitives.WriteUInt32LittleEndian(h[4..], (uint)(file.Length - 8));
    "WAVE"u8.CopyTo(h[8..]);
    "fmt "u8.CopyTo(h[12..]);
    BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 16);       // fmt chunk size
    BinaryPrimitives.WriteUInt16LittleEndian(h[20..], 1);        // PCM
    BinaryPrimitives.WriteUInt16LittleEndian(h[22..], 1);        // mono
    BinaryPrimitives.WriteUInt32LittleEndian(h[24..], rate);
    BinaryPrimitives.WriteUInt32LittleEndian(h[28..], rate * 2); // bytes per second
    BinaryPrimitives.WriteUInt16LittleEndian(h[32..], 2);        // block align
    BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 16);       // bits per sample
    "data"u8.CopyTo(h[36..]);
    BinaryPrimitives.WriteUInt32LittleEndian(h[40..], (uint)(file.Length - 44));

    for (int n = 0; n < notes.Length; n++)
    {
        for (int i = 0; i < perNote; i++)
        {
            double t = (double)i / rate;
            // A 5 ms attack and an exponential decay keep each note from clicking.
            double envelope = Math.Min(1, t / 0.005) * Math.Exp(-6 * t);
            short value = (short)(Math.Sin(2 * Math.PI * notes[n] * t) * envelope * 10000);
            BinaryPrimitives.WriteInt16LittleEndian(h[(44 + (((n * perNote) + i) * 2))..], value);
        }
    }

    return file;
}

// Interleaved 16-bit samples and their format.
sealed record Clip(short[] Samples, int SampleRate, int ChannelCount);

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
