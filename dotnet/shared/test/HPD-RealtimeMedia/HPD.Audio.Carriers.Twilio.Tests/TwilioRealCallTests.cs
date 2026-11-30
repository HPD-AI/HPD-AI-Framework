#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>Which real call a <see cref="TwilioFactAttribute"/> test places.</summary>
public enum TwilioCallShape
{
    /// <summary>Number A calls number B; both legs reach this server (HPD_TWILIO_NUMBER_B).</summary>
    TwoNumbers,

    /// <summary>Number A calls a person's phone, who listens and may press keys (HPD_TWILIO_TO).</summary>
    YourPhone
}

/// <summary>
/// Runs only with a Twilio account: HPD_TWILIO_ACCOUNT_SID, HPD_TWILIO_AUTH_TOKEN,
/// HPD_TWILIO_PUBLIC_URL (an HTTPS tunnel to localhost:HPD_TWILIO_LOCAL_PORT, default 5211),
/// HPD_TWILIO_NUMBER_A, and HPD_TWILIO_NUMBER_B (whose voice webhook is
/// <c>POST {PUBLIC_URL}/phone/twilio</c>) or HPD_TWILIO_TO. The tests never change the account's
/// configuration; they place real, billed calls.
/// </summary>
public sealed class TwilioFactAttribute : FactAttribute
{
    public TwilioFactAttribute(TwilioCallShape shape)
    {
        TwilioAccount? account = TwilioAccount.Current;
        if (account is null)
        {
            Skip = "No Twilio account; set HPD_TWILIO_ACCOUNT_SID, HPD_TWILIO_AUTH_TOKEN, HPD_TWILIO_PUBLIC_URL, HPD_TWILIO_NUMBER_A, and HPD_TWILIO_NUMBER_B or HPD_TWILIO_TO.";
        }
        else if (shape == TwilioCallShape.TwoNumbers && account.NumberB is null)
        {
            Skip = "Set HPD_TWILIO_NUMBER_B (voice webhook POST {PUBLIC_URL}/phone/twilio) for the two-number call.";
        }
        else if (shape == TwilioCallShape.YourPhone && account.To is null)
        {
            Skip = "Set HPD_TWILIO_TO to your phone number for the manual call.";
        }
    }
}

internal sealed record TwilioAccount(string AccountSid, string AuthToken, string PublicUrl, string NumberA, string? NumberB, string? To, int LocalPort, bool Trial)
{
    public static readonly TwilioAccount? Current = Load();

    private static TwilioAccount? Load()
    {
        static string? Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
        string? sid = Get("HPD_TWILIO_ACCOUNT_SID");
        string? token = Get("HPD_TWILIO_AUTH_TOKEN");
        string? publicUrl = Get("HPD_TWILIO_PUBLIC_URL");
        string? numberA = Get("HPD_TWILIO_NUMBER_A");
        string? numberB = Get("HPD_TWILIO_NUMBER_B");
        string? to = Get("HPD_TWILIO_TO");
        if (sid is null || token is null || publicUrl is null || numberA is null || (numberB is null && to is null))
        {
            return null;
        }

        int port = int.TryParse(Get("HPD_TWILIO_LOCAL_PORT"), out int parsed) ? parsed : 5211;
        // HPD_TWILIO_TRIAL=1: the trial account delivers webhooks without X-Twilio-Signature, so the run
        // turns signature checks off and says so; everything else is verified as usual.
        bool trial = Get("HPD_TWILIO_TRIAL") is "1" or "true";
        return new TwilioAccount(sid, token, publicUrl.TrimEnd('/'), numberA, numberB, to, port, trial);
    }
}

