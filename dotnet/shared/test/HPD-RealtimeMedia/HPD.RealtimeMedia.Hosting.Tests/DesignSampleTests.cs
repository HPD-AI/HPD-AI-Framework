#nullable enable

using System.Collections.Concurrent;
using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Sip;
using HPD.Media.Tests.Shared.Sip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HPD.RealtimeMedia.Hosting.Tests;

/// <summary>
/// The design's section 3.2 sample, "answer a SIP trunk on the generic host", as written there: the host, the handler class,
/// and its configuration shape. The test supplies what the sample leaves to the application (the speech service, a greeting
/// file, loopback addresses) and drives one call from a scripted SIP peer.
/// </summary>
public sealed class DesignSampleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Sample32_AnswersASipCall_PlaysTheGreeting_AndConverses()
    {
        string greeting = Path.Combine(Environment.CurrentDirectory, "greeting.wav");
        await File.WriteAllBytesAsync(greeting, Wav(sampleRate: 16000, milliseconds: 200));
        var speech = new RecordingSpeechService();
        var logs = new CapturingLoggerProvider();
        string[] args = [];
        try
        {
            // ---- Design section 3.2 ----
            var builder = Host.CreateApplicationBuilder(args);
            builder.Services.AddAudioCalls<Agent>()
                .AddSip(builder.Configuration.GetSection("Sip"));
            // ---- the application's own parts ----
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sip:Listen"] = "127.0.0.1:0",
                ["Sip:Transports:0"] = "Udp",
                ["Sip:Transports:1"] = "Tcp",
                ["Sip:Media:Ports"] = "40000-40999",
                ["Sip:Media:BindAddress"] = "127.0.0.1",
                ["Sip:Trunks:0:Name"] = "lab",
                ["Sip:Trunks:0:AllowedSources:0"] = "127.0.0.0/8"
            });
            builder.Services.AddSingleton<IMySpeechService>(speech);
            builder.Logging.AddProvider(logs);
            using IHost host = builder.Build();
            await host.StartAsync();

            SipEndpoint endpoint = host.Services.GetRequiredService<SipEndpoint>();
            await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback, UserName = "+15550001234" });
            ScriptedSipCall call = await peer.InviteAsync(AudioCallsHostingTests.Invite(AudioCallsHostingTests.SipTarget(endpoint)));

            AudioCall conversed = await speech.Conversed.Task.WaitAsync(Timeout);
            Assert.Equal("sip:lab", conversed.Route);
            Assert.True(speech.PlayedBeforeConversation >= TimeSpan.FromMilliseconds(180), $"The greeting played {speech.PlayedBeforeConversation}.");
            Assert.Contains(logs.Entries, entry => entry.Category.EndsWith(".Agent", StringComparison.Ordinal) && entry.Message.Contains("via sip:lab", StringComparison.Ordinal));
            await call.RemoteBye.WaitAsync(Timeout);
            await host.StopAsync();
        }
        finally
        {
            File.Delete(greeting);
        }
    }

    /// <summary>A RIFF/WAVE PCM 16-bit mono file holding a 440 Hz tone.</summary>
    internal static byte[] Wav(int sampleRate, int milliseconds)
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
            writer.Write((short)(Math.Sin(2 * Math.PI * 440 * i / sampleRate) * 8000));
        }

        writer.Flush();
        return stream.ToArray();
    }
}

/// <summary>The application's speech service in the design's sample.</summary>
public interface IMySpeechService
{
    /// <summary>Converses with the caller.</summary>
    Task ConverseAsync(AudioCall call, CancellationToken cancellationToken);
}

/// <summary>Records the conversation, then hangs up.</summary>
internal sealed class RecordingSpeechService : IMySpeechService
{
    public TaskCompletionSource<AudioCall> Conversed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TimeSpan PlayedBeforeConversation { get; private set; }

    public async Task ConverseAsync(AudioCall call, CancellationToken cancellationToken)
    {
        // The greeting played before the conversation starts.
        PlayedBeforeConversation = call.Playback.Played;
        await foreach (AudioFrame frame in call.ReadAudioAsync(cancellationToken))
        {
            break;
        }

        Conversed.TrySetResult(call);
    }
}

// ---- Design section 3.2, verbatim ----
sealed class Agent(ILogger<Agent> log, IMySpeechService speech) : IAudioCallHandler
{
    public async Task HandleAsync(AudioCall call, CancellationToken ct)
    {
        log.LogInformation("Call {Id} from {From} via {Route}", call.Id, call.From, call.Route);
        await call.PlayAsync(new WavAudioSource("greeting.wav"), ct);
        await speech.ConverseAsync(call, ct);
    }
}
