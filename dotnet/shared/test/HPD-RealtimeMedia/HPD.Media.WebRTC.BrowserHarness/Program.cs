// A manual interop harness: a browser's own WebRTC stack talks to HPD's media session.
// Usage: dotnet run -- [--port 5199] [--libopus /path/to/libopus.dylib] [--address 10.0.0.29]
// Open http://localhost:<port>/, press Start, and read /status.

using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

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

var harness = new Harness(address, opus);
using var listener = new HttpListener();
listener.Prefixes.Add($"http://localhost:{port}/");
listener.Start();
Console.WriteLine($"HPD WebRTC harness on http://localhost:{port}/ (ICE address {address}, codec {(opus is null ? "PCMU" : opus.Version)})");

while (true)
{
    HttpListenerContext context = await listener.GetContextAsync();
    _ = Task.Run(() => harness.HandleAsync(context));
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

internal sealed class Harness(IPAddress address, LibOpusCodecProviderFactory? opus)
{
    private readonly object gate = new();
    private readonly Dictionary<string, object?> status = new() { ["phase"] = "waiting for offer" };
    private readonly List<short> received = [];
    private WebRtcAudioMediaSession? current;

    public async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url!.AbsolutePath;
            if (path == "/" || path == "/index.html")
            {
                using Stream page = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!;
                context.Response.ContentType = "text/html; charset=utf-8";
                await page.CopyToAsync(context.Response.OutputStream);
            }
            else if (path == "/offer" && context.Request.HttpMethod == "POST")
            {
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                string offer = await reader.ReadToEndAsync();
                bool gcmOnly = context.Request.QueryString["srtp"] == "gcm";
                string answer = await AnswerAsync(offer, gcmOnly);
                await Write(context, 200, "application/sdp", answer);
            }
            else if (path == "/status")
            {
                string json;
                lock (gate)
                {
                    status["inboundToneRatio"] = ToneRatio();
                    if (current is { } live)
                    {
                        status["receivedRtpPackets"] = live.ReceivedRtpPackets;
                        status["droppedRtpPackets"] = live.DroppedRtpPackets;
                        status["receivedRtcpPackets"] = live.ReceivedRtcpPackets;
                    }
                    json = JsonSerializer.Serialize(status, HarnessJson.Default.DictionaryStringObject);
                }

                await Write(context, 200, "application/json", json);
            }
            else
            {
                await Write(context, 404, "text/plain", "not found");
            }
        }
        catch (Exception ex)
        {
            Set("error", ex.ToString());
            Console.WriteLine(ex);
            await Write(context, 500, "text/plain", ex.Message);
        }
    }

    private async Task<string> AnswerAsync(string offerSdp, bool gcmOnly)
    {
        Console.WriteLine("offer:\n" + offerSdp);
        Set("phase", "answering");
        var ice = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Any, 0),
            AdvertisedAddress = address,
            Role = IceRole.Controlled
        });
        Assert(ice.TryReadCandidateEvent(out IceCandidateEvent local), "no local candidate");
        while (ice.TryReadCandidateEvent(out _))
        {
        }

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        X509Certificate2 certificate = new CertificateRequest("CN=HPD harness", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));

        var parser = new SdpParser();
        var state = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = parser });
        WebRtcSessionStatus offerStatus = state.ApplyRemoteOffer(
            new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = offerSdp },
            null,
            out WebRtcParsedSessionDescription offer);
        Assert(offerStatus == WebRtcSessionStatus.Success, $"offer rejected: {offerStatus}");

        bool useOpus = opus is not null;
        var options = new WebRtcAudioSessionDescriptionOptions
        {
            LocalIceCredentials = ice.LocalCredentials,
            LocalCertificate = new LocalCertificate { Certificate = certificate },
            PayloadTypes = useOpus ? new byte[] { 111, 0 } : new byte[] { 0 },
            RtpMaps = useOpus
                ? new[]
                {
                    new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                    new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 }
                }
                : new[] { new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } },
            Fmtps = useOpus ? new[] { new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" } } : [],
            LocalCandidates = new[] { local.Candidate },
            EndOfCandidates = true
        };
        Assert(WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, options, new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus answerStatus),
            $"answer failed: {answerStatus}");
        Assert(state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) == WebRtcSessionStatus.Success, "local answer rejected");
        Assert(WebRtcAudioMediaMap.TryCreate(generation!, null, null, out WebRtcAudioMediaMap? map) == WebRtcAudioMediaMapStatus.Success, "no audio media map");
        Console.WriteLine("answer:\n" + answer.Sdp);

        await ice.SetRemoteCredentialsAsync(generation!.RemoteIceCredentials);
        WebRtcMediaDescription remoteAudio = generation.RemoteDescription.MediaDescriptions.Span[0];
        foreach (IceCandidate candidate in remoteAudio.IceCandidates.ToArray())
        {
            await ice.AddRemoteCandidateAsync(candidate);
        }

        Set("phase", "connecting");
        Set("payloadTypes", string.Join(",", map!.NegotiatedMedia.PayloadTypes.ToArray()));
        SrtpProtectionProfile[] profiles = gcmOnly
            ? new[] { SrtpProtectionProfile.AeadAes128Gcm }
            : new[] { SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80 };
        _ = Task.Run(() => RunSessionAsync(ice, certificate, map, remoteAudio.ExpectedPeerIdentity!.Value, profiles));
        return answer.Sdp;
    }

    private async Task RunSessionAsync(
        PublicHostFullIceDatagramPathFactory ice,
        X509Certificate2 certificate,
        WebRtcAudioMediaMap map,
        ExpectedPeerIdentity peer,
        SrtpProtectionProfile[] profiles)
    {
        try
        {
            IDatagramPath path = await ice.ConnectAsync();
            Set("iceRemote", path.RemoteEndPoint.ToString());
            Set("phase", "dtls");
            IAudioCodecFactory codecs = opus is not null ? new OpusCodecFactory(opus) : new G711CodecFactory();
            WebRtcAudioMediaSession? session = await WebRtcAudioMediaSession.StartAsync(new WebRtcAudioMediaSessionOptions
            {
                Path = path,
                SecureHandshake = new BouncyCastleDtlsSrtpHandshake(),
                LocalCertificate = new LocalCertificate { Certificate = certificate },
                HandshakeOptions = new SecureHandshakeOptions
                {
                    PreferredLocalRole = DtlsRole.Client,
                    SrtpProfiles = profiles
                },
                KeySchedule = new WebRtcSrtpKeySchedule(),
                PacketProtectorFactoryProvider = new SrtpProvider(),
                PeerIdentityVerifier = new CertificateFingerprintPeerIdentityVerifier(),
                ExpectedPeerIdentity = peer,
                MediaMap = map,
                CodecFactory = codecs
            });
            Assert(session is not null, "DTLS-SRTP handshake or fingerprint check failed");
            Set("phase", "media");
            current = session;
            Set("srtpProfile", session!.Security.Handshake.NegotiatedSrtpProfile.ToString());
            _ = Task.Run(() => SendToneAsync(session.OutboundAudio!));

            while (true)
            {
                AudioReadResult frame = await session.InboundAudio!.ReadAsync();
                if (!frame.HasFrame)
                {
                    break;
                }

                ReadOnlySpan<byte> data = frame.Frame.Data.Span;
                int stride = frame.Frame.Format.ChannelCount * 2;
                lock (gate)
                {
                    status["inboundSampleRate"] = frame.Frame.Format.SampleRate;
                    for (int offset = 0; offset < data.Length; offset += stride)
                    {
                        received.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
                    }

                    if (received.Count > 48000 * 4)
                    {
                        received.RemoveRange(0, received.Count - (48000 * 2));
                    }

                    status["receivedRtpPackets"] = session.ReceivedRtpPackets;
                    status["droppedRtpPackets"] = session.DroppedRtpPackets;
                    status["receivedRtcpPackets"] = session.ReceivedRtcpPackets;
                }
            }
        }
        catch (Exception ex)
        {
            Set("error", ex.ToString());
            Console.WriteLine(ex);
        }
    }

    private static async Task SendToneAsync(IAudioSink sink)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        long sample = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync())
        {
            byte[] pcm = new byte[samples * format.ChannelCount * 2];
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
        if (received.Count < 9600 || status["inboundSampleRate"] is not int sampleRate)
        {
            return null;
        }

        ReadOnlySpan<short> recent = received.ToArray().AsSpan(received.Count - 9600);
        double tone = Goertzel(recent, sampleRate, 440);
        double other = Goertzel(recent, sampleRate, 1300);
        return Math.Round(10 * Math.Log10((tone + 1) / (other + 1)), 1);
    }

    private static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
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

    private void Set(string name, object? value)
    {
        lock (gate)
        {
            status[name] = value;
        }

        Console.WriteLine($"{name}: {value}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task Write(HttpListenerContext context, int code, string type, string body)
    {
        context.Response.StatusCode = code;
        context.Response.ContentType = type;
        context.Response.Headers["Cache-Control"] = "no-store";
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        await context.Response.OutputStream.WriteAsync(bytes);
        context.Response.Close();
    }

    private sealed class SrtpProvider : IWebRtcAudioPacketProtectorFactoryProvider
    {
        public IPacketProtectorFactory Create(SrtpProtectionMaterial material) =>
            new AesCmSha1SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, object?>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(long))]
[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
[System.Text.Json.Serialization.JsonSerializable(typeof(int))]
[System.Text.Json.Serialization.JsonSerializable(typeof(double))]
internal sealed partial class HarnessJson : System.Text.Json.Serialization.JsonSerializerContext;
