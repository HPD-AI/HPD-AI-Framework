// A manual interop harness: a browser's own WebRTC stack calls HPD through WebRtcAudioCall.
// Usage: dotnet run -- [--port 5199] [--libopus /path/to/libopus.dylib] [--address 10.0.0.29]
// Open http://localhost:<port>/ and press Start (browser offers) or Start (HPD offers); Restart ICE
// posts the browser's pc.restartIce() offer to /offer with the call's pc_id. Add ?srtp=gcm for AES-GCM only.

using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.Media.Transport;
using HPD.RealtimeMedia;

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

// Everything HPD-specific about the call is these options and the endpoint calls below.
WebRtcAudioCallOptions options = WebRtcAudioCallDefaults.Options with
{
    AdvertisedAddress = address,
    RtcpInterval = TimeSpan.FromSeconds(2),
    Codecs = opus is null ? [WebRtcAudioCodec.Pcmu()] : [WebRtcAudioCodec.Opus(new OpusCodecFactory(opus)), WebRtcAudioCodec.Pcmu()]
};
var probe = new Probe();
await using var calls = new WebRtcAudioCallEndpoint(options, probe.RunAsync);
await using var gcmCalls = new WebRtcAudioCallEndpoint(options with { SrtpProfiles = [SrtpProtectionProfile.AeadAes128Gcm] }, probe.RunAsync);
WebRtcAudioCall? offered = null;

using var listener = new HttpListener();
listener.Prefixes.Add($"http://localhost:{port}/");
listener.Start();
Console.WriteLine($"HPD WebRTC harness on http://localhost:{port}/ (ICE address {address}, codec {(opus is null ? "PCMU" : opus.Version)})");

while (true)
{
    HttpListenerContext context = await listener.GetContextAsync();
    _ = Task.Run(() => HandleAsync(context));
}

async Task HandleAsync(HttpListenerContext context)
{
    try
    {
        string path = context.Request.Url!.AbsolutePath;
        WebRtcAudioCallEndpoint endpoint = context.Request.QueryString["srtp"] == "gcm" ? gcmCalls : calls;
        switch (path, context.Request.HttpMethod)
        {
            case ("/" or "/index.html", _):
                using (Stream page = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!)
                {
                    context.Response.ContentType = "text/html; charset=utf-8";
                    await page.CopyToAsync(context.Response.OutputStream);
                    context.Response.Close();
                }

                break;
            case ("/offer", "POST"):
                WebRtcOfferRequest offer = (await JsonSerializer.DeserializeAsync(context.Request.InputStream, WebRtcAudioCallJsonContext.Default.WebRtcOfferRequest))!;
                probe.Mode = offer.PcId is null ? "browser offers" : "browser renegotiates";
                WebRtcOfferResponse answer = await endpoint.HandleOfferAsync(offer);
                await WriteAsync(context, 200, "application/json", JsonSerializer.Serialize(answer, WebRtcAudioCallJsonContext.Default.WebRtcOfferResponse));
                break;
            case ("/offer", "PATCH"):
                await endpoint.HandleCandidatesAsync((await JsonSerializer.DeserializeAsync(context.Request.InputStream, WebRtcAudioCallJsonContext.Default.WebRtcCandidateRequest))!);
                await WriteAsync(context, 200, "text/plain", "ok");
                break;
            case ("/hpd-offer", "GET"):
                probe.Mode = "HPD offers";
                offered = await WebRtcAudioCall.OfferAsync(options);
                await WriteAsync(context, 200, "application/sdp", offered.LocalDescription);
                break;
            case ("/hpd-answer", "POST"):
                WebRtcAudioCall call = offered ?? throw new InvalidOperationException("No HPD offer is pending.");
                await call.AcceptAnswerAsync(await new StreamReader(context.Request.InputStream, Encoding.UTF8).ReadToEndAsync());
                _ = Task.Run(async () => { await probe.RunAsync(call); await call.DisposeAsync(); });
                await WriteAsync(context, 200, "text/plain", "ok");
                break;
            case ("/status", _):
                await WriteAsync(context, 200, "application/json", probe.Status());
                break;
            default:
                await WriteAsync(context, 404, "text/plain", "not found");
                break;
        }
    }
    catch (WebRtcAudioCallException ex)
    {
        probe.Error = $"{ex.Reason}: {ex.Message}";
        await WriteAsync(context, ex.Reason switch
        {
            WebRtcAudioCallFailure.UnknownCall => 404,
            WebRtcAudioCallFailure.Busy or WebRtcAudioCallFailure.InvalidState => 409,
            _ => 400
        }, "text/plain", probe.Error);
    }
    catch (Exception ex)
    {
        probe.Error = ex.ToString();
        Console.WriteLine(ex);
        await WriteAsync(context, 500, "text/plain", ex.Message);
    }
}

static async Task WriteAsync(HttpListenerContext context, int code, string type, string body)
{
    context.Response.StatusCode = code;
    context.Response.ContentType = type;
    context.Response.Headers["Cache-Control"] = "no-store";
    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
    context.Response.Close();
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
    private WebRtcAudioCall? current;
    private int sampleRate;

    public string? Mode { get; set; }

    public string? Error { get; set; }

    public async Task RunAsync(WebRtcAudioCall call)
    {
        lock (gate)
        {
            current = call;
            received.Clear();
            Error = null;
        }

        await call.WaitForConnectedAsync();
        _ = Task.Run(() => SendToneAsync(call.OutboundAudio!));
        while (true)
        {
            AudioReadResult frame = await call.InboundAudio!.ReadAsync();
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

    public string Status()
    {
        var status = new Dictionary<string, object?> { ["mode"] = Mode, ["error"] = Error };
        lock (gate)
        {
            if (current is { } call)
            {
                status["state"] = call.State.ToString();
                status["failure"] = call.Failure?.ToString();
                status["receivedRtpPackets"] = call.ReceivedRtpPackets;
                status["droppedRtpPackets"] = call.DroppedRtpPackets;
                status["roundTripMs"] = call.RoundTripTime is { } rtt ? Math.Round(rtt.TotalMilliseconds, 1) : null;
                status["browserReportLost"] = call.RemoteReceptionReport?.CumulativePacketsLost;
                status["browserReportJitter"] = call.RemoteReceptionReport?.InterarrivalJitter;
                if (call.Session is { } session)
                {
                    status["srtpProfile"] = session.Security.Handshake.NegotiatedSrtpProfile.ToString();
                    status["dtlsRole"] = session.Security.Handshake.LocalRole.ToString();
                    status["iceRemote"] = session.Path.RemoteEndPoint.ToString();
                    status["mediaMapVersion"] = session.MediaMap.Version;
                }
            }

            status["inboundSampleRate"] = sampleRate == 0 ? null : sampleRate;
            status["inboundToneRatio"] = ToneRatio();
        }

        return JsonSerializer.Serialize(status, HarnessJson.Default.DictionaryStringObject);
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
internal sealed partial class HarnessJson : System.Text.Json.Serialization.JsonSerializerContext;
