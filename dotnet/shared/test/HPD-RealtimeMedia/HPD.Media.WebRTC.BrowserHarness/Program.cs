// A manual interop harness: Chrome calls HPD through the TypeScript client and the ASP.NET Core
// mapping, both built from the same signaling contract.
// Build the client first: (cd typescript/hpd-realtime-media-client && npm install && npm run build)
// Usage: dotnet run -- [--port 5199] [--address 10.0.0.29] [--libopus /path/to/another/libopus]
// Open http://localhost:<port>/; add ?srtp=gcm for AES-GCM only.
// DTMF scenario: start a call ("Start (browser offers)"), then "Run DTMF scenario": the page sends "1234#" with
// RTCDTMFSender.insertDTMF(tones, 100, 70) through call.sendDtmf, HPD reads it with ReadDtmfAsync (/status "dtmf"),
// then POST /dtmf/send?digits=9 makes HPD send "9" (RFC 4733) and the page detects 852 + 1477 Hz in the played audio.
// SIP bridge scenario (design 12.4 of T-S7): --sip 127.0.0.1:5060 [--sip-extension bridge-test] [--recording <wav>]
// adds a SIP endpoint (AddSip) beside the browser routes, so its calls run through the same handler. Each browser call then dials sip:<extension>@<peer> through it (From
// "hpd", the Asterisk endpoint of the interop compose) and bridges the two calls with CallBridge. The page's "Run SIP
// bridge scenario" measures both directions: the Asterisk extension records what it hears (the browser's 440 Hz tone;
// /sip/status reads the WAV at --recording and reports its SNR), plays 1020 Hz (the page measures its SNR), and reads the
// page's "1234#" (RFC 4733 from Chrome, forwarded by the bridge as RFC 4733), then sends it back followed by '#'.
// Automated run: ci/chrome-interop.mjs starts this harness, drives the page over WebDriver and asserts the design 12.4 Chrome
// checks. It uses --loss <rate> [--loss-seed <n>] (wraps the selected datagram path of an "HPD offers" call with a seeded random drop
// of SRTP and SRTCP in both directions; POST /loss?rate=0.05&seed=7 changes it while that call runs) and the bandwidth/feedback
// fields of /status.
// Video: ci/browser-video.mjs runs the acceptance paths on /video, in Chrome, Firefox and Safari. Its calls use /video/offer, or /video/sharp/offer where
// HPD must keep the size (maintain-resolution); /video/shared-tab is the tab that its screen-sound path shares; the same two under /shaped go through the UDP relay (UdpShaper.cs), whose
// network POST /net?loss=&delayMs=&kbps=&seed= sets for the calls placed after it, and POST /net/cut?media=&signaling= (true
// or false, each) cuts or mends while they run. --shaper-test measures the relay and exits.
// LiveKit: ci/livekit-chrome.mjs adds --livekit <url> --livekit-client <dist of the npm package> (LiveKitHarness.cs), which serves
// /livekit and joins the server's rooms as an agent. ci/browser-video.mjs also drives /browser, the page with the browser's
// own camera and microphone.

using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using HPD.Calls.Rtp;
using HPD.Calls;
using HPD.Calls.Bridging;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.LiveKit;
using HPD.Calls.Sip;
using HPD.Calls.WebRTC;
using HPD.Media.Sip;
using HPD.Media.RtpTransport;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.Hosting;
using HPD.Video.Pipeline;
using Microsoft.Extensions.FileProviders;

if (args.Contains("--shaper-test"))
{
    (bool passed, object report) = ShaperTest.Measure();
    Console.WriteLine(JsonSerializer.Serialize(report));
    return passed ? 0 : 1;
}

int port = 5199;
string? libOpusPath = null;
IPAddress? address = null;
string? sipPeer = null;
string sipExtension = "bridge-test";
string? recording = null;
double lossRate = -1;
int lossSeed = 1;
int? sendQueueMs = null;
Uri? liveKit = null;
string? liveKitClient = null;
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i]); break;
        // The size of the video harness's pictures, both ways, as "1280x720".
        case "--size":
            string[] size = args[++i].Split('x');
            Source.Resize(int.Parse(size[0]), int.Parse(size[1]));
            break;
        case "--libopus": libOpusPath = args[++i]; break;
        case "--address": address = IPAddress.Parse(args[++i]); break;
        case "--sip": sipPeer = args[++i]; break;
        case "--sip-extension": sipExtension = args[++i]; break;
        case "--recording": recording = args[++i]; break;
        case "--loss": lossRate = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        // How long a picture may wait in the send queue of /video/offer calls (V-S8 design M6).
        case "--send-queue": sendQueueMs = int.Parse(args[++i]); break;
        case "--loss-seed": lossSeed = int.Parse(args[++i]); break;
        case "--livekit": liveKit = new Uri(args[++i]); break;
        case "--livekit-client": liveKitClient = args[++i]; break;
    }
}

