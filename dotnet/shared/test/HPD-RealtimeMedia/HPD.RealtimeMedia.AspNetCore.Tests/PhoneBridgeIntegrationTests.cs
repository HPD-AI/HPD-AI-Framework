#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using HPD.Audio.Bridging;
using HPD.Calls;
using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Tests;
using HPD.Calls.Carriers.Twilio;
using HPD.Calls.Carriers.Twilio.Tests;
using HPD.Audio.Primitives;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

[CollectionDefinition(nameof(PhoneBridgeIntegrationTests), DisableParallelization = true)]
public sealed class PhoneBridgeCollection;

/// <summary>
/// A phone call and a browser call bridged on one host: the emulated Twilio drives a carrier call
/// through <c>AddTwilio</c> and <c>MapCalls</c> with signed webhooks and a signed media socket, a
/// loopback <see cref="WebRtcCall"/> stands in for the browser through <c>AddWebRtc</c> with
/// Opus, and the application's handler pairs the two with <see cref="AudioBridge.RunAsync"/>.
/// <para>
/// Both ends send and hear audio in real time and its quality is measured, so the tests run alone: beside the rest of the
/// assembly, which starts many hosts and peer connections at once, the thread pool that paces both senders and runs both
/// legs falls 100 ms and more behind, and the audio has gaps that say nothing about the bridge.
/// </para>
/// </summary>
[Collection(nameof(PhoneBridgeIntegrationTests))]
public sealed class PhoneBridgeIntegrationTests(ITestOutputHelper output)
{
    private const string WebhookUrl = "http://localhost/phone/twilio";
    private const int PhoneRate = 8000;
    private const int PhoneFrame = 160;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task PhoneAndBrowser_HearEachOther_AndThePhoneHangingUpClosesTheBrowserLeg()
    {
        await using Rig rig = await Rig.StartAsync();

        // Two and a half seconds of audio each way; the last second is measured.
        await TestAudio.WaitUntilAsync(() => rig.BrowserHeard.SampleCount >= 48000 * 2 * 5 / 2, Timeout, "The browser did not hear 2.5 s of the phone.");
        await TestAudio.WaitUntilAsync(() => rig.Twilio.ReceivedAudio().Length >= PhoneRate * 5 / 2, Timeout, "The phone did not hear 2.5 s of the browser.");

        (int Samples, int Rate, AudioRecoveryKind Recovery, AudioFrameFlags Flags, int Offset)[] frames = rig.BrowserHeard.FrameList();
        Assert.All(frames, frame => Assert.Equal(48000, frame.Rate));
        short[] browserLeft = Left(rig.BrowserHeard.Samples());
        short[] heardByBrowser = browserLeft[^48000..];
        double sentLevel = TestAudio.LevelDb(rig.PhoneTone);
        double browserLevel = TestAudio.LevelDb(heardByBrowser);
        double browserSnr = MedianSnrDb(heardByBrowser, 1000, 48000);

        short[] heardByPhone = rig.Twilio.ReceivedAudio()[^PhoneRate..];
        double phoneLevel = TestAudio.LevelDb(heardByPhone);
        double phoneSnr = MedianSnrDb(heardByPhone, 440, PhoneRate);
        output.WriteLine($"phone -> browser: 1 kHz at {browserLevel:F2} dBFS (sent {sentLevel:F2} dBFS), median SNR {browserSnr:F1} dB, whole-second SNR {TestAudio.SnrDb(heardByBrowser, 1000, 48000):F1} dB");
        output.WriteLine($"browser -> phone: 440 Hz at {phoneLevel:F2} dBFS (sent {sentLevel:F2} dBFS), median SNR {phoneSnr:F1} dB, whole-second SNR {TestAudio.SnrDb(heardByPhone, 440, PhoneRate):F1} dB");

        Assert.InRange(browserLevel - sentLevel, -3, 3);
        Assert.True(browserSnr >= 20, $"Phone to browser SNR was {browserSnr:F1} dB.");
        Assert.InRange(phoneLevel - sentLevel, -3, 3);
        Assert.True(phoneSnr >= 20, $"Browser to phone SNR was {phoneSnr:F1} dB.");
        Assert.Equal(0, rig.Twilio.WrongStream);
        Assert.Equal(0, rig.Twilio.UnknownMessages);

        // The phone hangs up: the stream stops, and the bridge hangs up the browser leg.
        rig.StopPhoneAudio();
        long stopped = Stopwatch.GetTimestamp();
        rig.Twilio.SendStop();
        await rig.Browser.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(1));
        output.WriteLine($"browser leg closed {TestAudio.Milliseconds(Stopwatch.GetTimestamp() - stopped):F0} ms after the stop");

