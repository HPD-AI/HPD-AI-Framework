// A manual interop harness: Chrome calls HPD through the TypeScript client and the ASP.NET Core
// mapping, both built from the same signaling contract.
// Build the client first: (cd typescript/hpd-realtime-media-client && npm install && npm run build)
// Usage: dotnet run -- [--port 5199] [--address 10.0.0.29] [--libopus /path/to/another/libopus]
// Open http://localhost:<port>/; add ?srtp=gcm for AES-GCM only.
// DTMF scenario: start a call ("Start (browser offers)"), then "Run DTMF scenario": the page sends "1234#" with
// RTCDTMFSender.insertDTMF(tones, 100, 70) through call.sendDtmf, HPD reads it with ReadDtmfAsync (/status "dtmf"),
// then POST /dtmf/send?digits=9 makes HPD send "9" (RFC 4733) and the page detects 852 + 1477 Hz in the played audio.

using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using HPD.Audio.Calls;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.Media.Transport;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.Extensions.FileProviders;

int port = 5199;
string? libOpusPath = null;
IPAddress? address = null;
for (int i = 0; i < args.Length - 1; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i]); break;
        case "--libopus": libOpusPath = args[++i]; break;
        case "--address": address = IPAddress.Parse(args[++i]); break;
    }
}

address ??= FindLanAddress();
LibOpusCodecProviderFactory? opus = null;
if (libOpusPath is not null && !LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = libOpusPath }, out opus, out string? opusError))
{
    Console.WriteLine($"libopus unavailable ({opusError}); offering PCMU only.");
}

// The defaults bring Opus from the bundled libopus; --libopus swaps in another build.
var probe = new Probe();
WebRtcAudioCallOptions defaults = RealtimeMediaDefaults.WebRtc;
WebRtcAudioCallOptions options = defaults with
{
    AdvertisedAddress = address,
    RtcpInterval = TimeSpan.FromSeconds(2),
    Codecs = opus is null ? RealtimeMediaDefaults.Codecs : [RtpAudioCodec.Opus(new OpusCodecFactory(opus)), RtpAudioCodec.Pcmu()]
};
string codec = opus?.Version ?? RealtimeMediaDefaults.OpusVersion ?? "PCMU";

// One host runs every browser call, whichever endpoint admitted it.
await using var calls = new AudioCallHost((call, ct) => { probe.Mode = "browser offers"; return probe.RunAsync((WebRtcAudioCall)call, ct); });
await using var webrtc = new WebRtcAudioCallEndpoint(calls, options);
await using var gcmWebrtc = new WebRtcAudioCallEndpoint(calls, options with { SrtpProfiles = [SrtpProtectionProfile.AeadAes128Gcm] });
WebRtcAudioCall? offered = null;

WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls($"http://localhost:{port}");
builder.Services.AddWebRtcAudioCallOpenApi();
WebApplication app = builder.Build();

// The browser side: the built client, straight from the TypeScript package.
string client = Path.Combine(FindRepository(), "typescript", "hpd-realtime-media-client", "dist");
app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(client), RequestPath = "/client" });
app.MapGet("/", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!, "text/html; charset=utf-8"));

// The whole server side of a browser call.
app.MapWebRtcAudioCalls(webrtc);
app.MapWebRtcAudioCalls(gcmWebrtc, "/gcm/offer");
app.MapOpenApi();

// HPD as offerer, outside the client's scope: the page answers by hand.
app.MapGet("/hpd-offer", async () =>
{
    probe.Mode = "HPD offers";
    offered = await WebRtcAudioCall.OfferAsync(options);
    return Results.Text(offered.LocalDescription, "application/sdp");
});
app.MapPost("/hpd-answer", async (HttpRequest request) =>
{
    WebRtcAudioCall call = offered ?? throw new InvalidOperationException("No HPD offer is pending.");
    await call.AcceptAnswerAsync(await new StreamReader(request.Body).ReadToEndAsync());
    _ = Task.Run(async () => { await probe.RunAsync(call, CancellationToken.None); await call.DisposeAsync(); });
    return Results.Text("ok");
});
app.MapGet("/status", () => Results.Text(probe.Status(), "application/json"));