address ??= FindLanAddress();
LibOpusCodecProviderFactory? opus = null;
if (libOpusPath is not null && !LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = libOpusPath }, out opus, out string? opusError))
{
    Console.WriteLine($"libopus unavailable ({opusError}); offering PCMU only.");
}

// The defaults bring Opus from the bundled libopus; --libopus swaps in another build.
PacketLoss? loss = lossRate < 0 ? null : new PacketLoss(lossRate, lossSeed);
var probe = new Probe(loss);
WebRtcCallOptions defaults = RealtimeMediaDefaults.WebRtc;
WebRtcCallOptions options = defaults with
{
    AdvertisedAddress = address,
    RtcpInterval = TimeSpan.FromSeconds(2),
    Codecs = opus is null ? RealtimeMediaDefaults.Codecs : [RtpAudioCodec.Opus(new OpusCodecFactory(opus)), RtpAudioCodec.Pcmu()]
};
string codec = opus?.Version ?? RealtimeMediaDefaults.OpusVersion ?? "PCMU";

// One handler runs every call, whichever route admitted it: browser calls on either offer route, and in the SIP bridge
// scenario the SIP calls the bridge places (which the bridge drives, so their handler only waits).
SipBridge? sipBridge = sipPeer is null ? null : new SipBridge(address, sipPeer, sipExtension, recording);
WebRtcCall? offered = null;

// The video routes carry video (libvpx from the bundled package); every other route's calls are audio only.
var videoCalls = new VideoCalls();
using var shaped = new ShapedSignaling(address);
WebRtcCallOptions videoOptions = options with
{
    Video = sendQueueMs is { } queued
        ? RealtimeMediaDefaults.Video with { Send = RealtimeMediaDefaults.Video.Send with { MaxSendQueue = TimeSpan.FromMilliseconds(queued) } }
        : RealtimeMediaDefaults.Video
};
RtpVideoOptions sharp = videoOptions.Video!;
WebRtcCallOptions sharpOptions = options with
{
    Video = sharp with
    {
        Send = sharp.Send with { Degradation = VideoDegradationPreference.MaintainResolution },
        ScreenSend = sharp.ScreenSend with { Degradation = VideoDegradationPreference.MaintainResolution }
    }
};

var bridges = new BridgeHarness();
WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls($"http://localhost:{port}");
ICallsBuilder audioCalls = builder.Services
    .AddCalls((call, ct) => call switch
    {
        WebRtcCall browser when bridges.Armed => bridges.RunAsync(browser, ct),
        WebRtcCall browser when browser.Video.IsSupported => videoCalls.RunAsync(browser, ct),
        WebRtcCall browser when sipBridge is not null => sipBridge.RunAsync(browser, ct),
        WebRtcCall browser => RunProbe(browser, ct),
        LiveKitCall participant => videoCalls.RunAsync(participant, ct),
        _ => Task.Delay(Timeout.Infinite, ct)
    })
    // The whole server side of a browser call, at /offer (in the OpenAPI document) and, AES-GCM only, at /gcm/offer.
    .AddWebRtc(webrtc => webrtc with { OpenApi = true, Calls = options })
    .AddWebRtc(webrtc => webrtc with { Pattern = "/video/offer", Calls = videoOptions })
    .AddWebRtc(webrtc => webrtc with { Pattern = "/video/sharp/offer", Calls = sharpOptions })
    .AddWebRtc(webrtc => webrtc with { Pattern = "/shaped/video/offer", Calls = videoOptions })
    .AddWebRtc(webrtc => webrtc with { Pattern = "/shaped/video/sharp/offer", Calls = sharpOptions })
    .AddWebRtc(webrtc => webrtc with { Pattern = "/gcm/offer", Calls = options with { SrtpProfiles = [SrtpProtectionProfile.AeadAes128Gcm] } });
if (sipBridge is not null)
{
    audioCalls.AddSip(_ => sipBridge.EndpointOptions);
}

LiveKitHarness? rooms = liveKit is null ? null : new LiveKitHarness(liveKit, address);
if (rooms is not null)
{
    audioCalls.AddLiveKit(_ => rooms.Options);
}

WebApplication app = builder.Build();
Stalls.Watch();
sipBridge?.Attach(app.Services.GetRequiredService<SipEndpoint>());

