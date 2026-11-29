#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sdp;

namespace HPD.Audio.Sip.Tests;

/// <summary>Helpers shared by the SIP profile and media tests.</summary>
internal static class SipTestKit
{
    public const string LocalIp = "192.0.2.10";
    public const int LocalRtpPort = 40000;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly SdpParser TolerantParser = new(new SdpParserOptions { Tolerant = true });

    /// <summary>Options with SDES offered and answered (<see cref="SdesMode.BestEffort"/>); the library default is off.</summary>
    public static SipMediaOptions WithSdes { get; } = new() { Sdes = SdesMode.BestEffort };

    public static SipSdpNegotiator Negotiator(SipMediaOptions? options = null, string ip = LocalIp, int port = LocalRtpPort) =>
        new(options ?? new SipMediaOptions(), new SipMediaAddresses(IPAddress.Parse(ip), port, port + 1));

    /// <summary>Joins SDP lines with CRLF, ending with one.</summary>
    public static string Sdp(params string[] lines) => string.Join("\r\n", lines) + "\r\n";

    public static SdpSessionDescription Parse(string sdp)
    {
        Assert.Equal(SdpStatus.Success, TolerantParser.TryParse(sdp, out SdpSessionDescription description));
        return description;
    }

    /// <summary>Asserts that a description this package wrote is also valid strict (RFC 8866) SDP.</summary>
    public static SdpSessionDescription ParseStrict(string sdp)
    {
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(sdp, out SdpSessionDescription description));
        return description;
    }

    public static string[] Lines(string sdp) => sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The m-line and attribute lines of a description, without the o= line (which carries a random id).</summary>
    public static string[] BodyLines(string sdp) => Lines(sdp).Where(line => !line.StartsWith("o=", StringComparison.Ordinal)).ToArray();

    public static string Origin(string sdp) => Lines(sdp).Single(line => line.StartsWith("o=", StringComparison.Ordinal));

    public static ulong OriginVersion(string sdp) => ulong.Parse(Origin(sdp).Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture);

    public static string[] MediaLines(string sdp) => Lines(sdp).Where(line => line.StartsWith("m=", StringComparison.Ordinal)).ToArray();

    /// <summary>The direction line of a description with one m-line (the writer puts it right after the m-line's c= and mid).</summary>
    public static string Direction(string sdp) =>
        Lines(sdp).Single(line => line is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive");

    public static string[] CryptoLines(string sdp) => Lines(sdp).Where(line => line.StartsWith("a=crypto:", StringComparison.Ordinal)).ToArray();

    /// <summary>An a=crypto value with a freshly generated key for the suite.</summary>
    public static string CryptoValue(int tag, SdesCryptoSuite suite, string? sessionParameters = null, ReadOnlyMemory<byte> mki = default)
    {
        SdesKeyParameter key = SdesCrypto.Generate(suite) with { Mki = mki };
        string value = SdesCrypto.Format(new SdesCryptoAttribute(tag, SdesCryptoSuites.GetName(suite), suite, [key], []));
        return sessionParameters is null ? value : value + " " + sessionParameters;
    }

    /// <summary>A plain offer from a PBX at 203.0.113.5:30000 with PCMU, PCMA, and telephone-event 101.</summary>
    public static string PbxOffer(string protocol = "RTP/AVP", params string[] extra)
    {
        var lines = new List<string>
        {
            "v=0",
            "o=asterisk 1000 1000 IN IP4 203.0.113.5",
            "s=Asterisk",
            "c=IN IP4 203.0.113.5",
            "t=0 0",
            $"m=audio 30000 {protocol} 0 8 101",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:8 PCMA/8000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-16",
            "a=ptime:20"
        };
        lines.AddRange(extra);
        if (!extra.Any(line => line is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive"))
        {
            lines.Add("a=sendrecv");
        }

        return Sdp([.. lines]);
    }

    /// <summary>Writes a tone in 20 ms PCM frames, one every 20 ms.</summary>
    public static async Task SendToneAsync(IAudioSink sink, double frequency, int frames, CancellationToken cancellationToken)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync(cancellationToken);
            byte[] pcm = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
            }

            await sink.WriteAsync(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }, cancellationToken);
        }
    }

    /// <summary>Reads decoded audio until 100 ms of it are dominated by <paramref name="frequency"/>.</summary>
    public static async Task<bool> HearsToneAsync(IAudioSource source, double frequency, double other, CancellationToken cancellationToken)
    {
        var window = new Queue<short>();
        while (!cancellationToken.IsCancellationRequested)
        {
            AudioReadResult result;
            try
            {
                result = await source.ReadAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (!result.HasFrame)
            {
                return false;
            }

            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            for (int offset = 0; offset + 1 < data.Length; offset += 2)
            {
                window.Enqueue(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
                if (window.Count > 800)
                {
                    window.Dequeue();
                }
            }

            if (window.Count == 800)
            {
                short[] samples = [.. window];
                double target = Goertzel(samples, result.Frame.Format.SampleRate, frequency);
                double rival = Goertzel(samples, result.Frame.Format.SampleRate, other);
                if (target > 100 * Math.Max(rival, 1) && target > 1e12)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }
}
