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
// Docs: /guides/place-a-call, /guides/play-audio, /guides/call-quality

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using HPD.Audio.Calls;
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
// reports a round-trip time only after it has sent RTP of its own. PlayAsync paces both in real
// time and converts them to each call's format.
var mono = new AudioFormat { SampleRate = 48000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
TimeSpan length = TimeSpan.FromSeconds(2);
Task<short[]> heard = ReceiveAsync(answerer, length);
await using (IAudioSource tone = AudioSources.Tone(440, mono, length))
await using (IAudioSource silence = AudioSources.Silence(mono, length))
{
    await Task.WhenAll(offerer.PlayAsync(tone), answerer.PlayAsync(silence));
}

int sampleRate = answerer.InboundAudio.Format.SampleRate;
short[] samples = await heard.WaitAsync(TimeSpan.FromSeconds(10));
if (samples.Length < sampleRate / 2)
{
    Console.WriteLine($"Answerer received only {samples.Length} samples");
    return 1;
}

Console.WriteLine($"Answerer received {samples.Length} samples at {sampleRate} Hz, {answerer.InboundAudio.Format.ChannelCount} ch");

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

// Reads the first channel of the call's audio for about the given length.
static async Task<short[]> ReceiveAsync(AudioCall call, TimeSpan length)
{
    var samples = new List<short>();
    int wanted = (int)(call.InboundAudio.Format.SampleRate * length.TotalSeconds);
    await foreach (AudioFrame frame in call.ReadAudioAsync())
    {
        ReadOnlySpan<byte> data = frame.Data.Span;
        int stride = frame.Format.ChannelCount * 2;
        for (int offset = 0; offset < data.Length; offset += stride)
        {
            samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
        }

        if (samples.Count >= wanted)
        {
            break;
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