/// <summary>
/// Real calls through Twilio (design section 5): signed webhooks and upgrades, tone both ways,
/// caller DTMF, contiguous timestamps, mark echoes, clear, and hang-up. Skipped without an account.
/// </summary>
[Collection(RealCallCollection.Name)]
public sealed class TwilioRealCallTests(ITestOutputHelper output)
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(60);

    [TwilioFact(TwilioCallShape.TwoNumbers)]
    public async Task AToB_SignedWebhooksAndUpgrades_ToneBothWays_Dtmf_Marks_Clear_HangUp()
    {
        TwilioAccount account = TwilioAccount.Current!;
        await using var server = await RealCallServer.StartAsync(account, output);

        CarrierAudioCall dialed = await server.DialAsync(new TwilioDialRequest
        {
            To = account.NumberB!,
            From = account.NumberA,
            RingingTimeout = TimeSpan.FromSeconds(30),
            ReportProgress = true
        });
        output.WriteLine($"Dialed {dialed.Id} ({dialed.State}).");

        // B's leg is the inbound call from A; A's leg is the dialed call, admitted after it plays 1234# to B.
        RealCallServer.Leg b = await server.WaitForCallAsync(call => call.Info.Direction == AudioCallDirection.Inbound, AnswerTimeout);
        RealCallServer.Leg a = await server.WaitForCallAsync(call => call.Id == dialed.Id, AnswerTimeout);
        Assert.Same(dialed, a.Call);
        output.WriteLine($"A {a.Call.Id} ({a.Call.Info.Direction}), B {b.Call.Id} from {b.Call.Info.From}.");
        Assert.Equal(AudioCallDirection.Outbound, a.Call.Info.Direction);
        Assert.Equal(account.NumberA, b.Call.Info.From);

        // Signatures: both webhooks and both upgrades.
        Assert.Empty(server.Rejections);
        Assert.True(server.Webhooks.Count >= 2, $"{server.Webhooks.Count} webhooks.");
        output.WriteLine($"Upgrades signed: {string.Join(", ", server.UpgradeSigned)}.");
        Assert.True(server.UpgradeSigned.All(signed => signed),
            "Twilio did not sign every media-socket upgrade: switch TwilioCarrierOptions.MediaSocketSignature's default to IfPresent (decision 6).");

        // DTMF: A's TwiML played 1234# before connecting.
        await TestAudio.WaitUntilAsync(() => b.Digits.Count >= 5, TimeSpan.FromSeconds(10), $"B received '{string.Concat(b.Digits.Select(d => d.Digit))}'.");
        Assert.Equal("1234#", string.Concat(b.Digits.Take(5).Select(d => d.Digit)));
        Assert.All(b.Digits, d => Assert.Equal(DtmfSource.Carrier, d.Source));

        // Tone both ways; the onset delay is the one-way latency for the clear check.
        long toneStart = Stopwatch.GetTimestamp();
        Task aTone = WriteToneAsync(a.Call, 1000, TimeSpan.FromSeconds(3));
        Task bTone = WriteToneAsync(b.Call, 440, TimeSpan.FromSeconds(3));
        await Task.WhenAll(aTone, bTone);
        await a.Call.OutboundAudio!.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await b.Call.OutboundAudio!.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(1000);
        double latencyMs = b.OnsetMs(1000, toneStart);
        double snrAtB = b.SnrDb(1000, toneStart, latencyMs);
        double snrAtA = a.SnrDb(440, toneStart, a.OnsetMs(440, toneStart));
        output.WriteLine($"A->B 1 kHz: onset {latencyMs:F0} ms, SNR {snrAtB:F1} dB; B->A 440 Hz SNR {snrAtA:F1} dB.");
        Assert.True(snrAtB >= 10, $"A->B SNR {snrAtB:F1} dB.");
        Assert.True(snrAtA >= 10, $"B->A SNR {snrAtA:F1} dB.");

        // Marks echoed; timestamps contiguous (settles ConcealTimestampGaps).
        CarrierAudioCallStatistics aStats = a.Call.CarrierStatistics;
        CarrierAudioCallStatistics bStats = b.Call.CarrierStatistics;
        output.WriteLine($"A: {aStats}. B: {bStats}.");
        Assert.True(aStats.MarksAcknowledged >= 1 && bStats.MarksAcknowledged >= 1, "Twilio echoed no marks.");
        Assert.True(bStats.ConcealedAudio < TimeSpan.FromMilliseconds(200),
            $"B concealed {bStats.ConcealedAudio.TotalMilliseconds:F0} ms of timestamp gaps on a clean call: Twilio's timestamps may be arrival times; consider ConcealTimestampGaps = false.");

        // Clear: A queues tone, clears after 1 s; B hears it stop within the one-way latency + 200 ms.
        using var stopWriting = new CancellationTokenSource();
        Task queued = WriteToneAsync(a.Call, 1000, TimeSpan.FromSeconds(4), stopWriting.Token);
        await Task.Delay(1000);
        stopWriting.Cancel();
        await queued;
        long clearedAt = Stopwatch.GetTimestamp();
        await a.Call.ClearOutboundAudioAsync();
        await Task.Delay(1500);
        double silentAfterMs = b.SilenceAfterMs(clearedAt);
        output.WriteLine($"Clear: B silent {silentAfterMs:F0} ms after the clear (one-way latency {latencyMs:F0} ms).");
        Assert.True(silentAfterMs <= latencyMs + 200, $"B heard the tone {silentAfterMs:F0} ms after the clear.");

        // Our hang-up of A ends B as remote hung up.
        var clock = Stopwatch.StartNew();
        await a.Call.HangUpAsync();
        await b.Call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(3));
        output.WriteLine($"B ended {clock.Elapsed.TotalMilliseconds:F0} ms after A's hang-up: {b.Call.End}.");
        Assert.Equal(AudioCallEnd.RemoteHungUp, b.Call.End);
        output.WriteLine($"Status callbacks: {string.Join(", ", server.Statuses.Select(s => s.Status))}.");
    }

    [TwilioFact(TwilioCallShape.YourPhone)]
    public async Task AToYourPhone_SignedWebhook_ToneMarksAndYourKeys_ThenHangUp()
    {
        TwilioAccount account = TwilioAccount.Current!;
        await using var server = await RealCallServer.StartAsync(account, output);

        // No progress events: Twilio has refused a trial call that asks for status callback events. The final
        // status callback, which every dial registers, is covered against the emulated Twilio.
        CarrierAudioCall dialed = await server.DialAsync(new TwilioDialRequest
        {
            To = account.To!,
            From = account.NumberA
        });
        output.WriteLine($"Dialed {dialed.Id}; answer your phone, listen for a tone, then press some keys.");
        if (account.Trial)
        {
            output.WriteLine("Trial account: webhook and upgrade signatures are not checked in this run.");
        }
        RealCallServer.Leg a = await server.WaitForCallAsync(call => call.Id == dialed.Id, AnswerTimeout);
        Assert.Empty(server.Rejections);
        output.WriteLine($"Upgrade signed: {string.Join(", ", server.UpgradeSigned)}.");

        await WriteToneAsync(a.Call, 440, TimeSpan.FromSeconds(3));
        await a.Call.OutboundAudio!.FlushAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(a.Call.CarrierStatistics.MarksAcknowledged >= 1, "Twilio echoed no marks.");
        await Task.Delay(TimeSpan.FromSeconds(10));
        output.WriteLine($"Keys pressed: '{string.Concat(a.Digits.Select(d => d.Digit))}'. Statistics: {a.Call.CarrierStatistics}.");

        await a.Call.HangUpAsync();
        Assert.Equal(AudioCallEnd.HungUp, a.Call.End);
    }

    private static async Task WriteToneAsync(AudioCall call, double frequency, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        IAudioSink sink = call.OutboundAudio!;
        int frames = (int)(duration.TotalMilliseconds / 20);
        try
        {
            for (int i = 0; i < frames && !cancellationToken.IsCancellationRequested; i++)
            {
                await sink.WriteAsync(TestAudio.Frame(TestAudio.Tone(160, frequency, amplitude: 0.25 * 32767, offset: i * 160)), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RealCallCollection
{
    public const string Name = "Real Twilio calls";
}

/// <summary>
/// Kestrel on the local port serving <see cref="DigitsFirstTwilio"/> as the application's carrier (<c>AddCarriers</c>), its
/// routes mapped by <c>MapAudioCalls</c> at <c>/phone</c>.
/// </summary>
internal sealed class RealCallServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly ConcurrentQueue<Leg> legs = new();

    private RealCallServer(TwilioAccount account, ITestOutputHelper output)
    {
        Twilio = new TwilioCarrier(new TwilioCarrierOptions
        {
            AccountSid = account.AccountSid,
            AuthToken = account.AuthToken,
            ValidateWebhookSignatures = !account.Trial,
            MediaSocketSignature = account.Trial ? CarrierSignatureMode.Off : CarrierSignatureMode.IfPresent,
            CallStatusChanged = status =>
            {
                Statuses.Enqueue(status);
                output.WriteLine($"Status: {status}.");
            }
        });
        Served = new DigitsFirstTwilio(Twilio, account.NumberB);

        WebApplicationBuilder web = WebApplication.CreateSlimBuilder();
        web.WebHost.UseUrls($"http://127.0.0.1:{account.LocalPort}");
        web.Logging.ClearProviders();
        web.Services
            .AddAudioCalls(async (call, cancellationToken) =>
            {
                var leg = new Leg((CarrierAudioCall)call);
                legs.Enqueue(leg);
                await leg.RunAsync(cancellationToken);
            })
            .AddCarriers(carriers =>
            {
                carriers.PublicBaseUrl = account.PublicUrl;
                carriers.Rejected = rejection =>
                {
                    Rejections.Enqueue(rejection);
                    output.WriteLine($"Rejected: {rejection}.");
                };
                carriers.Answer = (call, _) =>
                {
                    Webhooks.Enqueue(call);
                    return ValueTask.FromResult(CarrierAnswer.Connect());
                };
                carriers.Add(Served);
            });
        app = web.Build();
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            bool media = context.Request.Path.Value?.Contains("/media/", StringComparison.Ordinal) == true;
            if (media)
            {
                UpgradeSigned.Enqueue(context.Request.Headers.ContainsKey("X-Twilio-Signature"));
            }

            // Every request Twilio makes, with how it was answered, so a failed call shows where it stopped.
            string path = media ? context.Request.Path.Value![..(context.Request.Path.Value!.IndexOf("/media/", StringComparison.Ordinal) + 7)] + "{token}" : context.Request.Path.Value ?? "";
            output.WriteLine($"Request: {context.Request.Method} {path} host={context.Request.Host} proto={context.Request.Headers["X-Forwarded-Proto"]} upgrade={context.WebSockets.IsWebSocketRequest} signed={context.Request.Headers.ContainsKey("X-Twilio-Signature")} type={context.Request.ContentType}");
            output.WriteLine($"Header names: {string.Join(", ", context.Request.Headers.Keys.Order())}; user agent: {context.Request.Headers.UserAgent}");
            if (context.Request.HasFormContentType)
            {
                context.Request.EnableBuffering();
                IFormCollection form = await context.Request.ReadFormAsync();
                output.WriteLine($"Form fields: {string.Join(", ", form.Keys.Order())}");
                context.Request.Body.Position = 0;
            }
            try
            {
                await next(context);
                output.WriteLine($"Answered: {context.Request.Method} {path} -> {context.Response.StatusCode}");
            }
            catch (Exception exception)
            {
                output.WriteLine($"Failed: {context.Request.Method} {path} -> {exception.GetType().Name}: {exception.Message}");
                throw;
            }
        });
        app.MapAudioCalls(carrierPattern: "/phone");
    }

    public TwilioCarrier Twilio { get; }

    /// <summary>Gets the carrier the endpoint serves, which dials through <see cref="Twilio"/>.</summary>
    public DigitsFirstTwilio Served { get; }

    public Task<CarrierAudioCall> DialAsync(TwilioDialRequest request) => Served.DialAsync(request);

    public ConcurrentQueue<CarrierRejection> Rejections { get; } = new();

    public ConcurrentQueue<CarrierIncomingCall> Webhooks { get; } = new();

    public ConcurrentQueue<bool> UpgradeSigned { get; } = new();

    public ConcurrentQueue<TwilioCallStatus> Statuses { get; } = new();

    public static async Task<RealCallServer> StartAsync(TwilioAccount account, ITestOutputHelper output)
    {
        var server = new RealCallServer(account, output);
        await server.app.StartAsync();
        output.WriteLine($"Serving {account.PublicUrl}/phone/twilio on 127.0.0.1:{account.LocalPort}.");
        return server;
    }

    public async Task<Leg> WaitForCallAsync(Func<CarrierAudioCall, bool> match, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (legs.FirstOrDefault(leg => match(leg.Call)) is { } found)
            {
                return found;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The call did not reach the host in time.");
    }

    public async ValueTask DisposeAsync()
    {
        // Stopping the application ends the carrier endpoint's calls and disposes the host.
        await app.StopAsync();
        await app.DisposeAsync();
        Twilio.Dispose();
    }

    /// <summary>One admitted call: its inbound audio with arrival times and its DTMF, collected for the test.</summary>
    internal sealed class Leg(CarrierAudioCall call)
    {
        private readonly object gate = new();
        private readonly List<short> samples = [];
        private readonly List<long> frameArrivals = [];

        public CarrierAudioCall Call { get; } = call;

        public ConcurrentQueue<(char Digit, DtmfSource Source)> Digits { get; } = new();

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            Task dtmf = Task.Run(async () =>
            {
                await foreach (DtmfEvent digit in Call.ReadDtmfAsync(cancellationToken))
                {
                    Digits.Enqueue((DtmfDigits.ToChar(digit.Digit), digit.Source));
                }
            }, cancellationToken);
            try
            {
                IAudioSource inbound = Call.InboundAudio!;
                while (!cancellationToken.IsCancellationRequested)
                {
                    AudioReadResult read = await inbound.ReadAsync(cancellationToken);
                    if (!read.HasFrame)
                    {
                        break;
                    }

                    lock (gate)
                    {
                        frameArrivals.Add(Stopwatch.GetTimestamp());
                        samples.AddRange(MemoryMarshal.Cast<byte, short>(read.Frame.Data.Span).ToArray());
                    }
                }

                await Call.WaitForEndAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await dtmf;
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>Milliseconds from <paramref name="since"/> to the first 20 ms frame carrying the tone.</summary>
        public double OnsetMs(double frequency, long since)
        {
            lock (gate)
            {
                for (int frame = 0; frame < frameArrivals.Count; frame++)
                {
                    if (frameArrivals[frame] >= since && Frame(frame) is { } pcm && TestAudio.LevelDb(pcm) > -30 && TestAudio.SnrDb(pcm, frequency, 8000) > 6)
                    {
                        return TestAudio.Milliseconds(frameArrivals[frame] - since);
                    }
                }
            }

            return double.PositiveInfinity;
        }

        /// <summary>The tone's SNR over one second starting 500 ms after its onset.</summary>
        public double SnrDb(double frequency, long since, double onsetMs)
        {
            if (double.IsInfinity(onsetMs))
            {
                return double.NegativeInfinity;
            }

            lock (gate)
            {
                long start = since + (long)((onsetMs + 500) * Stopwatch.Frequency / 1000);
                int first = frameArrivals.FindIndex(arrival => arrival >= start);
                if (first < 0 || first + 50 > frameArrivals.Count)
                {
                    return double.NegativeInfinity;
                }

                return TestAudio.SnrDb(samples.GetRange(first * 160, 50 * 160).ToArray(), frequency, 8000);
            }
        }

        /// <summary>Milliseconds from <paramref name="since"/> to the last frame above -40 dBFS.</summary>
        public double SilenceAfterMs(long since)
        {
            lock (gate)
            {
                double last = 0;
                for (int frame = 0; frame < frameArrivals.Count; frame++)
                {
                    if (frameArrivals[frame] >= since && Frame(frame) is { } pcm && TestAudio.LevelDb(pcm) > -40)
                    {
                        last = TestAudio.Milliseconds(frameArrivals[frame] - since);
                    }
                }

                return last;
            }
        }

        private short[]? Frame(int index) =>
            (index + 1) * 160 <= samples.Count ? samples.GetRange(index * 160, 160).ToArray() : null;
    }
}

/// <summary>
/// Twilio with one change for the two-number call: a dialed call's TwiML pauses and plays
/// <c>1234#</c> before connecting, so the other leg receives the digits as caller DTMF. It is the
/// carrier the endpoint serves, so it dials through Twilio's REST client and ends dialed calls from
/// Twilio's final statuses itself.
/// </summary>
internal sealed class DigitsFirstTwilio(TwilioCarrier twilio, string? digitsTo) : Carrier
{
    public async Task<CarrierAudioCall> DialAsync(TwilioDialRequest request)
    {
        string from = request.From!;
        _ = TwilioCarrier.BuildDialForm(request, from, "https://validation.invalid/twilio");
        return await DialCoreAsync(
            new CarrierDialRequest { To = request.To, From = from, RingingTimeout = request.RingingTimeout ?? TwilioCarrier.DefaultRingingTimeout },
            (webhookUrl, cancellationToken) => twilio.PlaceAsync(request, from, webhookUrl, cancellationToken),
            CancellationToken.None);
    }

    public override string Name => twilio.Name;

    public override IReadOnlyList<string> ExtraWebhookPaths => twilio.ExtraWebhookPaths;

    public override ICarrierCallControl? CallControl => twilio.CallControl;

    public override bool ValidateWebhook(CarrierHttpRequest request) => twilio.ValidateWebhook(request);

    public override bool ValidateMediaSocket(CarrierHttpRequest upgrade) => twilio.ValidateMediaSocket(upgrade);

    public override CarrierIncomingCall ReadIncomingCall(CarrierHttpRequest request) => twilio.ReadIncomingCall(request);

    public override CarrierHttpResponse Connect(CarrierIncomingCall call, string streamUrl, IReadOnlyDictionary<string, string> parameters)
    {
        CarrierHttpResponse response = twilio.Connect(call, streamUrl, parameters);
        // Only the leg dialed to number B plays digits, for B to receive; a person's phone hears none.
        return call.Direction == AudioCallDirection.Outbound && digitsTo is not null && call.To == digitsTo
            ? response with { Body = response.Body!.Replace("<Response><Connect>", "<Response><Pause length=\"2\" /><Play digits=\"1234#\" /><Connect>", StringComparison.Ordinal) }
            : response;
    }

    public override CarrierHttpResponse Reject(CarrierRejectReason reason) => twilio.Reject(reason);

    public override ICarrierProtocol CreateProtocol() => twilio.CreateProtocol();

    public override bool Matches(CarrierCallInfo start, CarrierIncomingCall? fromToken) => twilio.Matches(start, fromToken);

    public override async ValueTask<CarrierHttpResponse> HandleExtraWebhookAsync(string path, CarrierHttpRequest request, CancellationToken cancellationToken)
    {
        CarrierHttpResponse response = await twilio.HandleExtraWebhookAsync(path, request, cancellationToken);
        if (response.Status == 204 && request.Form is { } form &&
            form.FirstOrDefault(field => field.Key == "CallSid").Value is { } callSid &&
            form.FirstOrDefault(field => field.Key == "CallStatus").Value is { } status &&
            TwilioCarrier.TryMapOutcome(status, out AudioCallFailure? failure))
        {
            EndDialedCall(callSid, failure);
        }

        return response;
    }
}