        Assert.Equal(CallState.Closed, rig.Browser.State);
        Assert.Equal(CallEnd.HungUp, rig.Browser.End);
        await rig.Phone.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(CallEnd.RemoteHungUp, rig.Phone.End);
        await rig.Bridged.WaitAsync(Timeout);
        Assert.Equal(0, rig.Api.Count);
    }

    [Fact]
    public async Task TheBrowserHangingUp_EndsThePhoneCallThroughTwilioRest()
    {
        await using Rig rig = await Rig.StartAsync();
        await TestAudio.WaitUntilAsync(() => rig.Twilio.ReceivedAudio().Length >= PhoneRate / 2, Timeout, "The phone heard nothing from the browser.");

        // The browser hangs up through the signaling route.
        rig.StopPhoneAudio();
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/offer") { Content = JsonContent.Create(new JsonObject { ["pc_id"] = rig.Browser.Id }, HttpTestJsonContext.Default.JsonObject) };
        using HttpResponseMessage response = await rig.Client.SendAsync(request);
        long hungUp = Stopwatch.GetTimestamp();

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await rig.Phone.WaitForEndAsync().WaitAsync(Timeout);
        await TestAudio.WaitUntilAsync(() => rig.Api.Count >= 1, Timeout, "No REST hang-up reached Twilio.");
        output.WriteLine($"REST hang-up {TestAudio.Milliseconds(rig.Api.Requests[0].Timestamp - hungUp):F0} ms after the DELETE");

        Assert.Equal(CallEnd.RemoteHungUp, rig.Browser.End);
        Assert.Equal(CallEnd.HungUp, rig.Phone.End);
        RecordedRequest hangUp = Assert.Single(rig.Api.Requests);
        Assert.Equal(HttpMethod.Post, hangUp.Method);
        Assert.EndsWith($"/2010-04-01/Accounts/{TwilioTestValues.AccountSid}/Calls/{TwilioTestValues.CallSid}.json", hangUp.Url, StringComparison.Ordinal);
        Assert.Equal([new KeyValuePair<string, string>("Status", "completed")], hangUp.Form);
        await rig.Twilio.Closed.WaitAsync(Timeout);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, rig.Twilio.CloseStatus);
        await rig.Bridged.WaitAsync(Timeout);
    }

    /// <summary>
    /// The median SNR of the tone over ten 100 ms blocks. One late or concealed frame on a loaded
    /// machine shifts the tone's phase, which ruins a single fit over the whole second but leaves
    /// most blocks intact; audio that does not carry the tone fails every block.
    /// </summary>
    private static double MedianSnrDb(short[] samples, double frequency, int rate)
    {
        int block = samples.Length / 10;
        double[] snrs = new double[10];
        for (int i = 0; i < snrs.Length; i++)
        {
            snrs[i] = TestAudio.SnrDb(samples.AsSpan(i * block, block), frequency, rate);
        }

        Array.Sort(snrs);
        return (snrs[4] + snrs[5]) / 2;
    }

    /// <summary>Interleaved stereo to its left channel.</summary>
    private static short[] Left(short[] stereo)
    {
        var left = new short[stereo.Length / 2];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = stereo[2 * i];
        }

        return left;
    }

    /// <summary>
    /// The host (test server, <c>AddCalls</c> with WebRTC and Twilio, a handler that pairs
    /// a phone call with a browser call), a connected loopback browser sending 440 Hz, and the
    /// emulated Twilio sending 1 kHz in real time.
    /// </summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly WebApplication app;
        private readonly WebRtcCall client;
        private readonly CancellationTokenSource sending = new();
        private Task browserAudio = Task.CompletedTask;
        private Task phoneAudio = Task.CompletedTask;

        private Rig(WebApplication app, WebRtcCall client, FakeTwilioApi api, Pairing pairing)
        {
            this.app = app;
            this.client = client;
            Api = api;
            Pairing = pairing;
            Client = app.GetTestClient();
        }

        public HttpClient Client { get; }

        public FakeTwilioApi Api { get; }

        public Pairing Pairing { get; }

        public FakeTwilio Twilio { get; private set; } = null!;

        public CollectingSink BrowserHeard { get; } = new(48000 * 2 * 30);

        public short[] PhoneTone { get; } = TestAudio.Tone(PhoneRate);

        /// <summary>Gets the host's browser leg.</summary>
        public Call Browser { get; private set; } = null!;

        /// <summary>Gets the host's phone leg.</summary>
        public CarrierCall Phone { get; private set; } = null!;

        /// <summary>Gets a task that completes when the host's bridge returns.</summary>
        public Task Bridged => Pairing.Bridged;

        public static async Task<Rig> StartAsync()
        {
            var api = new FakeTwilioApi();
            var pairing = new Pairing();
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddCalls(pairing.HandleAsync)

                // The browser leg plays received audio out in real time into the bridge: jitter buffer on.
                .AddWebRtc(webrtc => webrtc with { Calls = RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback, JitterBuffer = new() } })
                .AddTwilio(_ => TwilioTestValues.Options(api));
            WebApplication app = builder.Build();
            app.UseWebSockets();
            app.MapCalls();
            await app.StartAsync();

            WebRtcCall client = await WebRtcCall.OfferAsync(
                RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback, JitterBuffer = new() });
            var rig = new Rig(app, client, api, pairing);
            try
            {
                await rig.ConnectBrowserAsync();
                await rig.ConnectPhoneAsync();
                await Task.WhenAny(pairing.Started, pairing.Bridged).Unwrap().WaitAsync(Timeout);
                return rig;
            }
            catch
            {
                await rig.DisposeAsync();
                throw;
            }
        }

        public void StopPhoneAudio() => sending.Cancel();

        public async ValueTask DisposeAsync()
        {
            sending.Cancel();
            await Task.WhenAll(browserAudio, phoneAudio);
            await client.DisposeAsync();
            if (Twilio is not null)
            {
                await Twilio.DisposeAsync();
            }

            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            sending.Dispose();
        }

        private async Task ConnectBrowserAsync()
        {
            using HttpResponseMessage offered = await Client.PostAsJsonAsync("/offer", new JsonObject { ["sdp"] = client.LocalDescription.Sdp, ["type"] = "offer" }, HttpTestJsonContext.Default.JsonObject);
            Assert.Equal(HttpStatusCode.OK, offered.StatusCode);
            JsonObject answer = (await offered.Content.ReadFromJsonAsync(HttpTestJsonContext.Default.JsonObject))!;
            await client.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = (string)answer["sdp"]! });
            await client.WaitForConnectedAsync().WaitAsync(Timeout);
            Browser = await Pairing.Browser.WaitAsync(Timeout);
            Assert.Equal((string)answer["pc_id"]!, Browser.Id);
            Assert.NotNull(client.Audio.Outbound?.PreferredFormat);
            AudioFormat format = client.Audio.Outbound!.PreferredFormat!.Value;
            Assert.Equal(48000, format.SampleRate);
            Assert.Equal(2, format.ChannelCount);
            browserAudio = Task.Run(() => SendBrowserToneAsync(format, sending.Token));
            _ = Task.Run(() => ReadBrowserInboundAsync(sending.Token));
        }

        private async Task ConnectPhoneAsync()
        {
            KeyValuePair<string, string>[] form =
            [
                new("AccountSid", TwilioTestValues.AccountSid),
                new("CallSid", TwilioTestValues.CallSid),
                new("Direction", "inbound"),
                new("From", "+14158675309"),
                new("To", "+18005551212")
            ];
            using var webhook = new HttpRequestMessage(HttpMethod.Post, "/phone/twilio") { Content = new FormUrlEncodedContent(form) };
            webhook.Headers.Add("X-Twilio-Signature", TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, WebhookUrl, form));
            using HttpResponseMessage response = await Client.SendAsync(webhook);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/xml", response.Content.Headers.ContentType?.MediaType);
            XDocument twiml = XDocument.Parse(await response.Content.ReadAsStringAsync());
            string streamUrl = twiml.Root!.Element("Connect")!.Element("Stream")!.Attribute("url")!.Value;
            Assert.StartsWith("ws://localhost/phone/twilio/media/", streamUrl, StringComparison.Ordinal);

            WebSocketClient sockets = app.GetTestServer().CreateWebSocketClient();
            string signature = TwilioCarrier.ComputeSignature(TwilioTestValues.AuthToken, streamUrl, []);
            sockets.ConfigureRequest = request => request.Headers["X-Twilio-Signature"] = signature;
            using var timeout = new CancellationTokenSource(Timeout);
            WebSocket socket = await sockets.ConnectAsync(new Uri(streamUrl), timeout.Token);
            Twilio = new FakeTwilio(socket);
            Twilio.SendConnected();
            Twilio.SendStart();
            Phone = await Pairing.Phone.WaitAsync(Timeout);
            Assert.Equal(TwilioTestValues.CallSid, Phone.Id);
            phoneAudio = Task.Run(() => SendPhoneToneAsync(sending.Token));
        }

        /// <summary>Sends 1 kHz from the phone in 20 ms media messages on a real-time schedule, catching up after a late tick.</summary>
        private async Task SendPhoneToneAsync(CancellationToken cancellationToken)
        {
            using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
            long start = Stopwatch.GetTimestamp();
            long sent = 0;
            try
            {
                while (await tick.WaitForNextTickAsync(cancellationToken))
                {
                    long due = (long)(Stopwatch.GetElapsedTime(start).TotalMilliseconds / 20) + 1;
                    for (; sent < due; sent++)
                    {
                        int offset = (int)(sent * PhoneFrame % PhoneRate);
                        Twilio.SendMedia(PhoneTone.AsSpan(offset, PhoneFrame), sent * 20, sent + 1);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>Sends 440 Hz from the browser in 20 ms stereo frames on a real-time schedule.</summary>
        private async Task SendBrowserToneAsync(AudioFormat format, CancellationToken cancellationToken)
        {
            int perFrame = format.SampleRate / 50;
            short[] mono = TestAudio.Tone(format.SampleRate, frequency: 440, rate: format.SampleRate);
            using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
            long start = Stopwatch.GetTimestamp();
            long sent = 0;
            try
            {
                while (await tick.WaitForNextTickAsync(cancellationToken))
                {
                    long due = (long)(Stopwatch.GetElapsedTime(start).TotalMilliseconds / 20) + 1;
                    for (; sent < due; sent++)
                    {
                        var interleaved = new short[perFrame * format.ChannelCount];
                        int offset = (int)(sent * perFrame % format.SampleRate);
                        for (int i = 0; i < perFrame; i++)
                        {
                            for (int channel = 0; channel < format.ChannelCount; channel++)
                            {
                                interleaved[(i * format.ChannelCount) + channel] = mono[offset + i];
                            }
                        }

                        client.Audio.Outbound!.TryWrite(new AudioFrame
                        {
                            Data = MemoryMarshal.AsBytes(interleaved.AsSpan()).ToArray(),
                            Format = format,
                            SamplesPerChannel = perFrame
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        /// <summary>Copies what the browser hears into <see cref="BrowserHeard"/>.</summary>
        private async Task ReadBrowserInboundAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    AudioReadResult read = await client.Audio.Inbound!.ReadAsync(cancellationToken);
                    if (!read.HasFrame)
                    {
                        return;
                    }

                    AudioFrame frame = read.Frame;
                    BrowserHeard.TryWrite(new AudioFrameView(frame.Data.Span, frame.Format, frame.SamplesPerChannel));
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or CallException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>The host's handler: it pairs the first phone call with the first browser call and bridges them.</summary>
    private sealed class Pairing
    {
        private readonly TaskCompletionSource<Call> browser = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<CarrierCall> phone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource bridged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Call> Browser => browser.Task;

        public Task<CarrierCall> Phone => phone.Task;

        /// <summary>Gets a task that completes when the bridge has started.</summary>
        public Task Started => started.Task;

        /// <summary>Gets a task that completes when the bridge returns, faulted when it failed.</summary>
        public Task Bridged => bridged.Task;

        public async Task HandleAsync(Call call, CancellationToken cancellationToken)
        {
            if (call is CarrierCall carrierCall)
            {
                phone.TrySetResult(carrierCall);
                Call partner = await browser.Task.WaitAsync(cancellationToken);
                try
                {
                    await partner.WaitForConnectedAsync(cancellationToken);
                    started.TrySetResult();
                    await AudioBridge.RunAsync(carrierCall, partner, cancellationToken: cancellationToken);
                    bridged.TrySetResult();
                }
                catch (Exception exception)
                {
                    started.TrySetException(exception);
                    bridged.TrySetException(exception);
                }

                return;
            }

            browser.TrySetResult(call);

            // The phone call's handler runs the bridge, which hangs this call up when the phone does.
            await call.WaitForEndAsync();
        }
    }
}
