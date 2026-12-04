#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Audio.Primitives;
using HPD.RealtimeMedia;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// Phone calls through LiveKit SIP with Asterisk as the phone network (design T-S9 sections 7.5, 7.6 and 12; fixture
/// <see cref="LiveKitSipFixture"/>): a dialed call to an answering extension connects and its audio is clear both ways
/// (SNR ≥ 30 dB each way, and on the echo round trip); busy is <see cref="AudioCallFailure.RemoteBusy"/>, an unanswered call
/// <see cref="AudioCallFailure.NoAnswer"/>; hanging up removes the phone leg (Asterisk receives the BYE); a transfer sends a
/// REFER and the call ends <see cref="AudioCallEnd.Transferred"/>; a call from Asterisk into the inbound trunk becomes a
/// SIP participant's call with the caller's number.
/// </summary>
[Collection(LiveKitSipCollection.Name)]
public sealed class LiveKitSipInteropTests(LiveKitSipFixture sip, ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [DockerFact]
    public async Task ADialedCall_ToAnAnsweringExtension_Connects_EchoesClearly_AndHangingUpSendsBye()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync("100");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallDirection.Outbound, call.Direction);
        Assert.Equal(LiveKitParticipantKind.Sip, call.Participant.Kind);
        Assert.Equal(LiveKitSipCallStatus.Active, call.Participant.Attribute(LiveKitSipAttributes.CallStatus));

        // The application's 600 Hz tone goes to the phone, which echoes it back.
        await Task.Delay(500);
        agent.Heard(call).Clear();
        await InteropAudio.StreamToneAsync(call.OutboundAudio, 600, 200).WaitAsync(Timeout);
        await Task.Delay(1000);
        double echo = InteropAudio.Snr(agent.Heard(call).Samples(), 600);
        output.WriteLine($"room -> phone -> room echo, 600 Hz: {echo:F1} dB; {call.Statistics.ReceivedPackets} packets received");
        Assert.True(echo >= 30, $"The echo through the phone leg: {echo:F1} dB.");

        int byesBefore = Count(await sip.AsteriskLogAsync(), ByeFromLiveKit);
        await call.HangUpAsync();
        Assert.Equal(AudioCallEnd.HungUp, call.End);
        await EventuallyAsync(async () => Count(await sip.AsteriskLogAsync(), ByeFromLiveKit) > byesBefore, "Asterisk did not receive the BYE.");
        await EventuallyAsync(async () => (await sip.AsteriskCommandAsync("core show channels count")).Contains("0 active calls", StringComparison.Ordinal),
            "Asterisk still has the call.");
        await agent.Dialer.Background.WaitAsync(TimeSpan.FromSeconds(60));
    }

    [DockerFact]
    public async Task PhoneToRoom_AToneFromThePhoneArrivesClearly()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync("110");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await Task.Delay(TimeSpan.FromSeconds(6));
        double snr = InteropAudio.Snr(agent.Heard(call).Samples(), 1000);
        output.WriteLine($"phone -> room, Asterisk Playback of a 1000 Hz tone: {snr:F1} dB");
        Assert.True(snr >= 30, $"phone -> room: {snr:F1} dB.");
        await call.HangUpAsync();
    }

    [DockerFact]
    public async Task RoomToPhone_AToneFromTheRoomArrivesClearly()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync("120");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        await InteropAudio.StreamToneAsync(call.OutboundAudio, 600, 250).WaitAsync(Timeout);

        // Asterisk records 6 s (8 kHz 16-bit WAV) and hangs up: the call ends as hung up by the phone.
        await call.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        byte[] wav = await sip.AsteriskFileAsync("/tmp/hpd-uplink.wav");
        short[] samples = WavSamples(wav, out int rate);
        double snr = InteropAudio.Snr(samples, 600, rate);
        output.WriteLine($"room -> phone, recorded by Asterisk at {rate} Hz: {snr:F1} dB");
        Assert.True(snr >= 30, $"room -> phone: {snr:F1} dB.");
    }

    [DockerFact]
    public async Task ABusyExtension_FailsTheCallWithRemoteBusy()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync("200");
        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        output.WriteLine(failure.Message);
        Assert.Equal(AudioCallFailure.RemoteBusy, failure.Reason);
        await agent.Dialer.Background.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Empty(agent.Rooms.Rooms);
    }

    [DockerFact]
    public async Task AnUnansweredExtension_FailsTheCallWithNoAnswer_AfterTheRingingTimeout()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync("300", TimeSpan.FromSeconds(5));
        await EventuallyAsync(() => Task.FromResult(call.Participant.Attribute(LiveKitSipAttributes.CallStatus) == LiveKitSipCallStatus.Ringing), "The call never rang.");
        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(() => call.WaitForConnectedAsync().WaitAsync(Timeout));
        output.WriteLine(failure.Message);
        Assert.Equal(AudioCallFailure.NoAnswer, failure.Reason);
        await EventuallyAsync(async () => (await sip.AsteriskCommandAsync("core show channels count")).Contains("0 active calls", StringComparison.Ordinal),
            "Asterisk still rings.");
    }

    [DockerFact]
    public async Task Transfer_SendsAReferToTheOtherExtension_AndTheCallEndsTransferred()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync("100");
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(call.CanTransfer);
        int refersBefore = Count(await sip.AsteriskLogAsync(), ReferFromLiveKit);

        await call.TransferAsync($"sip:400@{sip.AsteriskIp}").AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(AudioCallEnd.Transferred, call.End);
        string log = await sip.AsteriskLogAsync();
        Assert.True(Count(log, ReferFromLiveKit) > refersBefore, "Asterisk received no REFER.");
        Assert.Contains("Executing [400@from-livekit", log, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task ACallFromThePhoneNetwork_BecomesASipParticipantsCall_WithTheCallersNumber()
    {
        await sip.ResetAsteriskAsync();
        await using Agent agent = await Agent.StartAsync(sip, output);
        string room = "hpd-sip-in-" + Guid.NewGuid().ToString("N")[..8];
        LiveKitRoom joined = await agent.Rooms.JoinAsync(room, new LiveKitJoinOptions { LeaveWhenEmpty = false });
        string rule = await sip.DispatchToRoomAsync(room);
        try
        {
            await sip.AsteriskCommandAsync($"channel originate PJSIP/{LiveKitSipFixture.TrunkNumber}@livekit application Echo");
            LiveKitAudioCall call = await agent.NextCallAsync();
            await call.WaitForConnectedAsync().WaitAsync(Timeout);
            output.WriteLine($"inbound call {call.Id}: from {call.From?.Number} ({call.From?.UserId}) to {call.To?.Number}");
            Assert.Equal(AudioCallDirection.Inbound, call.Direction);
            Assert.Equal(LiveKitParticipantKind.Sip, call.Participant.Kind);
            Assert.Equal(LiveKitSipFixture.CallerNumber, call.From!.Number);
            Assert.Equal(LiveKitSipFixture.TrunkNumber, call.To!.Number);
            Assert.Same(joined, call.Room);

            int byesBefore = Count(await sip.AsteriskLogAsync(), ByeFromLiveKit);
            await call.HangUpAsync();
            await EventuallyAsync(async () => Count(await sip.AsteriskLogAsync(), ByeFromLiveKit) > byesBefore, "Asterisk did not receive the BYE of the inbound call.");
        }
        finally
        {
            await sip.DeleteDispatchRuleAsync(rule);
            await joined.LeaveAsync();
        }
    }

    private static readonly Regex ByeFromLiveKit = new(@"<--- Received SIP request \(\d+ bytes\) from UDP:[\d.]+:5060 --->\s*\r?\nBYE sip:", RegexOptions.Compiled);
    private static readonly Regex ReferFromLiveKit = new(@"<--- Received SIP request \(\d+ bytes\) from UDP:[\d.]+:5060 --->\s*\r?\nREFER sip:", RegexOptions.Compiled);

    private static int Count(string log, Regex pattern) => pattern.Matches(log).Count;

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string because)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(250);
        }
    }

    /// <summary>The samples of a PCM16 mono WAV file, and its sample rate.</summary>
    private static short[] WavSamples(byte[] wav, out int sampleRate)
    {
        sampleRate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24));
        int offset = 12;
        while (offset + 8 <= wav.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(wav, offset, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 4));
            if (id == "data")
            {
                int count = Math.Min(size, wav.Length - offset - 8) / 2;
                var samples = new short[count];
                for (int i = 0; i < count; i++)
                {
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(offset + 8 + (i * 2)));
                }

                return samples;
            }

            offset += 8 + size + (size & 1);
        }

        throw new InvalidDataException("The WAV file has no data chunk.");
    }

    /// <summary>This side: LiveKit rooms with the SIP dialer, a host whose handler keeps what each call hears.</summary>
    private sealed class Agent : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, PcmCapture> heard = new();
        private readonly System.Threading.Channels.Channel<LiveKitAudioCall> calls = System.Threading.Channels.Channel.CreateUnbounded<LiveKitAudioCall>();
        private AudioCallHost host = null!;

        public LiveKitRooms Rooms { get; private set; } = null!;

        public LiveKitDialer Dialer { get; private set; } = null!;

        public static Task<Agent> StartAsync(LiveKitSipFixture sip, ITestOutputHelper output)
        {
            var agent = new Agent();
            var log = new EventCapture(line => output.WriteLine($"agent {line}"));
            agent.host = new AudioCallHost(agent.HandleAsync, new AudioCallHostOptions { LoggerFactory = log });
            agent.Rooms = new LiveKitRooms(agent.host, new LiveKitOptions
            {
                Url = sip.Url,
                ApiKey = LiveKitServerFixture.ApiKey,
                ApiSecret = LiveKitServerFixture.ApiSecret,
                Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback, JitterBuffer = new HPD.Media.Rtp.RtpJitterBufferOptions() },
                Sip = new LiveKitSipOptions { TrunkId = sip.OutboundTrunkId, DialRoomPrefix = "hpd-sip-out" },
                LoggerFactory = log
            });
            agent.Dialer = new LiveKitDialer(agent.Rooms);
            return Task.FromResult(agent);
        }

        public async Task<LiveKitAudioCall> DialAsync(string extension, TimeSpan? ringing = null) =>
            (LiveKitAudioCall)await Dialer.DialAsync(new AudioCallDialRequest { To = extension, RingingTimeout = ringing }).AsTask().WaitAsync(Timeout);

        public PcmCapture Heard(AudioCall call) => heard.GetOrAdd(call.Id, _ => new PcmCapture());

        public async Task<LiveKitAudioCall> NextCallAsync() => await calls.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        public async ValueTask DisposeAsync()
        {
            await Rooms.DisposeAsync();
            await host.DisposeAsync();
        }

        private async Task HandleAsync(AudioCall call, CancellationToken cancellationToken)
        {
            calls.Writer.TryWrite((LiveKitAudioCall)call);
            PcmCapture capture = Heard(call);
            try
            {
                await foreach (AudioFrame frame in call.ReadAudioAsync(cancellationToken))
                {
                    capture.TryWrite(new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel));
                }
            }
            catch (OperationCanceledException)
            {
            }

            await call.WaitForEndAsync(CancellationToken.None);
        }
    }
}
