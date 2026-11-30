#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Sip;

namespace HPD.RealtimeMedia.Examples.Tests;

/// <summary>
/// The SIP examples run end to end as their headers describe, each on loopback ports chosen for the run and passed as
/// configuration (environment variables), so the configuration path is exercised too.
/// </summary>
public sealed class SipExampleTests
{
    // Covers building the example on first run.
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The self-checking pair: <c>sip-answer.cs</c>, then <c>sip-dial.cs --check</c> against it.</summary>
    [ExamplesFact]
    public async Task SipDialCheck_AgainstSipAnswer_Passes()
    {
        int answerPort = Examples.FreeSipPort();
        int dialPort = Examples.FreeSipPort();
        await using DotnetProcess answer = DotnetProcess.Start(
            ["run", Examples.PathOf("sip-answer.cs")],
            new Dictionary<string, string> { ["Sip__Listen"] = $"127.0.0.1:{answerPort}" });
        await answer.WaitForLineAsync("Application started", StartTimeout);

        (int exitCode, string output) = await DotnetProcess.RunAsync(
            ["run", Examples.PathOf("sip-dial.cs"), "--", "--check"],
            StartTimeout,
            new Dictionary<string, string>
            {
                ["Sip__Listen"] = $"127.0.0.1:{dialPort}",
                ["Dial__To"] = $"sip:echo@127.0.0.1:{answerPort}"
            });

        Assert.True(exitCode == 0, $"sip-dial.cs --check exited with {exitCode}:\n{output}\nsip-answer.cs:\n{answer.Output}");
        Assert.Contains("Outcome: connected", output, StringComparison.Ordinal);
        Assert.Contains("Echo heard", output, StringComparison.Ordinal);
        Assert.Contains("DTMF 42 read back", output, StringComparison.Ordinal);
        Assert.Contains("Check passed", output, StringComparison.Ordinal);

        // The answering side saw the call through the hosted route and read the digits.
        await answer.WaitForLineAsync("Call ended: RemoteHungUp", CallTimeout);
        Assert.Contains($"to sip:echo@127.0.0.1:{answerPort} via sip", answer.Output, StringComparison.Ordinal);
        Assert.Contains("Key 4 (Rfc4733)", answer.Output, StringComparison.Ordinal);
        Assert.Contains("Key 2 (Rfc4733)", answer.Output, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>phone-agent.cs</c> answers a call from a SIP endpoint in this process, plays the configured WAV greeting (440 Hz),
    /// then echoes what the caller sends (1000 Hz).
    /// </summary>
    [ExamplesFact]
    public async Task PhoneAgent_AnswersAndGreets_ThenEchoes()
    {
        int agentPort = Examples.FreeSipPort();
        int callerPort = Examples.FreeSipPort();
        string greeting = Path.Combine(Path.GetTempPath(), $"hpd-phone-agent-greeting-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(greeting, Wav(sampleRate: 16000, frequency: 440, milliseconds: 1000));
        try
        {
            await using DotnetProcess agent = DotnetProcess.Start(
                ["run", Examples.PathOf("phone-agent.cs")],
                new Dictionary<string, string>
                {
                    ["Sip__Listen"] = $"127.0.0.1:{agentPort}",
                    ["Agent__Greeting"] = greeting
                });
            await agent.WaitForLineAsync("Application started", StartTimeout);

            await using var host = new AudioCallHost((call, _) => call.WaitForEndAsync(CancellationToken.None));
            await using var endpoint = new SipEndpoint(host, new SipEndpointOptions
            {
                Listeners = SipListenerOptions.Many(new IPEndPoint(IPAddress.Loopback, callerPort), SipTransportProtocol.Udp),
                Calls = RealtimeMediaDefaults.Sip with { BindAddress = IPAddress.Loopback }
            });
            await endpoint.StartAsync();

            SipAudioCall call = await endpoint.PlaceCallAsync(new SipDialRequest { To = $"sip:agent@127.0.0.1:{agentPort}" });
            await call.WaitForConnectedAsync().WaitAsync(CallTimeout);
            var received = new List<short>();
            Task receiving = ReceiveAsync(call, received);

            // The greeting first: a second of 440 Hz.
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            short[] greetingAudio = Snapshot(received);

            // Then the echo: a 1000 Hz tone comes back.
            var format = new AudioFormat { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
            await using (IAudioSource probe = AudioSources.Tone(1000, format, TimeSpan.FromSeconds(2)))
            {
                AudioPlaybackResult played = await call.PlayAsync(probe).WaitAsync(CallTimeout);
                Assert.Equal(AudioPlaybackOutcome.Completed, played.Outcome);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300));
            short[] all = Snapshot(received);
            await call.HangUpAsync();
            await receiving.WaitAsync(CallTimeout);

            int sampleRate = call.InboundAudio.Format.SampleRate;
            Assert.True(
                Blocks(greetingAudio, sampleRate).Any(block => Dominates(block, sampleRate, 440, 1000)),
                $"No 440 Hz greeting in the first {greetingAudio.Length} samples.");
            Assert.True(
                Blocks(all[greetingAudio.Length..], sampleRate).Any(block => Dominates(block, sampleRate, 1000, 440)),
                $"No 1000 Hz echo in the {all.Length - greetingAudio.Length} samples after the greeting.");

            // The agent's own log line, from the handler class resolved for the call.
            await agent.WaitForLineAsync("via sip", CallTimeout);
            Assert.Contains("info: Agent[0]", agent.Output, StringComparison.Ordinal);
            await agent.WaitForLineAsync("ended: RemoteHungUp", CallTimeout);
        }
        finally
        {
            File.Delete(greeting);
        }
    }

    private static async Task ReceiveAsync(AudioCall call, List<short> received)
    {
        await foreach (AudioFrame frame in call.ReadAudioAsync())
        {
            ReadOnlySpan<byte> data = frame.Data.Span;
            int stride = frame.Format.ChannelCount * 2;
            lock (received)
            {
                for (int offset = 0; offset + 1 < data.Length; offset += stride)
                {
                    received.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
                }
            }
        }
    }

    private static short[] Snapshot(List<short> received)
    {
        lock (received)
        {
            return [.. received];
        }
    }

    // 100 ms blocks.
    private static IEnumerable<short[]> Blocks(short[] samples, int sampleRate)
    {
        int size = sampleRate / 10;
        for (int start = 0; start + size <= samples.Length; start += size)
        {
            yield return samples[start..(start + size)];
        }
    }

    // A block that is clearly audio (RMS above 500) with at least 20 dB more energy at one frequency than at the other.
    private static bool Dominates(short[] block, int sampleRate, double frequency, double other)
    {
        double rms = Math.Sqrt(block.Select(sample => (double)sample * sample).Average());
        return rms > 500 && Goertzel(block, sampleRate, frequency) > 100 * Goertzel(block, sampleRate, other);
    }

    private static double Goertzel(short[] samples, int sampleRate, double frequency)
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

    // A RIFF/WAVE PCM 16-bit mono file holding a tone.
    private static byte[] Wav(int sampleRate, double frequency, int milliseconds)
    {
        int samples = sampleRate * milliseconds / 1000;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + (samples * 2));
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        for (int i = 0; i < samples; i++)
        {
            writer.Write((short)(Math.Sin(2 * Math.PI * frequency * i / sampleRate) * 8000));
        }

        writer.Flush();
        return stream.ToArray();
    }
}