// The browser side: the built client, straight from the TypeScript package.
string client = Path.Combine(FindRepository(), "typescript", "hpd-realtime-media-client", "dist");
app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(client), RequestPath = "/client" });
app.MapGet("/", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!, "text/html; charset=utf-8"));
app.Use(next => context => shaped.HandleAsync(context, next));
app.MapCalls();
app.MapGet("/video", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("video.html")!, "text/html; charset=utf-8"));
app.MapGet("/video/shared-tab", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("shared-tab.html")!, "text/html; charset=utf-8"));
app.MapGet("/video/size.js", () => Results.Text($"export const WIDTH = {Source.Width}, HEIGHT = {Source.Height};\n", "text/javascript; charset=utf-8"));
app.MapGet("/video/source.js", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("video-source.js")!, "text/javascript; charset=utf-8"));
app.MapGet("/browser", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("browser.html")!, "text/html; charset=utf-8"));
app.MapGet("/video/watch.js", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("video-watch.js")!, "text/javascript; charset=utf-8"));
var videoJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
app.MapGet("/video/status", async (string id, int? camera, int? screen, int? windows, int? beeps, int? sides, int? sideBeeps) => await videoCalls.FindAsync(id) is { } probe
    ? Results.Json(probe.Status(camera ?? 0, screen ?? 0, windows ?? 0, beeps ?? 0, sides ?? 0, sideBeeps ?? 0), videoJson)
    : Results.NotFound());
app.MapPost("/video/control", async (string id, string command, int? value) => await videoCalls.FindAsync(id) is { } probe
    ? Results.Json(await probe.ControlAsync(command, value ?? 0), videoJson)
    : Results.NotFound());
app.MapPost("/bridge/arm", async (bool? phone) => Results.Json(await bridges.ArmAsync(phone ?? false), videoJson));
app.MapGet("/bridge/status", (int? handed, int? heard) => Results.Json(bridges.Status(handed ?? 0, heard ?? 0), videoJson));
app.MapPost("/bridge/play", (string side, int hertz, int milliseconds) => Results.Json(bridges.Play(side, hertz, milliseconds), videoJson));
app.MapPost("/video/reads", (int camera) =>
{
    videoCalls.ReadCameraAtStart = camera != 0;
    return Results.Json(new { camera }, videoJson);
});
app.MapPost("/net", (double? loss, int? delayMs, int? kbps, int? seed) =>
{
    shaped.Settings = new LinkSettings(loss ?? 0, delayMs ?? 0, kbps ?? 0, seed ?? 1);
    return Results.Json(shaped.Settings, videoJson);
});
app.MapPost("/net/cut", (bool? media, bool? signaling) => Results.Json(shaped.Cut(media ?? false, signaling ?? false), videoJson));
app.MapGet("/net/status", (string id) => shaped.Status(id) is { } status ? Results.Json(status, videoJson) : Results.NotFound());
app.MapGet("/stalls", (double from) => Results.Json(Stalls.Since(from), videoJson));
app.MapOpenApi();
rooms?.Map(app, liveKitClient, videoJson);

// HPD as offerer, outside the client's scope: the page answers by hand.
app.MapGet("/hpd-offer", async () =>
{
    probe.Mode = "HPD offers";
    offered = await WebRtcCall.OfferAsync(options);
    return Results.Text(offered.LocalDescription.Sdp, "application/sdp");
});
app.MapPost("/hpd-answer", async (HttpRequest request) =>
{
    WebRtcCall call = offered ?? throw new InvalidOperationException("No HPD offer is pending.");
    // The path is selected during AcceptAnswerAsync, so the lossy wrapper goes in before it (a browser-offered call reaches its handler
    // already connected, too late for the wrapper).
    loss?.Install(call);
    await call.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = await new StreamReader(request.Body).ReadToEndAsync() });
    _ = Task.Run(async () => { await probe.RunAsync(call, CancellationToken.None); await call.DisposeAsync(); });
    return Results.Text("ok");
});
app.MapGet("/status", () => Results.Text(probe.Status(), "application/json"));
app.MapPost("/loss", (HttpRequest request) =>
{
    if (loss is null)
    {
        return Results.Text("{\"error\":\"start the harness with --loss <rate> to install the lossy path\"}", "application/json", statusCode: 409);
    }

    double rate = double.Parse(request.Query["rate"].FirstOrDefault() ?? "0", System.Globalization.CultureInfo.InvariantCulture);
    int? seed = int.TryParse(request.Query["seed"].FirstOrDefault(), out int parsed) ? parsed : null;
    loss.Set(rate, seed);
    return Results.Text(loss.Status(), "application/json");
});
app.MapGet("/sip/status", () => Results.Text(sipBridge?.Status() ?? "{\"enabled\":false}", "application/json"));

// The DTMF scenario's server half: HPD sends digits to the browser (RFC 4733 when negotiated) and reports when the
// last end packet is out.
app.MapPost("/dtmf/send", async (HttpRequest request) =>
{
    string digits = request.Query["digits"].FirstOrDefault() ?? "9";
    return Results.Text(await probe.SendDtmfAsync(digits), "application/json");
});

