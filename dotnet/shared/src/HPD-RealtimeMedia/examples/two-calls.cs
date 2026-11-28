#:sdk Microsoft.NET.Sdk
#:property TargetFramework=net10.0
#:project ../src/HPD-RealtimeMedia/HPD-RealtimeMedia.csproj

// Two calls: HPD places a call to itself over loopback, sends a 440 Hz tone one way, checks that
// the other side hears 440 Hz, and reads the round-trip time from RTCP on both sides.
//
//   dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/two-calls.cs
//
// No browser: the program prints each step and exits with 0 when the tone and both round-trip
// times arrive, or 1 when they do not.
// In your own app, reference the package instead of the project:
//   dotnet add package HPD-RealtimeMedia
// Docs: /guides/place-a-call, /getting-started/work-with-audio, /guides/call-quality

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia;

// Both sockets stay on 127.0.0.1. A short RTCP interval makes round-trip times arrive quickly.
WebRtcAudioCallOptions options = RealtimeMediaDefaults.WebRtc with
{
    BindAddress = IPAddress.Loopback,
    RtcpInterval = TimeSpan.FromMilliseconds(200)
};

// The offering side writes an offer; the answering side answers it. Here the "signaling" is
// just passing the two SDP strings across. Each call gets an id of your choosing, or a random
// pc_ id when you pass null.
await using WebRtcAudioCall offerer = await WebRtcAudioCall.OfferAsync(options, "offerer");
await using WebRtcAudioCall answerer = await WebRtcAudioCall.AnswerAsync(offerer.LocalDescription, options, "answerer");
await offerer.AcceptAnswerAsync(answerer.LocalDescription);

await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync())
    .WaitAsync(TimeSpan.FromSeconds(30));
Console.WriteLine($"{offerer.Id} {offerer.State}, {answerer.Id} {answerer.State}");

// Two seconds of 440 Hz from the offerer. The answerer sends silence at the same time: a call
// reports a round-trip time only after it has sent RTP of its own.
const int Frames = 100; // 100 x 20 ms
Task<short[]> heard = ReceiveAsync(answerer.InboundAudio!, Frames);
await Task.WhenAll(
    SendAsync(offerer.OutboundAudio!, frequency: 440, Frames),
    SendAsync(answerer.OutboundAudio!, frequency: 0, Frames));

int sampleRate = answerer.InboundAudio!.Format.SampleRate;
short[] samples = await heard.WaitAsync(TimeSpan.FromSeconds(10));
if (samples.Length < sampleRate / 2)
{
    Console.WriteLine($"Answerer received only {samples.Length} samples");
    return 1;
}

Console.WriteLine($"Answerer received {Frames} frames at {sampleRate} Hz, {answerer.InboundAudio.Format.ChannelCount} ch");

// Compare the energy at 440 Hz with a frequency nobody sent, skipping the first 100 ms while the
// decoder settles.
double atTone = Goertzel(samples.AsSpan(sampleRate / 10), sampleRate, 440);
double atOther = Goertzel(samples.AsSpan(sampleRate / 10), sampleRate, 1300);
if (atTone < atOther * 50)
{
    Console.WriteLine($"Did not hear 440 Hz: energy {atTone:E2} at 440 Hz, {atOther:E2} at 1300 Hz");
    return 1;
}

Console.WriteLine($"Answerer heard 440 Hz ({10 * Math.Log10(atTone / atOther):F0} dB above 1300 Hz)");

// Each side's round-trip time comes from the peer's RTCP reports about what it sent.
var clock = Stopwatch.StartNew();
while ((offerer.Statistics.RoundTripTime is null || answerer.Statistics.RoundTripTime is null) && clock.Elapsed < TimeSpan.FromSeconds(10))
{
    await Task.Delay(20);
}

if (offerer.Statistics.RoundTripTime is not { } offererRtt || answerer.Statistics.RoundTripTime is not { } answererRtt)
{
    Console.WriteLine($"No round-trip time within 10 s: offerer {offerer.Statistics.RoundTripTime}, answerer {answerer.Statistics.RoundTripTime}");
    return 1;
}

Console.WriteLine($"Offerer round-trip time {offererRtt.TotalMilliseconds:F1} ms");
Console.WriteLine($"Answerer round-trip time {answererRtt.TotalMilliseconds:F1} ms");
return 0; // await using hangs up both calls.

// Writes one 20 ms frame per 20 ms tick, in the format the call negotiated. Frequency 0 is silence.
static async Task SendAsync(IAudioSink sink, double frequency, int frames)
{
    AudioFormat format = sink.PreferredFormat!.Value;
    int samples = format.SampleRate / 50;
    byte[] pcm = new byte[samples * format.ChannelCount * 2];
    long sample = 0;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    for (int frame = 0; frame < frames; frame++)
    {
        await timer.WaitForNextTickAsync();
        for (int i = 0; i < samples; i++, sample++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * frequency * sample / format.SampleRate) * 10000);
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
            }
        }

        // The frame is encoded during TryWrite, so the buffer can be reused.
        sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
    }
}

// Reads frames and keeps the first channel of each.
static async Task<short[]> ReceiveAsync(IAudioSource source, int frames)
{
    var samples = new List<short>();
    for (int i = 0; i < frames; i++)
    {
        AudioReadResult result = await source.ReadAsync();
        if (!result.HasFrame)
        {
            break; // The call ended.
        }

        ReadOnlySpan<byte> data = result.Frame.Data.Span;
        int stride = result.Frame.Format.ChannelCount * 2;
        for (int offset = 0; offset < data.Length; offset += stride)
        {
            samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
        }
    }

    return [.. samples];
}

// The energy of one frequency in a block of samples.
static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
{
    double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
    double previous = 0;
    double beforePrevious = 0;
    foreach (short value in samples)
    {
        double current = value + (coefficient * previous) - beforePrevious;
        beforePrevious = previous;
        previous = current;
    }

    return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
}
