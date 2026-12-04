#nullable enable

using System.Net;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.RealtimeMedia;
using Xunit.Abstractions;

namespace HPD.Media.LiveKit.Interop.Tests;

/// <summary>
/// DTMF with phone participants through LiveKit SIP and Asterisk (design T-S9 sections 7.4 and 12; fixture
/// <see cref="LiveKitSipFixture"/>): keys the phone sends as RFC 4733 events reach the dialed call's
/// <see cref="AudioCall.ReadDtmfAsync"/> as LiveKit <c>sip_dtmf</c> packets (<see cref="DtmfSource.DataChannel"/>), and the
/// call's <see cref="AudioCall.SendDtmfAsync"/> reaches the phone, where Asterisk reads the digits. The extensions are
/// added to the running Asterisk's dialplan by the tests themselves (<c>dialplan add extension</c>).
/// </summary>
[Collection(LiveKitSipCollection.Name)]
public sealed class LiveKitSipDtmfInteropTests(LiveKitSipFixture sip, ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [DockerFact]
    public async Task KeysFromThePhone_AreReadOnTheCall_FromTheDataChannel()
    {
        await sip.ResetAsteriskAsync();
        string exten = Extension();
        await AddExtensionAsync(exten, 1, "Answer()");
        await AddExtensionAsync(exten, 2, "Wait(3)");
        await AddExtensionAsync(exten, 3, "SendDTMF(159#A,250,100)");
        await AddExtensionAsync(exten, 4, "Wait(20)");
        await AddExtensionAsync(exten, 5, "Hangup()");

        await using Dialing agent = await Dialing.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync(exten);
        Channel<DtmfEvent> digits = Collect(call.ReadDtmfAsync());
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(call.CanSendDtmf);

        var received = new List<DtmfEvent>();
        using var timeout = new CancellationTokenSource(Timeout);
        while (received.Count < 5)
        {
            received.Add(await digits.Reader.ReadAsync(timeout.Token));
        }

        output.WriteLine("received: " + string.Concat(received.Select(d => DtmfDigits.ToChar(d.Digit))));
        Assert.Equal([DtmfDigit.One, DtmfDigit.Five, DtmfDigit.Nine, DtmfDigit.Pound, DtmfDigit.A], received.Select(d => d.Digit));
        Assert.All(received, d => Assert.Equal(DtmfSource.DataChannel, d.Source));
        await Task.Delay(1000);
        Assert.False(digits.Reader.TryRead(out DtmfEvent extra), $"A digit arrived twice ({extra.Digit}).");
        await call.HangUpAsync();
    }

    [DockerFact]
    public async Task SendDtmf_ReachesThePhone()
    {
        await sip.ResetAsteriskAsync();
        string exten = Extension();
        string marker = "HPD-DTMF-" + exten;
        await AddExtensionAsync(exten, 1, "Answer()");
        await AddExtensionAsync(exten, 2, "Read(HPDDIGITS,,5,,1,20)");
        await AddExtensionAsync(exten, 3, $"Verbose(0,{marker}:${{HPDDIGITS}})");
        await AddExtensionAsync(exten, 4, "Hangup()");

        await using Dialing agent = await Dialing.StartAsync(sip, output);
        LiveKitAudioCall call = await agent.DialAsync(exten);
        await call.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.True(call.CanSendDtmf);
        await Task.Delay(500);
        await call.SendDtmfAsync("1937*").AsTask().WaitAsync(Timeout);

        // Asterisk read five keys, logged them, and hung up.
        await call.WaitForEndAsync().WaitAsync(Timeout);
        string log = await sip.AsteriskLogAsync();
        string line = log.Split('\n').LastOrDefault(l => l.Contains(marker + ":", StringComparison.Ordinal)) ?? "";
        output.WriteLine("asterisk: " + line.Trim());
        Assert.Contains(marker + ":1937*", line, StringComparison.Ordinal);
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
    }

    private static string Extension() => "7" + Random.Shared.Next(100000, 999999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task AddExtensionAsync(string exten, int priority, string application)
    {
        string result = await sip.AsteriskCommandAsync($"dialplan add extension {exten},{priority},{application} into from-livekit replace");
        output.WriteLine($"dialplan {exten},{priority}: {result.Trim()}");
    }

    private static Channel<T> Collect<T>(IAsyncEnumerable<T> source)
    {
        // The first MoveNextAsync runs on this thread up to the reader's subscription, so nothing sent after this returns is missed.
        var channel = Channel.CreateUnbounded<T>();
        IAsyncEnumerator<T> reader = source.GetAsyncEnumerator();
        ValueTask<bool> first = reader.MoveNextAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                for (bool more = await first; more; more = await reader.MoveNextAsync())
                {
                    channel.Writer.TryWrite(reader.Current);
                }
            }
            finally
            {
                channel.Writer.TryComplete();
                await reader.DisposeAsync();
            }
        });
        return channel;
    }

    /// <summary>This side: LiveKit rooms with the SIP dialer; calls wait for their end.</summary>
    private sealed class Dialing : IAsyncDisposable
    {
        private AudioCallHost host = null!;
        private LiveKitRooms rooms = null!;
        private LiveKitDialer dialer = null!;

        public static Task<Dialing> StartAsync(LiveKitSipFixture sip, ITestOutputHelper output)
        {
            var agent = new Dialing();
            var log = new EventCapture(line => output.WriteLine($"agent {line}"));
            agent.host = new AudioCallHost(static (call, ct) => call.WaitForEndAsync(ct), new AudioCallHostOptions { LoggerFactory = log });
            agent.rooms = new LiveKitRooms(agent.host, new LiveKitOptions
            {
                Url = sip.Url,
                ApiKey = LiveKitServerFixture.ApiKey,
                ApiSecret = LiveKitServerFixture.ApiSecret,
                Calls = RealtimeMediaDefaults.LiveKit with { BindAddress = IPAddress.Loopback },
                Sip = new LiveKitSipOptions { TrunkId = sip.OutboundTrunkId, DialRoomPrefix = "hpd-sip-dtmf" },
                LoggerFactory = log
            });
            agent.dialer = new LiveKitDialer(agent.rooms);
            return Task.FromResult(agent);
        }

        public async Task<LiveKitAudioCall> DialAsync(string extension) =>
            (LiveKitAudioCall)await dialer.DialAsync(new AudioCallDialRequest { To = extension }).AsTask().WaitAsync(Timeout);

        public async ValueTask DisposeAsync()
        {
            await rooms.DisposeAsync();
            await host.DisposeAsync();
        }
    }
}