Console.WriteLine($"HPD WebRTC harness on http://localhost:{port}/ (ICE address {address}, codec {codec}, client {client})" +
                  (sipPeer is null ? string.Empty : $"; SIP bridge to sip:{sipExtension}@{sipPeer}"));
await app.RunAsync();
return 0;

Task RunProbe(WebRtcCall browser, CancellationToken ct)
{
    probe.Mode = "browser offers";
    return probe.RunAsync(browser, ct);
}

static string FindRepository()
{
    for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
        if (Directory.Exists(Path.Combine(directory.FullName, "typescript", "hpd-realtime-media-client")))
        {
            return directory.FullName;
        }
    }

    throw new DirectoryNotFoundException("Could not locate typescript/hpd-realtime-media-client.");
}

static IPAddress FindLanAddress()
{
    foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        {
            continue;
        }

        foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
        {
            if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(unicast.Address))
            {
                return unicast.Address;
            }
        }
    }

    return IPAddress.Loopback;
}

/// <summary>
/// What each call does: send a 600 Hz tone and measure the browser's 440 Hz tone. The rest is
/// measurement for /status, read from the call's public surface.
/// </summary>
internal sealed class Probe(PacketLoss? loss)
{
    private readonly object gate = new();
    private readonly List<short> received = [];
    private readonly List<DtmfEvent> digits = [];
    private WebRtcCall? current;
    private int sampleRate;

    public string? Mode { get; set; } = "browser offers";

    public string? Error { get; set; }

    public async Task RunAsync(WebRtcCall call, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            current = call;
            received.Clear();
            digits.Clear();
            Error = null;
        }

