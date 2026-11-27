// A manual interop harness: a browser's own WebRTC stack talks to HPD's media session.
// Usage: dotnet run -- [--port 5199] [--libopus /path/to/libopus.dylib] [--address 10.0.0.29]
// Open http://localhost:<port>/ and press Start (browser offers) or Start with HPD offering; Restart ICE
// drives pc.restartIce() through /renegotiate. Read /status or the page.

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
    private static readonly TimeSpan RtcpInterval = TimeSpan.FromSeconds(2);

    private readonly object gate = new();
    private readonly Dictionary<string, object?> status = new() { ["phase"] = "waiting for offer" };
    private readonly List<short> received = [];
    private WebRtcAudioMediaSession? current;
    private Call? call;
    private int restarts;

    public async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            string path = context.Request.Url!.AbsolutePath;
            string method = context.Request.HttpMethod;
            if (path == "/" || path == "/index.html")
            {
                using Stream page = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!;
                context.Response.ContentType = "text/html; charset=utf-8";
                await page.CopyToAsync(context.Response.OutputStream);
                context.Response.Close();
            }
            else if (path == "/offer" && method == "POST")
            {
                string offer = await ReadBodyAsync(context);
                await Write(context, 200, "application/sdp", await AnswerBrowserOfferAsync(offer, context.Request.QueryString["srtp"] == "gcm"));
            }
            else if (path == "/renegotiate" && method == "POST")
            {
                string offer = await ReadBodyAsync(context);
                await Write(context, 200, "application/sdp", await RenegotiateAsync(offer));
            }
            else if (path == "/hpd-offer" && method == "GET")
            {
                await Write(context, 200, "application/sdp", CreateHpdOffer());
            }
            else if (path == "/hpd-answer" && method == "POST")
            {
                string answer = await ReadBodyAsync(context);
                await ApplyBrowserAnswerAsync(answer);
                await Write(context, 200, "text/plain", "ok");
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
                        status["rejectedRtcpPackets"] = live.RejectedRtcpPackets;
                        status["sentRtcpPackets"] = live.SentRtcpPackets;
                        status["roundTripMs"] = live.RoundTripTime is { } rtt ? Math.Round(rtt.TotalMilliseconds, 1) : null;
                        if (live.RemoteReceptionReport is { } report)
                        {
                            status["browserReportLost"] = report.CumulativePacketsLost;
                            status["browserReportFractionLost"] = report.FractionLost;
                            status["browserReportJitter"] = report.InterarrivalJitter;
                        }

                        status["iceRemote"] = live.Path.RemoteEndPoint.ToString();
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

    /// <summary>The browser offers; HPD answers, is ICE-controlled, and takes DTLS client.</summary>
    private async Task<string> AnswerBrowserOfferAsync(string offerSdp, bool gcmOnly)
    {
        Console.WriteLine("offer:\n" + offerSdp);
        Set("mode", "browser offers");
        Set("phase", "answering");
        Call c = NewCall(IceRole.Controlled);
        Assert(c.State.ApplyRemoteOffer(Offer(offerSdp), null, out WebRtcParsedSessionDescription offer) == WebRtcSessionStatus.Success, "offer rejected");
        Assert(WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, c.DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus answerStatus),
            $"answer failed: {answerStatus}");
        Assert(c.State.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) == WebRtcSessionStatus.Success, "local answer rejected");
        Assert(WebRtcAudioMediaMap.TryCreate(generation!, null, null, out WebRtcAudioMediaMap? map) == WebRtcAudioMediaMapStatus.Success, "no audio media map");
        Console.WriteLine("answer:\n" + answer.Sdp);
        c.Map = map!;
        await ConnectIceAsync(c, generation!);
        _ = Task.Run(() => RunSessionAsync(c, generation!, DtlsRole.Client, Profiles(gcmOnly)));
        return answer.Sdp;
    }

    /// <summary>
    /// The browser's second offer, typically after <c>pc.restartIce()</c>: new remote ICE credentials
    /// mean HPD rotates its own, answers with them, and moves the running session to the new path
    /// while media keeps flowing on the old one.
    /// </summary>
    private async Task<string> RenegotiateAsync(string offerSdp)
    {
        Call c = call ?? throw new InvalidOperationException("No call to renegotiate.");
        WebRtcAudioMediaSession session = current ?? throw new InvalidOperationException("The session is not running yet.");
        Console.WriteLine("renegotiation offer:\n" + offerSdp);
        Assert(c.State.ApplyRemoteOffer(Offer(offerSdp), null, out WebRtcParsedSessionDescription offer) == WebRtcSessionStatus.Success, "renegotiation offer rejected");
        IceCredentials remote = offer.MediaDescriptions.Span[0].IceCredentials!.Value;
        bool restart = remote.UsernameFragment != c.RemoteUfrag;
        Task<bool>? moved = null;
        long receivedBefore = session.ReceivedRtpPackets;
        long droppedBefore = session.DroppedRtpPackets;
        if (restart)
        {
            int number = Interlocked.Increment(ref restarts);
            var rotated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            moved = session.ReplacePathAsync(ct =>
            {
                ValueTask<IDatagramPath> next = c.Ice.RestartAsync(
                    new IceRestartRequest { RemoteCredentials = remote, RestartId = "browser-" + number }, ct);
                rotated.TrySetResult();
                return next;
            }).AsTask();
            await rotated.Task;
            Set("restartPhase", "connecting");
            _ = moved.ContinueWith(task =>
            {
                Set("restarts", number);
                Set("lastRestart", task.IsCompletedSuccessfully && task.Result
                    ? $"moved in {clock.ElapsedMilliseconds} ms; RTP during restart +{session.ReceivedRtpPackets - receivedBefore}, dropped +{session.DroppedRtpPackets - droppedBefore}"
                    : $"failed: {task.Exception?.GetBaseException().Message ?? "connect failed"}");
                Set("restartPhase", "done");
            }, TaskScheduler.Default);
        }

        Assert(WebRtcSessionDescriptionBuilder.TryCreateAnswer(offer, c.DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription answer, out SdpStatus answerStatus),
            $"renegotiation answer failed: {answerStatus}");
        Assert(c.State.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) == WebRtcSessionStatus.Success, "renegotiation answer rejected");
        Assert(WebRtcAudioMediaMap.TryCreate(generation!, c.Map, null, out WebRtcAudioMediaMap? map) == WebRtcAudioMediaMapStatus.Success, "no audio media map");
        Assert(session.UpdateMediaMap(map!), "the renegotiated media map changes the sending codec");
        c.Map = map!;
        c.RemoteUfrag = remote.UsernameFragment;
        foreach (IceCandidate candidate in generation!.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
        {
            await c.Ice.AddRemoteCandidateAsync(candidate);
        }

        Set("iceRestartInGeneration", generation.IceRestart);
        Set("mediaMapVersion", map!.Version);
        Console.WriteLine("renegotiation answer:\n" + answer.Sdp);
        return answer.Sdp;
    }

    /// <summary>HPD offers (actpass); HPD is ICE-controlling, and the browser's answer picks the DTLS role.</summary>
    private string CreateHpdOffer()
    {
        Set("mode", "HPD offers");
        Set("phase", "offering");
        Call c = NewCall(IceRole.Controlling);
        Assert(WebRtcSessionDescriptionBuilder.TryCreateOffer(c.DescriptionOptions(), new SdpWriter(), out WebRtcSessionDescription offer, out SdpStatus offerStatus),
            $"offer failed: {offerStatus}");
        Assert(c.State.ApplyLocalOffer(offer, out string negotiationId) == WebRtcSessionStatus.Success, "local offer rejected");
        c.NegotiationId = negotiationId;
        Console.WriteLine("HPD offer:\n" + offer.Sdp);
        return offer.Sdp;
    }

    private async Task ApplyBrowserAnswerAsync(string answerSdp)
    {
        Call c = call ?? throw new InvalidOperationException("No HPD offer is pending.");
        Console.WriteLine("browser answer:\n" + answerSdp);
        Assert(c.State.ApplyRemoteAnswer(
                new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = answerSdp },
                c.NegotiationId!,
                out WebRtcMediaGeneration? generation) == WebRtcSessionStatus.Success,
            "browser answer rejected");
        Assert(WebRtcAudioMediaMap.TryCreate(generation!, null, null, out WebRtcAudioMediaMap? map) == WebRtcAudioMediaMapStatus.Success, "no audio media map");
        c.Map = map!;

        // RFC 5763 section 5: an answerer that chose active makes the offerer the DTLS server.
        WebRtcDtlsSetup browserSetup = generation!.RemoteDescription.MediaDescriptions.Span[0].Setup;
        DtlsRole role = browserSetup == WebRtcDtlsSetup.Passive ? DtlsRole.Client : DtlsRole.Server;
        Set("browserSetup", browserSetup.ToString());
        await ConnectIceAsync(c, generation);
        _ = Task.Run(() => RunSessionAsync(c, generation, role, Profiles(gcmOnly: false)));
    }

    private Call NewCall(IceRole role)
    {
        var ice = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Any, 0),
            AdvertisedAddress = address,
            Role = role
        });
        Assert(ice.TryReadCandidateEvent(out IceCandidateEvent local), "no local candidate");
        while (ice.TryReadCandidateEvent(out _))
        {
        }

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        X509Certificate2 certificate = new CertificateRequest("CN=HPD harness", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        var c = new Call(ice, new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = new SdpParser() }), certificate, local.Candidate, opus is not null);
        lock (gate)
        {
            call = c;
            current = null;
            received.Clear();
            restarts = 0;
            foreach (string stale in new[] { "restarts", "lastRestart", "restartPhase", "roundTripMs", "browserReportLost", "browserReportFractionLost", "browserReportJitter", "error" })
            {
                status.Remove(stale);
            }
        }

        return c;
    }

    private static async Task ConnectIceAsync(Call c, WebRtcMediaGeneration generation)
    {
        await c.Ice.SetRemoteCredentialsAsync(generation.RemoteIceCredentials);
        c.RemoteUfrag = generation.RemoteIceCredentials.UsernameFragment;
        foreach (IceCandidate candidate in generation.RemoteDescription.MediaDescriptions.Span[0].IceCandidates.ToArray())
        {
            await c.Ice.AddRemoteCandidateAsync(candidate);
        }
    }

    private async Task RunSessionAsync(Call c, WebRtcMediaGeneration generation, DtlsRole role, SrtpProtectionProfile[] profiles)
    {
        try
        {
            Set("phase", "connecting");
            Set("payloadTypes", string.Join(",", c.Map.NegotiatedMedia.PayloadTypes.ToArray()));
            IDatagramPath path = await c.Ice.ConnectAsync();
            Set("phase", "dtls");
            Set("dtlsRole", role.ToString());
            IAudioCodecFactory codecs = opus is not null ? new OpusCodecFactory(opus) : new G711CodecFactory();
            WebRtcAudioMediaSession? session = await WebRtcAudioMediaSession.StartAsync(new WebRtcAudioMediaSessionOptions
            {
                Path = path,
                SecureHandshake = new BouncyCastleDtlsSrtpHandshake(new BouncyCastleDtlsOptions
                {
                    // As DTLS server, answer a retransmitted client final flight (L4-S9).
                    ServerRetransmitLinger = role == DtlsRole.Server ? TimeSpan.FromSeconds(10) : TimeSpan.Zero
                }),
                LocalCertificate = new LocalCertificate { Certificate = c.Certificate },
                HandshakeOptions = new SecureHandshakeOptions
                {
                    PreferredLocalRole = role,
                    SrtpProfiles = profiles
                },
                KeySchedule = new WebRtcSrtpKeySchedule(),
                PacketProtectorFactoryProvider = new SrtpProvider(),
                PeerIdentityVerifier = new CertificateFingerprintPeerIdentityVerifier(),
                ExpectedPeerIdentity = generation.RemoteDescription.MediaDescriptions.Span[0].ExpectedPeerIdentity!.Value,
                MediaMap = c.Map,
                CodecFactory = codecs,
                RtcpInterval = RtcpInterval
            });
            Assert(session is not null, "DTLS-SRTP handshake or fingerprint check failed");
            lock (gate)
            {
                current = session;
            }

            Set("phase", "media");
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
                }
            }
        }
        catch (Exception ex)
        {
            Set("error", ex.ToString());
            Console.WriteLine(ex);
        }
    }

    private static SrtpProtectionProfile[] Profiles(bool gcmOnly) => gcmOnly
        ? new[] { SrtpProtectionProfile.AeadAes128Gcm }
        : new[] { SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80 };

    private static WebRtcSessionDescription Offer(string sdp) =>
        new() { Type = WebRtcSessionDescriptionType.Offer, Sdp = sdp };

    private static async Task<string> ReadBodyAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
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
        if (received.Count < 9600 || !status.TryGetValue("inboundSampleRate", out object? rate) || rate is not int sampleRate)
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

    /// <summary>One call: its ICE agent, session state, certificate, and current media map.</summary>
    private sealed class Call(
        PublicHostFullIceDatagramPathFactory ice,
        WebRtcSessionState state,
        X509Certificate2 certificate,
        IceCandidate localCandidate,
        bool useOpus)
    {
        public PublicHostFullIceDatagramPathFactory Ice { get; } = ice;

        public WebRtcSessionState State { get; } = state;

        public X509Certificate2 Certificate { get; } = certificate;

        public WebRtcAudioMediaMap Map { get; set; } = null!;

        public string? NegotiationId { get; set; }

        public string? RemoteUfrag { get; set; }

        /// <summary>Description options with the agent's current credentials (they rotate on ICE restart).</summary>
        public WebRtcAudioSessionDescriptionOptions DescriptionOptions() => new()
        {
            LocalIceCredentials = Ice.LocalCredentials,
            LocalCertificate = new LocalCertificate { Certificate = Certificate },
            PayloadTypes = useOpus ? new byte[] { 111, 0 } : new byte[] { 0 },
            RtpMaps = useOpus
                ? new[]
                {
                    new SdpRtpMap { PayloadType = 111, EncodingName = "opus", ClockRate = 48000, ChannelCount = 2 },
                    new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 }
                }
                : new[] { new SdpRtpMap { PayloadType = 0, EncodingName = "PCMU", ClockRate = 8000 } },
            Fmtps = useOpus ? new[] { new SdpFmtp { PayloadType = 111, Parameters = "minptime=10;useinbandfec=1" } } : [],
            LocalCandidates = new[] { localCandidate },
            EndOfCandidates = true
        };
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
[System.Text.Json.Serialization.JsonSerializable(typeof(bool))]
[System.Text.Json.Serialization.JsonSerializable(typeof(uint))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ulong))]
[System.Text.Json.Serialization.JsonSerializable(typeof(byte))]
internal sealed partial class HarnessJson : System.Text.Json.Serialization.JsonSerializerContext;