// The DTMF scenario's server half: HPD sends digits to the browser (RFC 4733 when negotiated) and reports when the
// last end packet is out.
app.MapPost("/dtmf/send", async (HttpRequest request) =>
{
    string digits = request.Query["digits"].FirstOrDefault() ?? "9";
    return Results.Text(await probe.SendDtmfAsync(digits), "application/json");
});

Console.WriteLine($"HPD WebRTC harness on http://localhost:{port}/ (ICE address {address}, codec {codec}, client {client})");
await app.RunAsync();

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
internal sealed class Probe
{
    private readonly object gate = new();
    private readonly List<short> received = [];
    private readonly List<DtmfEvent> digits = [];
    private WebRtcAudioCall? current;
    private int sampleRate;

    public string? Mode { get; set; } = "browser offers";

    public string? Error { get; set; }

    public async Task RunAsync(WebRtcAudioCall call, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            current = call;
            received.Clear();
            digits.Clear();
            Error = null;
        }

        await call.WaitForConnectedAsync(cancellationToken);
        _ = Task.Run(() => SendToneAsync(call.OutboundAudio!));
        _ = Task.Run(() => ReadDigitsAsync(call, cancellationToken));
        while (true)
        {
            AudioReadResult frame = await call.InboundAudio!.ReadAsync(cancellationToken);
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
        WebRtcAudioCall? call;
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

        result["canSendDtmf"] = call.CanSendDtmf;
        result["sendTelephoneEvent"] = call.Session?.MediaMap.SendTelephoneEvent is { } format ? $"{format.PayloadType} telephone-event/{format.ClockRate}" : null;
        long droppedBefore = call.Statistics.DroppedPackets;
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await call.SendDtmfAsync(digitsToSend);
            result["sent"] = true;
        }
        catch (Exception ex)
        {
            result["sent"] = false;
            result["error"] = ex.GetType().Name + ": " + ex.Message;
        }

        result["elapsedMs"] = Math.Round(started.Elapsed.TotalMilliseconds, 1);
        result["droppedDuring"] = call.Statistics.DroppedPackets - droppedBefore;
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
                AudioCallStatistics statistics = call.Statistics;
                status["receivedRtpPackets"] = statistics.ReceivedPackets;
                status["droppedRtpPackets"] = statistics.DroppedPackets;
                status["roundTripMs"] = statistics.RoundTripTime is { } rtt ? Math.Round(rtt.TotalMilliseconds, 1) : null;
                status["browserReportLost"] = call.Session?.RemoteReceptionReport?.CumulativePacketsLost;
                status["browserReportJitter"] = call.Session?.RemoteReceptionReport?.InterarrivalJitter;
                if ((call.Session?.Keying as DtlsSrtpKeying)?.Result is { } dtls)
                {
                    status["srtpProfile"] = dtls.NegotiatedSrtpProfile.ToString();
                    status["dtlsRole"] = dtls.LocalRole.ToString();
                }

                if (call.Session is { } session)
                {
                    status["iceRemote"] = session.Path.RemoteEndPoint.ToString();
                    status["mediaMapVersion"] = session.MediaMap.Version;
                }
            }

            status["dtmf"] = new string([.. digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))]);
            status["dtmfEvents"] = digits.Select(dtmf => $"{DtmfDigits.ToChar(dtmf.Digit)} {dtmf.Source} {dtmf.Duration?.TotalMilliseconds:F0} ms").ToList();
            status["canSendDtmf"] = current?.CanSendDtmf;
            status["inboundSampleRate"] = sampleRate == 0 ? null : sampleRate;
            status["inboundToneRatio"] = ToneRatio();
        }

        return JsonSerializer.Serialize(status, HarnessJson.Default.DictionaryStringObject);
    }

    private async Task ReadDigitsAsync(WebRtcAudioCall call, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (DtmfEvent dtmf in call.ReadDtmfAsync(cancellationToken))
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

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, object?>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(long))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
[System.Text.Json.Serialization.JsonSerializable(typeof(int))]
[System.Text.Json.Serialization.JsonSerializable(typeof(double))]
[System.Text.Json.Serialization.JsonSerializable(typeof(uint))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ulong))]
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<string>))]
internal sealed partial class HarnessJson : System.Text.Json.Serialization.JsonSerializerContext;