        await call.WaitForConnectedAsync(cancellationToken);
        _ = Task.Run(() => SendToneAsync(call.Audio.Outbound!));
        _ = Task.Run(() => ReadDigitsAsync(call, cancellationToken));
        while (true)
        {
            AudioReadResult frame = await call.Audio.Inbound!.ReadAsync(cancellationToken);
            if (!frame.HasFrame)
            {
                return;
            }

            ReadOnlySpan<byte> data = frame.Frame.Data.Span;
            int stride = frame.Frame.Format.ChannelCount * 2;
            lock (gate)
            {
                sampleRate = frame.Frame.Format.SampleRate;
                for (int offset = 0; offset < data.Length; offset += stride)
                {
                    received.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
                }

                if (received.Count > 48000 * 4)
                {
                    received.RemoveRange(0, received.Count - (48000 * 2));
                }
            }
        }
    }

    /// <summary>Sends DTMF digits on the current call and reports how it went, for the page's DTMF scenario.</summary>
    public async Task<string> SendDtmfAsync(string digitsToSend)
    {
        WebRtcCall? call;
        lock (gate)
        {
            call = current;
        }

        var result = new Dictionary<string, object?> { ["digits"] = digitsToSend };
        if (call is null)
        {
            result["error"] = "no call";
            return JsonSerializer.Serialize(result, HarnessJson.Default.DictionaryStringObject);
        }

        result["canSendDtmf"] = call.Dtmf.CanSend;
        result["sendTelephoneEvent"] = call.GetPipeline(call.Audio)?.MediaMap.SendTelephoneEvent is { } format ? $"{format.PayloadType} telephone-event/{format.ClockRate}" : null;
        long droppedBefore = call.Audio.Statistics.DroppedPackets;
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await call.Dtmf.SendAsync(digitsToSend);
            result["sent"] = true;
        }
        catch (Exception ex)
        {
            result["sent"] = false;
            result["error"] = ex.GetType().Name + ": " + ex.Message;
        }

        result["elapsedMs"] = Math.Round(started.Elapsed.TotalMilliseconds, 1);
        result["droppedDuring"] = call.Audio.Statistics.DroppedPackets - droppedBefore;
        return JsonSerializer.Serialize(result, HarnessJson.Default.DictionaryStringObject);
    }

    public string Status()
    {
        var status = new Dictionary<string, object?> { ["mode"] = Mode, ["error"] = Error };
        lock (gate)
        {
            if (current is { } call)
            {
                status["state"] = call.State.ToString();
                status["failure"] = call.Failure?.ToString();
                status["end"] = call.End?.ToString();
                CallStatistics statistics = call.Statistics;
                AudioStatistics audio = call.Audio.Statistics;
                status["receivedRtpPackets"] = audio.ReceivedPackets;
                status["droppedRtpPackets"] = audio.DroppedPackets;
                status["roundTripMs"] = statistics.RoundTripTime is { } rtt ? Math.Round(rtt.TotalMilliseconds, 1) : null;
                status["browserReportLost"] = call.GetPipeline(call.Audio)?.RemoteReceptionReport?.CumulativePacketsLost;
                status["browserReportJitter"] = call.GetPipeline(call.Audio)?.RemoteReceptionReport?.InterarrivalJitter;
                if (call.PeerConnection.Handshake is { } dtls)
                {
                    status["srtpProfile"] = dtls.NegotiatedSrtpProfile.ToString();
                    status["dtlsRole"] = dtls.LocalRole.ToString();
                }

                if (call.GetPipeline(call.Audio) is { } session && call.Transport is { } transport)
                {
                    status["iceRemote"] = transport.Path.RemoteEndPoint.ToString();
                    status["mediaMapVersion"] = session.MediaMap.Version;
                    RtpBandwidthEstimate bandwidth = transport.Bandwidth;
                    status["bwState"] = bandwidth.State.ToString();
                    status["bwLimit"] = bandwidth.Limit.ToString();
                    status["bwFeedbackMechanism"] = bandwidth.FeedbackMechanism.ToString();
                    status["bwTargetBitrate"] = bandwidth.TargetBitrate;
                    status["bwStableTargetBitrate"] = bandwidth.StableTargetBitrate;
                    status["bwPacingBitrate"] = bandwidth.PacingBitrate;
                    status["bwLossFraction"] = Math.Round(bandwidth.LossFraction, 4);
                    status["bwRoundTripMs"] = Math.Round(bandwidth.RoundTripTime.TotalMilliseconds, 1);
                    RtpTransportStatistics wire = transport.Statistics;
                    status["feedbackPacketsSent"] = wire.FeedbackPacketsSent;
                    status["feedbackPacketsReceived"] = wire.FeedbackPacketsReceived;
                    status["feedbackPacketsDropped"] = wire.FeedbackPacketsDropped;
                    status["transportFeedbackLate"] = wire.TransportFeedbackLate;
                    status["sentRtpPackets"] = wire.SentRtpPackets;
                    status["transportReceivedRtpPackets"] = wire.ReceivedRtpPackets;
                    status["sentRtcpPackets"] = wire.SentRtcpPackets;
                    status["receivedRtcpPackets"] = wire.ReceivedRtcpPackets;
                    status["retransmittedPackets"] = wire.RetransmittedPackets;
                }
            }

            status["dtmf"] = new string([.. digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]);
            status["dtmfEvents"] = digits.Select(dtmf => $"{DtmfDigits.ToChar(dtmf.Digit)} {dtmf.Source} {dtmf.Duration?.TotalMilliseconds:F0} ms").ToList();
            status["canSendDtmf"] = current?.Dtmf.CanSend;
            status["inboundSampleRate"] = sampleRate == 0 ? null : sampleRate;
            status["inboundToneRatio"] = ToneRatio();
            status["inboundSnrDb"] = InboundSnr();
            status["loss"] = loss?.Snapshot();
        }

        return JsonSerializer.Serialize(status, HarnessJson.Default.DictionaryStringObject);
    }

    private async Task ReadDigitsAsync(WebRtcCall call, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (DtmfEvent dtmf in call.Dtmf.ReadAsync(cancellationToken))
            {
                lock (gate)
                {
                    if (ReferenceEquals(current, call))
                    {
                        digits.Add(dtmf);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task SendToneAsync(IAudioSink sink)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        long sample = 0;
        byte[] pcm = new byte[samples * format.ChannelCount * 2];
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync())
        {
            for (int i = 0; i < samples; i++, sample++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * 600 * sample / format.SampleRate) * 8000);
                for (int channel = 0; channel < format.ChannelCount; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
                }
            }

            if (!sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }))
            {
                return;
            }
        }
    }

    /// <summary>The median SNR (dB) of the browser's 440 Hz tone over the 200 ms windows (100 ms hop) of the last two seconds received.</summary>
    private double? InboundSnr()
    {
        if (received.Count < 9600 || sampleRate == 0)
        {
            return null;
        }

        short[] recent = received.Skip(Math.Max(0, received.Count - (sampleRate * 2))).ToArray();
        int window = sampleRate / 5;
        var fits = new List<(double Snr, double Amplitude)>();
        for (int start = 0; start + window <= recent.Length; start += sampleRate / 10)
        {
            fits.Add(SipBridge.SineSnr(recent.AsSpan(start, window), sampleRate, 440));
        }

        double loudest = fits.Max(f => f.Amplitude);
        List<double> present = [.. fits.Where(f => f.Amplitude > loudest / 2).Select(f => f.Snr).Order()];
        return present.Count == 0 ? null : Math.Round(present[present.Count / 2], 1);
    }

    private double? ToneRatio()
    {
        if (received.Count < 9600 || sampleRate == 0)
        {
            return null;
        }

        ReadOnlySpan<short> recent = received.ToArray().AsSpan(received.Count - 9600);
        return Math.Round(10 * Math.Log10((Goertzel(recent, 440) + 1) / (Goertzel(recent, 1300) + 1)), 1);
    }

    private double Goertzel(ReadOnlySpan<short> samples, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short value in samples)
        {
            double next = value + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = next;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }
}

/// <summary>
/// The SIP bridge scenario: a <see cref="SipEndpoint"/> added beside the browser routes; each browser call dials the PBX extension and
/// is bridged to it with <see cref="CallBridge"/>. Status reports both legs, the bridge's counters, the DTMF each leg
/// received, and the SNR of the browser's tone in the PBX's recording.
/// </summary>
internal sealed class SipBridge(IPAddress address, string peer, string extension, string? recording)
{
    private const double BrowserTone = 440;
    private readonly object gate = new();
    private readonly List<string> browserDigits = [];
    private readonly List<string> pbxDigits = [];
    private readonly List<string> bridgeEvents = [];
    private SipEndpoint? endpoint;
    private WebRtcCall? browser;
    private SipCall? sip;
    private CallBridge? bridge;
    private DateTimeOffset started;
    private TimeSpan? sipSetup;
    private string? error;

    /// <summary>Gets the options of the bridge's SIP endpoint, which the application starts and stops with its other routes.</summary>
    public SipEndpointOptions EndpointOptions => new()
    {
        Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(address, 0) }],
        // G.711 toward the PBX; RTP on every interface with the LAN address advertised, so a container reaches it.
        Calls = RealtimeMediaDefaults.Sip with { BindAddress = IPAddress.Any, AdvertisedAddress = address },
        Trunks = [new SipTrunk { Name = "pbx", Outbound = new SipOutboundTrunk { Address = peer } }],
        Stack = new SipStackOptions { Listeners = [], UserAgent = "HPD-BrowserHarness-SipBridge" }
    };

    /// <summary>Sets the endpoint the bridge places its calls on, once the application is built.</summary>
    public void Attach(SipEndpoint sipEndpoint) => endpoint = sipEndpoint;

    public async Task RunAsync(WebRtcCall call, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            browser = call;
            sip = null;
            bridge = null;
            browserDigits.Clear();
            pbxDigits.Clear();
            bridgeEvents.Clear();
            started = DateTimeOffset.UtcNow;
            sipSetup = null;
            error = null;
        }

        try
        {
            await call.WaitForConnectedAsync(cancellationToken);
            var dialing = System.Diagnostics.Stopwatch.StartNew();
            SipCall placed = await endpoint!.PlaceCallAsync(new SipDialRequest { To = $"sip:{extension}@{peer}", From = "hpd" }, cancellationToken);
            lock (gate)
            {
                sip = placed;
            }

            _ = Task.Run(() => ReadDigitsAsync(call, browserDigits, cancellationToken));
            _ = Task.Run(() => ReadDigitsAsync(placed, pbxDigits, cancellationToken));
            // The bridge waits for both legs to connect, converts 48 kHz Opus to 8 kHz G.711 and back, and forwards DTMF
            // (RFC 4733 in, RFC 4733 out) to the leg that can send it.
            CallBridge started = CallBridge.Start(call, placed);
            lock (gate)
            {
                bridge = started;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await placed.WaitForConnectedAsync(cancellationToken);
                    lock (gate)
                    {
                        sipSetup = dialing.Elapsed;
                    }
                }
                catch (Exception)
                {
                }
            });
            await started.Completion.WaitAsync(cancellationToken);
            lock (gate)
            {
                bridgeEvents.Add($"bridge ended by {(ReferenceEquals(started.EndedBy, placed) ? "SIP leg" : ReferenceEquals(started.EndedBy, call) ? "browser leg" : "neither")}");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                error = exception.GetType().Name + ": " + exception.Message;
            }
        }
    }

    public string Status()
    {
        var status = new Dictionary<string, object?> { ["enabled"] = true, ["target"] = $"sip:{extension}@{peer}", ["error"] = error };
        lock (gate)
        {
            status["browserState"] = browser?.State.ToString();
            status["sipState"] = sip?.State.ToString();
            status["sipProgress"] = sip?.Progress.ToString();
            status["sipFailure"] = sip?.Failure?.ToString();
            status["sipEnd"] = sip?.End?.ToString();
            status["sipSetupMs"] = sipSetup is { } setup ? Math.Round(setup.TotalMilliseconds) : null;
            status["sipEndedBy"] = sip?.Termination?.EndedBy.ToString();
            status["sipSendPayloadType"] = sip?.GetPipeline(sip.Audio)?.MediaMap.PrimarySendPayloadType;
            if (bridge is { } running)
            {
                CallBridgeStatistics statistics = running.Statistics;
                status["browserToSipFrames"] = statistics.FirstToSecond.Voice.Frames;
                status["sipToBrowserFrames"] = statistics.SecondToFirst.Voice.Frames;
                status["droppedForLatency"] = statistics.FirstToSecond.Voice.DroppedForLatency + statistics.SecondToFirst.Voice.DroppedForLatency;
                status["dtmfForwarded"] = statistics.DtmfForwarded;
                status["dtmfNotForwarded"] = statistics.DtmfNotForwarded;
            }

            status["dtmfFromBrowser"] = string.Concat(browserDigits.Select(d => d[0]));
            status["dtmfFromPbx"] = string.Concat(pbxDigits.Select(d => d[0]));
            status["dtmfEvents"] = browserDigits.Select(d => "browser " + d).Concat(pbxDigits.Select(d => "pbx " + d)).ToList();
            status["events"] = bridgeEvents.ToList();
        }

        if (recording is not null && File.Exists(recording) && File.GetLastWriteTimeUtc(recording) >= started.UtcDateTime)
        {
            (double? snr, int windows, double seconds) = RecordingSnr(recording);
            status["recordingSeconds"] = Math.Round(seconds, 2);
            status["recordingToneWindows"] = windows;
            status["recordingSnrDb"] = snr is { } value ? Math.Round(value, 1) : null;
        }

        return JsonSerializer.Serialize(status, HarnessJson.Default.DictionaryStringObject);
    }

    private async Task ReadDigitsAsync(Call call, List<string> into, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (DtmfEvent dtmf in call.Dtmf.ReadAsync(cancellationToken))
            {
                lock (gate)
                {
                    into.Add($"{DtmfDigits.ToChar(dtmf.Digit)} {dtmf.Source} {dtmf.Duration?.TotalMilliseconds:F0} ms");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The median SNR of the browser's 440 Hz tone over the 200 ms windows (100 ms hop) of a 16-bit PCM WAV in which the
    /// tone is present at more than half its largest fitted amplitude (the interop suites' measurement).
    /// </summary>
    private static (double? Snr, int Windows, double Seconds) RecordingSnr(string path)
    {
        byte[] wav;
        try
        {
            wav = File.ReadAllBytes(path);
        }
        catch (IOException)
        {
            return (null, 0, 0);
        }

        int rate = 8000;
        int dataOffset = -1;
        int dataLength = 0;
        for (int offset = 12; offset + 8 <= wav.Length;)
        {
            string id = System.Text.Encoding.ASCII.GetString(wav, offset, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 4));
            if (id == "fmt ")
            {
                rate = BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(offset + 12));
            }
            else if (id == "data")
            {
                dataOffset = offset + 8;
                dataLength = Math.Min(size, wav.Length - dataOffset);
                break;
            }

            offset += 8 + size + (size & 1);
        }

        if (dataOffset < 0)
        {
            return (null, 0, 0);
        }

        short[] samples = new short[dataLength / 2];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(dataOffset + (2 * i)));
        }

        int window = rate / 5;
        int hop = rate / 10;
        var fits = new List<(double Snr, double Amplitude)>();
        for (int start = 0; start + window <= samples.Length; start += hop)
        {
            fits.Add(SineSnr(samples.AsSpan(start, window), rate, BrowserTone));
        }

        if (fits.Count == 0)
        {
            return (null, 0, samples.Length / (double)rate);
        }

        double loudest = fits.Max(f => f.Amplitude);
        List<double> present = [.. fits.Where(f => f.Amplitude > loudest / 2).Select(f => f.Snr).Order()];
        return (present.Count == 0 ? null : present[present.Count / 2], present.Count, samples.Length / (double)rate);
    }

    /// <summary>
    /// <see cref="SineSnr"/> at the tone's own frequency. A browser may play a tone a little faster or slower than it was made, which
    /// against the exact frequency would count as noise (video-watch.js, tone): it is looked for within 0.5 %, to 0.05 Hz.
    /// </summary>
    internal static (double Snr, double Amplitude) OwnTone(short[] samples, int rate, double frequency)
    {
        double low = frequency * 0.995, high = frequency * 1.005;
        while (high - low > 0.05)
        {
            double third = (high - low) / 3;
            if (SineSnr(samples, rate, low + third).Snr < SineSnr(samples, rate, high - third).Snr)
            {
                low += third;
            }
            else
            {
                high -= third;
            }
        }

        (double snr, double amplitude) = SineSnr(samples, rate, (low + high) / 2);
        return (double.IsFinite(snr) ? Math.Round(snr, 2) : -99, amplitude);
    }

    /// <summary>The SNR (dB) of a window against its least-squares sinusoid at <paramref name="frequency"/> plus DC, and the fitted amplitude.</summary>
    internal static (double Snr, double Amplitude) SineSnr(ReadOnlySpan<short> samples, int rate, double frequency)
    {
        double ss = 0, cc = 0, sc = 0, s1 = 0, c1 = 0, ys = 0, yc = 0, y1 = 0, n = samples.Length;
        double w = 2 * Math.PI * frequency / rate;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = Math.Sin(w * i), c = Math.Cos(w * i), y = samples[i];
            ss += s * s; cc += c * c; sc += s * c; s1 += s; c1 += c; ys += y * s; yc += y * c; y1 += y;
        }

        double[,] m = { { ss, sc, s1 }, { sc, cc, c1 }, { s1, c1, n } };
        double[] r = [ys, yc, y1];
        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < 3; row++)
            {
                if (Math.Abs(m[row, col]) > Math.Abs(m[pivot, col]))
                {
                    pivot = row;
                }
            }

            for (int k = 0; k < 3; k++)
            {
                (m[col, k], m[pivot, k]) = (m[pivot, k], m[col, k]);
            }

            (r[col], r[pivot]) = (r[pivot], r[col]);
            for (int row = col + 1; row < 3; row++)
            {
                double factor = m[row, col] / m[col, col];
                for (int k = col; k < 3; k++)
                {
                    m[row, k] -= factor * m[col, k];
                }

                r[row] -= factor * r[col];
            }
        }

        double[] x = new double[3];
        for (int row = 2; row >= 0; row--)
        {
            double sum = r[row];
            for (int k = row + 1; k < 3; k++)
            {
                sum -= m[row, k] * x[k];
            }

            x[row] = sum / m[row, row];
        }

        double signal = 0, noise = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double fit = (x[0] * Math.Sin(w * i)) + (x[1] * Math.Cos(w * i));
            double residual = samples[i] - fit - x[2];
            signal += fit * fit;
            noise += residual * residual;
        }

        return (10 * Math.Log10(signal / Math.Max(noise, 1e-9)), Math.Sqrt((x[0] * x[0]) + (x[1] * x[1])));
    }
}

/// <summary>
/// A seeded random drop of SRTP and SRTCP datagrams, both directions, applied by wrapping the call's selected datagram path (the same
/// seam the unit tests use, <c>WebRtcPeerConnection.SelectedPathWrapperForTesting</c>, internal and visible to this harness).
/// DTLS and STUN pass untouched. The rate changes while a call runs.
/// </summary>
internal sealed class PacketLoss(double rate, int seed)
{
    private readonly object gate = new();
    private Random random = new(seed);
    private double current = rate;
    private long seenIn, seenOut, droppedIn, droppedOut;

    public void Set(double newRate, int? newSeed)
    {
        lock (gate)
        {
            current = newRate;
            if (newSeed is { } value)
            {
                random = new Random(value);
            }

            seenIn = seenOut = droppedIn = droppedOut = 0;
        }
    }

    public void Install(WebRtcCall call)
    {
        call.PeerConnection.SelectedPathWrapperForTesting = path => new LossyPath(path, this);
    }

    public bool Drop(bool inbound)
    {
        lock (gate)
        {
            bool drop = current > 0 && random.NextDouble() < current;
            if (inbound)
            {
                seenIn++;
                droppedIn += drop ? 1 : 0;
            }
            else
            {
                seenOut++;
                droppedOut += drop ? 1 : 0;
            }

            return drop;
        }
    }

    public string Status() => JsonSerializer.Serialize(Snapshot(), HarnessJson.Default.DictionaryStringObject);

    public Dictionary<string, object?> Snapshot()
    {
        lock (gate)
        {
            return new Dictionary<string, object?>
            {
                ["rate"] = current, ["seenIn"] = seenIn, ["droppedIn"] = droppedIn, ["seenOut"] = seenOut, ["droppedOut"] = droppedOut
            };
        }
    }

    private sealed class LossyPath(IDatagramPath inner, PacketLoss loss) : IDatagramPath
    {
        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => inner.ReadStateChangeAsync(cancellationToken);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                DatagramReceiveResult result = await inner.ReceiveAsync(destination, cancellationToken);
                if (result.HasDatagram && result.Hint == DatagramProtocolHint.SrtpOrSrtcp && loss.Drop(inbound: true))
                {
                    continue;
                }

                return result;
            }
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            // RFC 7983: the first byte of RTP and RTCP is 128 to 191; DTLS is 20 to 63 and STUN 0 to 3.
            if (payload.Length > 0 && payload.Span[0] is >= 128 and <= 191 && loss.Drop(inbound: false))
            {
                return ValueTask.CompletedTask;
            }

            return inner.SendAsync(payload, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, object?>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(long))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
[System.Text.Json.Serialization.JsonSerializable(typeof(int))]
[System.Text.Json.Serialization.JsonSerializable(typeof(double))]
[System.Text.Json.Serialization.JsonSerializable(typeof(uint))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ulong))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
[System.Text.Json.Serialization.JsonSerializable(typeof(byte))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<string>))]
internal sealed partial class HarnessJson : System.Text.Json.Serialization.JsonSerializerContext;
