#nullable enable

using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HPD.Audio.Bridging;
using HPD.Calls;
using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Twilio;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Calls.Sip;
using HPD.Calls.WebRTC;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Rtp.Video;
using HPD.Media.RtpTransport;
using HPD.Media.TestSupport;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Stun;
using HPD.Media.Transport;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Codecs;
using HPD.Video.Codecs.Vpx;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;

const string BrowserAudioOffer = """
v=0
o=- 4611733057959812032 2 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:ufrag123
a=ice-pwd:password456
a=fingerprint:sha-256 00:01:02:03:04:05:06:07:08:09:0A:0B:0C:0D:0E:0F:10:11:12:13:14:15:16:17:18:19:1A:1B:1C:1D:1E:1F
m=audio 9 UDP/TLS/RTP/SAVPF 111 0 8
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtcp-rsize
a=rtpmap:111 opus/48000/2
a=fmtp:111 minptime=10;useinbandfec=1
a=rtcp-fb:111 transport-cc
a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level
a=setup:actpass
a=candidate:1 1 udp 2122260223 192.0.2.1 54400 typ host generation 0
a=end-of-candidates
a=ssrc:1234 cname:test-cname
a=msid:stream track
""";

SmokeWebRtcSignalingJson();
SmokeSdpNegotiationAndRtpAudioMap();
SmokeWebRtcPeerConnectionDescriptions();
SmokeWebRtcSessionStateAndAudioMediaMap();
SmokeStunBinding();
SmokeIceStunAndConnectivityAgent();
SmokeTurnChannelData();
SmokeTurnAllocationControl();
SmokeRtpAndRtcp();
SmokeRtcpFeedback();
SmokeSrtpAndKeySchedule();
SmokeSrtpMatchesLibsrtp();
SmokeDtlsSrtpHandshake();
SmokeLibOpus();
SmokeVp8Pipeline();
SmokeBundledPeerConnection();
SmokeTurnStreamRelays();
SmokePlainMediaSessions();
SmokeL16MediaSessions();
SmokeJitterBufferAndSchedulingMediaSessions();
SmokeSdesMediaSessions();
SmokeLatchingMediaSession();
SmokeSipOfferAnswerAndHold();
SipSignalingSmoke.Run();
SipCallSmoke.Run();
SmokeDtmfTones();
SmokeComfortNoise();
SmokeResampler();
DetectorSmoke.Run();
SmokeWebRtcCall();
SmokeWebRtcVideoCall();
SmokeRfc4733Calls();
SmokeCarrierCall();
HostingSmoke.Run();
LiveKitSmoke.Run();
LiveKitCallSmoke.Run();
LiveKitServerSmoke.Run();
SctpSmoke.Run();
LiveKitDataSmoke.Run();

Console.WriteLine("HPD.Media AOT smoke passed.");
return 0;

static void SmokeWebRtcSignalingJson()
{
    var description = new WebRtcSessionDescription
    {
        Type = WebRtcSessionDescriptionType.Offer,
        Sdp = BrowserAudioOffer
    };
    var json = new ArrayBufferWriter<byte>();
    WebRtcSignalingJson.WriteSessionDescription(description, json);
    Require(
        WebRtcSignalingJson.TryParseSessionDescription(json.WrittenSpan, out WebRtcSessionDescription parsed),
        "WebRTC session-description JSON did not parse.");
    Require(parsed.Type == description.Type && parsed.Sdp == description.Sdp, "WebRTC session-description JSON did not round-trip.");

    var candidate = new WebRtcIceCandidate
    {
        Candidate = "candidate:842163049 1 udp 1677729535 192.0.2.33 54400 typ host",
        SdpMid = "audio",
        SdpMLineIndex = 0
    };
    json.Clear();
    WebRtcSignalingJson.WriteIceCandidate(candidate, json);
    Require(
        WebRtcSignalingJson.TryParseIceCandidate(json.WrittenSpan, out WebRtcIceCandidate parsedCandidate),
        "WebRTC ICE-candidate JSON did not parse.");
    Require(parsedCandidate.Candidate == candidate.Candidate, "WebRTC ICE-candidate JSON did not round-trip.");

    var signalEvent = new WebRtcSignalEvent
    {
        Kind = WebRtcSignalEventKind.RemoteDescriptionReceived,
        NegotiationId = "negotiation-1",
        Description = description
    };
    json.Clear();
    WebRtcSignalingJson.WriteSignalEvent(signalEvent, json);
    Require(
        WebRtcSignalingJson.TryParseSignalEvent(json.WrittenSpan, out WebRtcSignalEvent parsedEvent),
        "WebRTC signaling event JSON did not parse.");
    Require(parsedEvent.Kind == signalEvent.Kind, "WebRTC signaling event kind did not round-trip.");
    Require(parsedEvent.NegotiationId == signalEvent.NegotiationId, "WebRTC signaling event negotiation id did not round-trip.");
    Require(parsedEvent.Description.Sdp == description.Sdp, "WebRTC signaling event description did not round-trip.");
}

static void SmokeSdpNegotiationAndRtpAudioMap()
{
    var parser = new SdpParser();
    var writer = new SdpWriter();
    var description = new WebRtcSessionDescription
    {
        Type = WebRtcSessionDescriptionType.Offer,
        Sdp = BrowserAudioOffer
    };

    Require(
        WebRtcSdpNegotiation.TryParse(description, parser, out WebRtcParsedSessionDescription negotiation, out SdpStatus status),
        $"WebRTC SDP negotiation failed: {status}.");

    Require(negotiation.MediaDescriptions.Length == 1, "Expected one negotiated media section.");
    WebRtcMediaDescription media = negotiation.MediaDescriptions.Span[0];
    Require(media.IceCredentials is not null, "Expected resolved ICE credentials.");
    Require(media.ExpectedPeerIdentity is not null, "Expected resolved peer identity.");
    Require(media.Setup == WebRtcDtlsSetup.ActPass, "Expected actpass DTLS setup.");

    var sdpText = new ArrayBufferWriter<char>();
    Require(writer.TryWrite(negotiation.Sdp, sdpText) == SdpStatus.Success, "SDP writer failed.");

    RtpAudioMediaMapSide audioSide = RtpAudioMediaMapSide.FromSdp(media.SdpMedia);
    Require(
        RtpAudioMediaMap.TryCreate(audioSide, audioSide, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, media.Mid, 1, null, out RtpAudioMediaMap? audioMap) == RtpAudioMediaMapStatus.Success,
        "SDP RTP-audio format map build failed.");
    Require(audioMap!.ReceiveFormats.TryGetFormat(111, out RtpAudioFormatBinding binding), "Opus payload type was not mapped.");
    Require(binding.EncodedFormat.Encoding == AudioEncoding.Opus, "Opus payload type mapped to the wrong encoding.");
    Require(
        binding.EncodedFormat.Parameters is not null &&
        binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.OpusUseInBandFec, out EncodedAudioFormatParameter fec) &&
        fec.BooleanValue,
        "Opus FEC fmtp parameter was not mapped.");
}

static void SmokeWebRtcPeerConnectionDescriptions()
{
    // The peer connection writes the offer and the answer: an offer with one audio section, and the answer to a browser's offer.
    var parser = new SdpParser();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    WebRtcPeerConnection offering = WebRtcPeerConnection.Create(SmokeDescriptionPeerOptions());
    WebRtcPeerConnection answering = WebRtcPeerConnection.Create(SmokeDescriptionPeerOptions());
    try
    {
        offering.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
        WebRtcLocalOffer localOffer = offering.CreateOfferAsync(cancellationToken: timeout.Token).GetAwaiter().GetResult();
        Require(localOffer.Description.Type == WebRtcSessionDescriptionType.Offer, "WebRTC local offer had the wrong description type.");
        Require(parser.TryParse(localOffer.Description.Sdp, out SdpSessionDescription parsedLocalOffer) == SdpStatus.Success, "WebRTC local offer SDP did not parse.");
        Require(parsedLocalOffer.MediaSections.Length == 1, "WebRTC local offer did not contain one media section.");

        WebRtcRemoteOfferResult remote = answering.SetRemoteOfferAsync(BrowserAudioOffer, timeout.Token).GetAwaiter().GetResult();
        Require(remote.Status == WebRtcSessionStatus.Success, "WebRTC remote offer was refused.");
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        WebRtcSessionDescription localAnswer = answering.CreateAnswerAsync(timeout.Token).GetAwaiter().GetResult();
        Require(localAnswer.Type == WebRtcSessionDescriptionType.Answer, "WebRTC local answer had the wrong description type.");
        Require(parser.TryParse(localAnswer.Sdp, out SdpSessionDescription parsedLocalAnswer) == SdpStatus.Success, "WebRTC local answer SDP did not parse.");
        SdpMediaSection answerAudio = parsedLocalAnswer.MediaSections.Span[0];
        Require(answerAudio.Mid == "0", "WebRTC local answer did not preserve the remote MID.");
        Require(answerAudio.Setup == "active", "WebRTC local answer did not resolve actpass to active.");
        Require(
            answerAudio.PayloadTypes.Length == 2 &&
            answerAudio.PayloadTypes.Span[0] == 111 &&
            answerAudio.PayloadTypes.Span[1] == 0,
            "WebRTC local answer did not select Opus first and the static PCMU payload offered without an rtpmap.");
    }
    finally
    {
        offering.DisposeAsync().AsTask().GetAwaiter().GetResult();
        answering.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void SmokeWebRtcSessionStateAndAudioMediaMap()
{
    var state = new WebRtcSessionState(new WebRtcSessionStateOptions { SdpParser = new SdpParser() });
    Require(
        IceCandidateParser.TryParse(
            "candidate:2 1 udp 2122260223 192.0.2.2 54401 typ host ufrag ufrag123",
            "0",
            out IceCandidate earlyCandidate,
            out _),
        "Early ICE candidate did not parse.");
    Require(
        state.AddRemoteCandidate(earlyCandidate, out WebRtcRemoteCandidateDisposition early) == WebRtcSessionStatus.Success &&
        early == WebRtcRemoteCandidateDisposition.Queued,
        "Session state did not queue a candidate that arrived before the remote description.");

    var remoteOffer = new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Offer, Sdp = BrowserAudioOffer };
    Require(
        state.ApplyRemoteOffer(remoteOffer, "smoke-1", out WebRtcParsedSessionDescription parsedOffer) == WebRtcSessionStatus.Success,
        "Session state rejected the remote offer.");
    Require(
        state.TryTakePendingRemoteCandidate(out IceCandidate drained) && drained.EndPoint!.Port == 54401,
        "Session state did not release the queued candidate after the remote description.");

    WebRtcSessionDescription answer = SmokeAnswerTo(BrowserAudioOffer);
    Require(
        state.ApplyLocalAnswer(answer, out WebRtcMediaGeneration? generation) == WebRtcSessionStatus.Success &&
        generation is { Generation: 1, NegotiationId: "smoke-1", IceRestart: false },
        "Session state did not complete the first media generation.");

    SdpMediaSection negotiated = generation!.Answer.MediaDescriptions.Span[0].SdpMedia;
    SdpMediaSection offered = generation.Offer.MediaDescriptions.Span[0].SdpMedia;
    Require(
        RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(negotiated), RtpAudioMediaMapSide.FromSdp(offered), RtpAudioNegotiationRole.Answerer, negotiated.Direction, negotiated.Mid, generation.Generation, previous: null, out RtpAudioMediaMap? map) == RtpAudioMediaMapStatus.Success &&
        map is { Mid: "0", Version: 1 } &&
        map.ReceiveFormats.TryGetFormat(111, out _) &&
        map.SendFormats.TryGetFormat(111, out _),
        "Audio media map was not created from the first media generation.");
}

static void SmokeIceStunAndConnectivityAgent()
{
    byte[] key = IceStunMessage.CreateShortTermKey("smokePassword");
    byte[] request = new byte[IceStunMessage.MaxMessageLength];
    Require(
        IceStunMessage.TryWriteBindingRequest(
            request,
            StunTransactionId.CreateRandom(),
            new IceBindingRequest
            {
                Username = "remote:local",
                Priority = 1_862_270_975,
                Role = IceRole.Controlling,
                TieBreaker = 42,
                UseCandidate = true
            },
            key,
            out int requestLength) &&
        IceStunMessage.TryParse(request.AsSpan(0, requestLength), out IceStunMessageView parsed) &&
        parsed.UseCandidate &&
        parsed.HasFingerprint &&
        IceStunMessage.VerifyIntegrity(request.AsSpan(0, requestLength), parsed, key),
        "ICE STUN request did not round-trip with MESSAGE-INTEGRITY and FINGERPRINT.");

    var controlling = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
    {
        Mode = IceMode.PublicHostFull,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        Role = IceRole.Controlling
    });
    var controlled = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
    {
        Mode = IceMode.PublicHostFull,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0)
    });
    try
    {
        Require(controlled.TryReadCandidateEvent(out IceCandidateEvent controlledCandidate), "Controlled ICE agent gathered no host candidate.");
        controlling.SetRemoteCredentialsAsync(controlled.LocalCredentials).AsTask().GetAwaiter().GetResult();
        controlled.SetRemoteCredentialsAsync(controlling.LocalCredentials).AsTask().GetAwaiter().GetResult();
        controlling.AddRemoteCandidateAsync(controlledCandidate.Candidate).AsTask().GetAwaiter().GetResult();

        Task<IDatagramPath> left = controlling.ConnectAsync().AsTask();
        Task<IDatagramPath> right = controlled.ConnectAsync().AsTask();

        // A connected path answers the other side's checks while it is read.
        using var bothConnected = new CancellationTokenSource();
        Task leftReader = ReadPathAsync(left, bothConnected.Token);
        Task rightReader = ReadPathAsync(right, bothConnected.Token);
        IDatagramPath[] paths = Task.WhenAll(left, right).WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        bothConnected.Cancel();
        Task.WhenAll(leftReader, rightReader).GetAwaiter().GetResult();
        Require(
            paths[0].RemoteEndPoint.Equals(controlledCandidate.Candidate.EndPoint),
            "ICE agents did not select the controlled host candidate.");
        paths[0].DisposeAsync().AsTask().GetAwaiter().GetResult();
        paths[1].DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    finally
    {
        controlling.DisposeAsync().AsTask().GetAwaiter().GetResult();
        controlled.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static async Task ReadPathAsync(Task<IDatagramPath> connecting, CancellationToken stop)
{
    IDatagramPath path = await connecting;
    byte[] buffer = new byte[2048];
    try
    {
        while (!stop.IsCancellationRequested)
        {
            _ = await path.ReceiveAsync(buffer, stop);
        }
    }
    catch (OperationCanceledException)
    {
    }
}

static void SmokeStunBinding()
{
    Span<byte> transactionId = stackalloc byte[StunMessage.TransactionIdLength];
    for (int i = 0; i < transactionId.Length; i++)
    {
        transactionId[i] = (byte)(i + 1);
    }

    Span<byte> request = stackalloc byte[StunMessage.HeaderLength];
    Require(
        StunBindingMessage.TryWriteBindingRequest(request, transactionId, out int requestBytes) &&
        requestBytes == StunMessage.HeaderLength,
        "STUN binding request write failed.");

    Span<byte> response = stackalloc byte[64];
    var mappedEndPoint = new IPEndPoint(IPAddress.Parse("203.0.113.10"), 54321);
    Require(
        StunBindingMessage.TryWriteBindingSuccessResponse(response, transactionId, mappedEndPoint, out int responseBytes),
        "STUN binding success response write failed.");
    Require(
        StunBindingMessage.TryParseBindingSuccessResponse(response[..responseBytes], transactionId, out IPEndPoint reparsed) &&
        reparsed.Equals(mappedEndPoint),
        "STUN binding success response did not round-trip.");
}

static void SmokeTurnChannelData()
{
    ReadOnlySpan<byte> payload = [0x80, 0x60, 0x00, 0x01, 0xCA];
    Span<byte> packet = stackalloc byte[32];
    Require(
        TurnChannelDataMessage.TryWrite(0x4001, payload, packet, out int bytesWritten) == TurnChannelDataStatus.Success,
        "TURN ChannelData write failed.");
    Require(bytesWritten == 12, "TURN ChannelData padded length was unexpected.");
    Require(
        TurnChannelDataMessage.TryParse(packet[..bytesWritten], out TurnChannelDataView channelData) == TurnChannelDataStatus.Success,
        "TURN ChannelData parse failed.");
    Require(channelData.ChannelNumber == 0x4001, "TURN ChannelData channel number did not round-trip.");
    Require(channelData.Payload.SequenceEqual(payload), "TURN ChannelData payload did not round-trip.");
}

static void SmokeTurnAllocationControl()
{
    Span<byte> transactionId = stackalloc byte[StunMessage.TransactionIdLength];
    for (int i = 0; i < transactionId.Length; i++)
    {
        transactionId[i] = (byte)(0x30 + i);
    }

    byte[] key = StunMessage.CreateLongTermCredentialKey("user", "example.org", "pass");
    Span<byte> request = stackalloc byte[256];
    Span<byte> response = stackalloc byte[128];
    Span<byte> parsedTransactionId = stackalloc byte[StunMessage.TransactionIdLength];
    var relayedEndPoint = new IPEndPoint(IPAddress.Parse("203.0.113.80"), 61237);
    var peerEndPoint = new IPEndPoint(IPAddress.Parse("198.51.100.80"), 51347);

    Require(
        TurnAllocationMessage.TryWriteUdpAllocateRequest(request, transactionId, out int allocateRequestBytes) == TurnAllocationStatus.Success,
        "TURN Allocate request write failed.");
    Require(
        TurnAllocationMessage.TryParseUdpAllocateRequest(request[..allocateRequestBytes], parsedTransactionId) == TurnAllocationStatus.Success &&
        parsedTransactionId.SequenceEqual(transactionId),
        "TURN Allocate request did not parse.");
    Require(
        TurnAllocationMessage.TryWriteChallengeResponse(
            response,
            transactionId,
            TurnRequestKind.Allocate,
            401,
            "example.org",
            "nonce-value",
            out int challengeBytes) == TurnAllocationStatus.Success,
        "TURN Allocate challenge write failed.");
    Require(
        TurnAllocationMessage.TryParseChallengeResponse(
            response[..challengeBytes],
            transactionId,
            out TurnAllocationChallenge challenge) == TurnAllocationStatus.Unauthorized &&
        challenge.Realm == "example.org" &&
        challenge.Nonce == "nonce-value",
        "TURN Allocate challenge did not parse.");
    Require(
        TurnAllocationMessage.TryWriteAuthenticatedUdpAllocateRequest(
            request,
            transactionId,
            "user",
            "example.org",
            "nonce-value",
            key,
            out int authenticatedAllocateBytes) == TurnAllocationStatus.Success,
        "Authenticated TURN Allocate request write failed.");
    Require(
        TurnAllocationMessage.TryVerifyMessageIntegrity(request[..authenticatedAllocateBytes], key),
        "Authenticated TURN Allocate request MESSAGE-INTEGRITY failed.");
    Require(
        TurnAllocationMessage.TryWriteAllocateSuccessResponse(
            response,
            transactionId,
            relayedEndPoint,
            TimeSpan.FromSeconds(600),
            out int allocateSuccessBytes) == TurnAllocationStatus.Success,
        "TURN Allocate success write failed.");
    Require(
        TurnAllocationMessage.TryParseAllocateSuccessResponse(
            response[..allocateSuccessBytes],
            transactionId,
            out IPEndPoint parsedRelayedEndPoint,
            out TimeSpan parsedLifetime) == TurnAllocationStatus.Success &&
        parsedRelayedEndPoint.Equals(relayedEndPoint) &&
        parsedLifetime == TimeSpan.FromSeconds(600),
        "TURN Allocate success did not parse.");

    Require(
        TurnAllocationMessage.TryWriteAuthenticatedCreatePermissionRequest(
            request,
            transactionId,
            peerEndPoint,
            "user",
            "example.org",
            "nonce-value",
            key,
            out int permissionBytes) == TurnAllocationStatus.Success,
        "TURN CreatePermission request write failed.");
    Require(
        TurnAllocationMessage.TryParseCreatePermissionRequest(
            request[..permissionBytes],
            parsedTransactionId,
            out IPEndPoint parsedPermissionPeer) == TurnAllocationStatus.Success &&
        parsedPermissionPeer.Equals(peerEndPoint) &&
        TurnAllocationMessage.TryVerifyMessageIntegrity(request[..permissionBytes], key),
        "TURN CreatePermission request did not parse.");

    Require(
        TurnAllocationMessage.TryWriteAuthenticatedChannelBindRequest(
            request,
            transactionId,
            0x4001,
            peerEndPoint,
            "user",
            "example.org",
            "nonce-value",
            key,
            out int channelBindBytes) == TurnAllocationStatus.Success,
        "TURN ChannelBind request write failed.");
    Require(
        TurnAllocationMessage.TryParseChannelBindRequest(
            request[..channelBindBytes],
            parsedTransactionId,
            out ushort parsedChannelNumber,
            out IPEndPoint parsedChannelPeer) == TurnAllocationStatus.Success &&
        parsedChannelNumber == 0x4001 &&
        parsedChannelPeer.Equals(peerEndPoint) &&
        TurnAllocationMessage.TryVerifyMessageIntegrity(request[..channelBindBytes], key),
        "TURN ChannelBind request did not parse.");

    Require(
        TurnAllocationMessage.TryWriteAuthenticatedRefreshRequest(
            request,
            transactionId,
            TimeSpan.FromSeconds(300),
            "user",
            "example.org",
            "nonce-value",
            key,
            out int refreshBytes) == TurnAllocationStatus.Success,
        "TURN Refresh request write failed.");
    Require(
        TurnAllocationMessage.TryParseRefreshRequest(
            request[..refreshBytes],
            parsedTransactionId,
            out TimeSpan refreshLifetime) == TurnAllocationStatus.Success &&
        refreshLifetime == TimeSpan.FromSeconds(300) &&
        TurnAllocationMessage.TryVerifyMessageIntegrity(request[..refreshBytes], key),
        "TURN Refresh request did not parse.");

    var inner = new InMemoryDatagramPath();
    byte[] inboundPayload = [0x80, 0x60, 0x00, 0x02];
    byte[] encodedInbound = new byte[32];
    Require(
        TurnChannelDataMessage.TryWrite(0x4001, inboundPayload, encodedInbound, out int encodedInboundBytes) ==
            TurnChannelDataStatus.Success,
        "TURN ChannelData inbound test packet write failed.");
    inner.EnqueueReceive(encodedInbound.AsMemory(0, encodedInboundBytes));
    var path = new TurnChannelDataDatagramPath(inner, 0x4001);
    byte[] receiveBuffer = new byte[32];
    DatagramReceiveResult received = path.ReceiveAsync(receiveBuffer).AsTask().GetAwaiter().GetResult();
    Require(received.HasDatagram && receiveBuffer.AsSpan(0, received.BytesWritten).SequenceEqual(inboundPayload),
        "TURN ChannelData path did not unwrap inbound media.");

    byte[] outboundPayload = [0x80, 0x60, 0x00, 0x03];
    path.SendAsync(outboundPayload).AsTask().GetAwaiter().GetResult();
    Require(
        inner.SentDatagrams.Count == 1 &&
        TurnChannelDataMessage.TryParse(inner.SentDatagrams[0], out TurnChannelDataView outbound) ==
            TurnChannelDataStatus.Success &&
        outbound.ChannelNumber == 0x4001 &&
        outbound.Payload.SequenceEqual(outboundPayload),
        "TURN ChannelData path did not wrap outbound media.");
    path.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

static void SmokeRtpAndRtcp()
{
    byte[] payload = [0xDE, 0xAD, 0xBE, 0xEF];
    uint[] csrcs = [0xCAFE0001u, 0xCAFE0002u];
    var packet = new RtpPacket
    {
        Header = new RtpHeader
        {
            PayloadType = 111,
            Marker = true,
            SequenceNumber = 0x1234,
            Timestamp = 0x01020304,
            Ssrc = 0xA1A2A3A4,
            CsrcCount = 2
        },
        Csrcs = csrcs,
        Payload = payload,
        ArrivalTime = DateTimeOffset.UnixEpoch
    };

    Span<byte> rtpBuffer = stackalloc byte[64];
    Require(RtpPacketWriter.TryWrite(packet, rtpBuffer, out int rtpBytes) == RtpPacketStatus.Success, "RTP write failed.");
    Require(RtpPacketReader.TryParse(rtpBuffer[..rtpBytes], out RtpPacketView view) == RtpPacketStatus.Success, "RTP parse failed.");
    Require(view.Header.SequenceNumber == 0x1234 && view.Payload.SequenceEqual(payload), "RTP packet did not round-trip.");
    RtpCsrcEnumerator parsedCsrcs = view.GetCsrcs();
    Require(parsedCsrcs.MoveNext() && parsedCsrcs.Current == csrcs[0], "RTP first CSRC did not round-trip.");
    Require(parsedCsrcs.MoveNext() && parsedCsrcs.Current == csrcs[1], "RTP second CSRC did not round-trip.");
    Require(!parsedCsrcs.MoveNext(), "RTP CSRC traversal produced extra values.");

    Span<RtcpReceptionReportBlock> reports = stackalloc RtcpReceptionReportBlock[1];
    reports[0] = new RtcpReceptionReportBlock
    {
        Ssrc = 0xA1A2A3A4,
        FractionLost = 0,
        CumulativePacketsLost = 0,
        ExtendedHighestSequenceNumberReceived = 0x1234,
        InterarrivalJitter = 5,
        LastSenderReport = 0,
        DelaySinceLastSenderReport = 0
    };
    var receiverReport = new RtcpReceiverReport
    {
        ReporterSsrc = 0x01020304,
        Reports = reports.ToArray()
    };

    Span<byte> rtcpBuffer = stackalloc byte[64];
    Require(
        RtcpPacketWriter.TryWriteReceiverReport(receiverReport, rtcpBuffer, out int rtcpBytes) == RtcpPacketStatus.Success,
        "RTCP receiver-report write failed.");
    Require(
        RtcpPacketReader.TryReadCompound(rtcpBuffer[..rtcpBytes], out RtcpCompoundPacketEnumerator compound) == RtcpPacketStatus.Success,
        "RTCP compound read failed.");
    Require(compound.MoveNext() && compound.Current.PacketType == RtcpPacketType.ReceiverReport, "RTCP compound packet was not a receiver report.");

    ReadOnlySpan<byte> sdesPacket =
    [
        0x81, 0xCA, 0x00, 0x03,
        0x01, 0x02, 0x03, 0x04,
        0x01, 0x04,
        (byte)'t', (byte)'e', (byte)'s', (byte)'t',
        0x00, 0x00
    ];
    Require(
        RtcpPacketReader.TryReadSourceDescription(sdesPacket, out RtcpSdesChunkEnumerator sdesChunks) == RtcpPacketStatus.Success,
        "RTCP SDES view read failed.");
    Require(sdesChunks.MoveNext(), "RTCP SDES chunk was missing.");
    Require(sdesChunks.Current.Ssrc == 0x01020304, "RTCP SDES chunk SSRC did not parse.");
    RtcpSdesItemEnumerator sdesItems = sdesChunks.Current.GetItems();
    Require(sdesItems.MoveNext(), "RTCP SDES item was missing.");
    Require(sdesItems.Current.Type == 1, "RTCP SDES item type did not parse.");
    Require(sdesItems.Current.Utf8Value.SequenceEqual("test"u8), "RTCP SDES item value did not parse.");
    Require(!sdesItems.MoveNext() && !sdesChunks.MoveNext(), "RTCP SDES traversal produced extra items.");
}

static void SmokeRtcpFeedback()
{
    RtcpNackEntry[] nackEntries =
    [
        new()
        {
            PacketId = 0x1200,
            LostPacketBitmask = 0x0001
        }
    ];
    var nack = new RtcpNackPacket
    {
        SenderSsrc = 0x01020304,
        MediaSsrc = 0x05060708,
        Entries = nackEntries
    };
    Span<byte> nackBuffer = stackalloc byte[16];
    RtcpNackEntry[] parsedNackEntries = new RtcpNackEntry[1];
    Require(
        RtcpFeedbackPacketWriter.TryWriteGenericNack(nack, nackBuffer, out int nackBytes) == RtcpPacketStatus.Success,
        "RTCP Generic NACK write failed.");
    Require(
        RtcpFeedbackPacketReader.TryParseGenericNack(nackBuffer[..nackBytes], parsedNackEntries, out RtcpNackPacket parsedNack) == RtcpPacketStatus.Success,
        "RTCP Generic NACK parse failed.");
    Require(parsedNack.Entries.Span[0].Contains(0x1201), "RTCP Generic NACK bitmask did not round-trip.");

    var fir = new RtcpFullIntraRequest
    {
        SenderSsrc = 0x01020304,
        MediaSsrc = 0,
        Entries = new[]
        {
            new RtcpFullIntraRequestEntry
            {
                Ssrc = 0x10203040,
                SequenceNumber = 7
            }
        }
    };
    Span<byte> firBuffer = stackalloc byte[20];
    RtcpFullIntraRequestEntry[] parsedFirEntries = new RtcpFullIntraRequestEntry[1];
    Require(
        RtcpFeedbackPacketWriter.TryWriteFullIntraRequest(fir, firBuffer, out int firBytes) == RtcpPacketStatus.Success,
        "RTCP FIR write failed.");
    Require(
        RtcpFeedbackPacketReader.TryParseFullIntraRequest(firBuffer[..firBytes], parsedFirEntries, out RtcpFullIntraRequest parsedFir) == RtcpPacketStatus.Success,
        "RTCP FIR parse failed.");
    Require(parsedFir.Entries.Span[0].SequenceNumber == 7, "RTCP FIR sequence number did not round-trip.");

    uint[] rembSsrcs = [0x10203040];
    var remb = new RtcpReceiverEstimatedMaximumBitrate
    {
        SenderSsrc = 0x01020304,
        MediaSsrc = 0,
        BitrateBitsPerSecond = 1_000_000,
        Ssrcs = rembSsrcs
    };
    Span<byte> rembBuffer = stackalloc byte[24];
    uint[] parsedRembSsrcs = new uint[1];
    Require(
        RtcpFeedbackPacketWriter.TryWriteReceiverEstimatedMaximumBitrate(remb, rembBuffer, out int rembBytes) == RtcpPacketStatus.Success,
        "RTCP REMB write failed.");
    Require(
        RtcpFeedbackPacketReader.TryParseReceiverEstimatedMaximumBitrate(
            rembBuffer[..rembBytes],
            parsedRembSsrcs,
            out RtcpReceiverEstimatedMaximumBitrate parsedRemb) == RtcpPacketStatus.Success,
        "RTCP REMB parse failed.");
    Require(parsedRemb.BitrateBitsPerSecond == 1_000_000, "RTCP REMB bitrate did not round-trip.");
    Require(parsedRemb.Ssrcs.Span[0] == 0x10203040, "RTCP REMB SSRC did not round-trip.");

    byte[] feedbackControlInformation = [0xAA, 0xBB, 0xCC, 0xDD];
    var rawFeedback = new RtcpFeedbackPacket
    {
        PacketType = RtcpPacketType.PayloadFeedback,
        FeedbackMessageType = 15,
        SenderSsrc = 0x01020304,
        MediaSsrc = 0x05060708,
        FeedbackControlInformation = feedbackControlInformation
    };
    Span<byte> feedbackBuffer = stackalloc byte[16];
    Require(
        RtcpFeedbackPacketWriter.TryWrite(rawFeedback, feedbackBuffer, out int feedbackBytes) == RtcpPacketStatus.Success,
        "RTCP generic feedback write failed.");
    Require(
        RtcpFeedbackPacketReader.TryParse(feedbackBuffer[..feedbackBytes], out RtcpFeedbackPacketView feedbackView) == RtcpPacketStatus.Success,
        "RTCP generic feedback parse failed.");
    Require(
        feedbackView.PacketType == RtcpPacketType.PayloadFeedback &&
        feedbackView.FeedbackMessageType == 15 &&
        feedbackView.FeedbackControlInformation.SequenceEqual(feedbackControlInformation),
        "RTCP generic feedback did not round-trip.");
}

static void SmokeLibOpus()
{
    // The bundled build (HPD-Audio.Codecs.Opus.Native, through HPD-RealtimeMedia), unless
    // HPD_LIBOPUS_PATH names another.
    string? path = Environment.GetEnvironmentVariable("HPD_LIBOPUS_PATH");
    if (!LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = string.IsNullOrEmpty(path) ? null : path }, out LibOpusCodecProviderFactory? factory, out string? error))
    {
        // A fresh clone has nothing staged until HPD-Audio.Codecs.Opus.Native/pack/prepare-libopus.cs runs.
        Require(string.IsNullOrEmpty(path), $"libopus did not load from HPD_LIBOPUS_PATH: {error}");
        Console.WriteLine($"libopus smoke skipped: {error}");
        return;
    }

    Console.WriteLine($"libopus smoke: {factory!.Version}");
    using (factory)
    {
        var format = new EncodedAudioFormat { Encoding = AudioEncoding.Opus, SampleRate = 48000, ChannelCount = 2, RtpClockRate = 48000 };
        var pcmFormat = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 };
        Require(factory!.TryCreateEncoderProvider(pcmFormat, format, new OpusCodecOptions(), new AudioEncodingOptions(), out IOpusEncoderProvider encoder), "libopus encoder was not created.");
        Require(factory.TryCreateDecoderProvider(format, new OpusCodecOptions(), out IOpusDecoderProvider decoder), "libopus decoder was not created.");
        using (encoder)
        using (decoder)
        {
            byte[] pcm = new byte[960 * 4];
            for (int i = 0; i < 960; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 10000);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), value);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((i * 4) + 2), value);
            }

            byte[] packet = new byte[1500];
            byte[] decoded = new byte[new OpusCodecOptions().MaxPcmBytes];
            Require(
                encoder.Encode(pcm, 960, packet, out int packetLength) == AudioCodecStatus.Success &&
                decoder.Decode(packet.AsSpan(0, packetLength), DecodeMode.Primary, TimeSpan.FromMilliseconds(20), false, decoded, out int decodedLength) == AudioCodecStatus.Success &&
                decodedLength == 960 * 4,
                "libopus did not round-trip a 20 ms stereo frame.");
        }
    }
}

static void SmokeVp8Pipeline()
{
    // The native package's library, unless HPD_LIBVPX_PATH names another.
    string? path = Environment.GetEnvironmentVariable("HPD_LIBVPX_PATH");
    if (!LibVpxProviderFactory.TryCreate(new LibVpxOptions { LibraryPath = string.IsNullOrEmpty(path) ? null : path }, out LibVpxProviderFactory? library, out string? error))
    {
        Require(string.IsNullOrEmpty(path), $"libvpx did not load from HPD_LIBVPX_PATH: {error}");
        Console.WriteLine($"VP8 pipeline smoke skipped: {error}");
        return;
    }

    using (library)
    {
        string result = SmokeVp8PipelineAsync(new VpxCodecFactory(library!)).GetAwaiter().GetResult();
        Console.WriteLine($"VP8 pipeline smoke: {library!.Implementation}, {result}");
    }
}

// A picture goes through a sending VideoPipeline, an SRTP transport, another one and a receiving VideoPipeline.
static async Task<string> SmokeVp8PipelineAsync(IVideoCodecFactory codecs)
{
    const int Width = 320;
    const int Height = 240;
    const int Frames = 10;
    var side = new RtpVideoMediaMapSide
    {
        Codecs =
        [
            new RtpCodecParameters
            {
                PayloadType = 96,
                MimeType = "video/VP8",
                ClockRate = 90000,
                RtcpFeedback = [RtpRtcpFeedback.PictureLossIndication, RtpRtcpFeedback.Nack]
            }
        ]
    };
    RtpVideoMediaMap Map(bool offerer)
    {
        RtpVideoMediaMapStatus status = RtpVideoMediaMap.TryCreate(
            side,
            side,
            offerer ? RtpVideoNegotiationRole.Offerer : RtpVideoNegotiationRole.Answerer,
            offerer ? SdpMediaDirection.SendOnly : SdpMediaDirection.RecvOnly,
            "v",
            1,
            null,
            out RtpVideoMediaMap? map,
            out string? refusal);
        Require(status == RtpVideoMediaMapStatus.Success, $"The VP8 media map was refused: {refusal}");
        return map!;
    }

    RtpKeying Keying(byte outbound, byte inbound) => RtpKeying.Sdes(
        new SrtpProtectionMaterial
        {
            Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
            OutboundMasterKey = Enumerable.Repeat(outbound, 16).ToArray(),
            OutboundMasterSalt = new byte[14],
            InboundMasterKey = Enumerable.Repeat(inbound, 16).ToArray(),
            InboundMasterSalt = new byte[14]
        },
        new SrtpPacketProtectionOptions());

    (IDatagramPath left, IDatagramPath right) = SmokeInMemoryDatagramPath.CreatePair();
    await using RtpTransport sendingTransport = RtpTransport.Create(new RtpTransportOptions { Path = left, Keying = Keying(1, 2) });
    await using RtpTransport receivingTransport = RtpTransport.Create(new RtpTransportOptions { Path = right, Keying = Keying(2, 1) });
    RtpSender sender = sendingTransport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video });
    RtpReceiver receiver = receivingTransport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });
    RtpVideoMediaMap sendingMap = Map(offerer: true);
    RtpVideoMediaMap receivingMap = Map(offerer: false);
    sendingTransport.Apply(sendingMap.CreateTransportParameters(sender, null));
    receivingTransport.Apply(receivingMap.CreateTransportParameters(null, receiver));

    var sink = new SmokePipelineSink();
    await using VideoPipeline sending = VideoPipeline.Start(new VideoPipelineOptions { Sender = sender, MediaMap = sendingMap, Codecs = codecs });
    await using VideoPipeline receiving = VideoPipeline.Start(new VideoPipelineOptions
    {
        Receiver = receiver,
        MediaMap = receivingMap,
        Codecs = codecs,
        InboundSink = sink
    });

    var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = Width, Height = Height };
    VideoFrame source = VideoFrame.CreateContiguous(format, new byte[format.ByteLength]);
    source.U.Data.Span.Fill(128);
    source.V.Data.Span.Fill(128);
    for (int index = 0; index < Frames; index++)
    {
        for (int i = 0; i < source.Y.Data.Length; i++)
        {
            source.Y.Data.Span[i] = (byte)((i % Width) + (i / Width) + (index * 4));
        }

        Require(sending.OutboundVideo!.TryWrite(source), "The pipeline did not take a frame.");
        await sink.Arrived.WaitAsync(TimeSpan.FromSeconds(10));
    }

    Require(sink.Width == Width && sink.Height == Height, "VP8 decoded another size.");
    return $"{Frames} frames sent and received at {sink.Width}x{sink.Height}.";
}

static void SmokeDtlsSrtpHandshake()
{
    using X509Certificate2 clientCertificate = CreateSmokeEcdsaCertificate("CN=HPD DTLS Smoke Client");
    using X509Certificate2 serverCertificate = CreateSmokeEcdsaCertificate("CN=HPD DTLS Smoke Server");
    (IDatagramPath clientPath, IDatagramPath serverPath) = SmokeInMemoryDatagramPath.CreatePair();
    var handshake = new BouncyCastleDtlsSrtpHandshake();
    SrtpProtectionProfile[] profiles = [SrtpProtectionProfile.AeadAes128Gcm, SrtpProtectionProfile.Aes128CmHmacSha1_80];

    Task<SecureHandshakeResult> client = handshake.HandshakeAsync(
        clientPath,
        new LocalCertificate { Certificate = clientCertificate },
        new SecureHandshakeOptions { PreferredLocalRole = DtlsRole.Client, SrtpProfiles = profiles }).AsTask();
    Task<SecureHandshakeResult> server = handshake.HandshakeAsync(
        serverPath,
        new LocalCertificate { Certificate = serverCertificate },
        new SecureHandshakeOptions { PreferredLocalRole = DtlsRole.Server, SrtpProfiles = profiles }).AsTask();
    SecureHandshakeResult[] results = Task.WhenAll(client, server).WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();

    Require(results[0].NegotiatedSrtpProfile == SrtpProtectionProfile.AeadAes128Gcm, "DTLS-SRTP did not negotiate AEAD_AES_128_GCM.");
    Require(results[0].PeerProof.CertificateDer.Span.SequenceEqual(serverCertificate.RawData), "DTLS client did not receive the server certificate.");
    Require(results[1].PeerProof.CertificateDer.Span.SequenceEqual(clientCertificate.RawData), "DTLS server did not receive the client certificate.");

    var schedule = new WebRtcSrtpKeySchedule();
    SrtpProtectionMaterial clientMaterial = schedule.Derive(results[0]);
    SrtpProtectionMaterial serverMaterial = schedule.Derive(results[1]);
    Require(
        clientMaterial.OutboundMasterKey.Span.SequenceEqual(serverMaterial.InboundMasterKey.Span) &&
        clientMaterial.InboundMasterSalt.Span.SequenceEqual(serverMaterial.OutboundMasterSalt.Span),
        "DTLS-SRTP keying material did not agree between client and server.");

    var builder = new SrtpPacketProtectorFactoryBuilder();
    IPacketProtector outbound = builder.Create(clientMaterial, new SrtpPacketProtectionOptions())
        .Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, 0x01020304);
    IPacketProtector inbound = builder.Create(serverMaterial, new SrtpPacketProtectionOptions())
        .Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, 0x01020304);
    byte[] packet = new byte[64];
    packet[0] = 0x80;
    packet[1] = 0x6F;
    packet[8] = 0x01;
    packet[9] = 0x02;
    packet[10] = 0x03;
    packet[11] = 0x04;
    Require(
        outbound.Protect(packet, 20, out int protectedLength) == PacketProtectionStatus.Success &&
        inbound.Unprotect(packet, protectedLength, out int plainLength) == PacketProtectionStatus.Success &&
        plainLength == 20,
        "SRTP keyed by the DTLS handshake did not round-trip between client and server.");
}

static X509Certificate2 CreateSmokeEcdsaCertificate(string subject)
{
    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
    return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
}

static void SmokeSrtpMatchesLibsrtp()
{
    // libsrtp test/srtp_driver.c srtp_validate: AES_CM_128_HMAC_SHA1_80, SSRC 0xcafebabe.
    byte[] key = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
    byte[] salt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");
    IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder().Create(
        new SrtpProtectionMaterial
        {
            Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
            OutboundMasterKey = key,
            OutboundMasterSalt = salt,
            InboundMasterKey = key,
            InboundMasterSalt = salt
        },
        new SrtpPacketProtectionOptions());
    byte[] packet = new byte[38];
    Convert.FromHexString("800F1234DECAFBADCAFEBABEABABABABABABABABABABABABABABABAB").CopyTo(packet, 0);
    IPacketProtector protector = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, 0xCAFEBABE);
    Require(
        protector.Protect(packet, 28, out int length) == PacketProtectionStatus.Success &&
        packet.AsSpan(0, length).SequenceEqual(Convert.FromHexString(
            "800F1234DECAFBADCAFEBABE4E55DC4CE79978D88CA4D215949D2402B78D6ACC99EA179B8DBB")),
        "SRTP AES_CM_128_HMAC_SHA1_80 output did not match the libsrtp reference packet.");
}

static void SmokeSrtpAndKeySchedule()
{
    byte[] masterKey = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
    byte[] masterSalt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");
    uint ssrc = 0x11223344;
    var material = new SrtpProtectionMaterial
    {
        Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
        OutboundMasterKey = masterKey,
        OutboundMasterSalt = masterSalt,
        InboundMasterKey = masterKey,
        InboundMasterSalt = masterSalt
    };
    IPacketProtectorFactory factory = new SrtpPacketProtectorFactoryBuilder()
        .Create(material, new SrtpPacketProtectionOptions());
    IPacketProtector outbound = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, ssrc);
    IPacketProtector inbound = factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, ssrc);

    Span<byte> packet = stackalloc byte[64];
    WriteRtpPacket(packet, sequenceNumber: 1, ssrc);
    Require(outbound.Protect(packet, 24, out int protectedLength) == PacketProtectionStatus.Success, "SRTP protect failed.");
    Require(inbound.Unprotect(packet, protectedLength, out int unprotectedLength) == PacketProtectionStatus.Success, "SRTP unprotect failed.");
    Require(unprotectedLength == 24, "SRTP unprotected length was unexpected.");

    var keySchedule = new WebRtcSrtpKeySchedule();
    SrtpProtectionMaterial derived = keySchedule.Derive(new SecureHandshakeResult
    {
        LocalRole = DtlsRole.Client,
        NegotiatedSrtpProfile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
        PeerProof = new PeerProofMaterial { CertificateDer = new byte[] { 0x01, 0x02, 0x03 } },
        KeyExporter = new FixedKeyExporter()
    });
    Require(derived.OutboundMasterKey.Length == 16, "DTLS-SRTP key schedule returned the wrong key length.");
    Require(derived.OutboundMasterSalt.Length == 14, "DTLS-SRTP key schedule returned the wrong salt length.");
}

static void SmokeBundledPeerConnection()
{
    // Two bundled peer connections on loopback: two audio transceivers through one ICE path, one DTLS association and
    // SRTP per SSRC, an RTP session on each stream, audio both ways on both m-lines.
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(SmokePeerConnectionOptions());
    WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(SmokePeerConnectionOptions());
    var sessions = new List<AudioPipeline>();
    try
    {
        offerer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
        offerer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, StreamIds = ["smoke"], TrackId = "smoke-track" });
        SmokeNegotiate(offerer, answerer, timeout.Token);
        Require(offerer.LocalDtlsRole == DtlsRole.Server && answerer.LocalDtlsRole == DtlsRole.Client, "The peer connections did not take the DTLS roles of actpass and active.");
        Task.WhenAll(offerer.WaitForConnectedAsync(timeout.Token), answerer.WaitForConnectedAsync(timeout.Token)).GetAwaiter().GetResult();
        WebRtcTransceiver[] local = [.. offerer.Transceivers];
        WebRtcTransceiver[] remote = [.. answerer.Transceivers];
        Require(local.Length == 2 && remote.Length == 2, "The peer connections did not negotiate two transceivers.");
        for (int i = 0; i < 2; i++)
        {
            Require(
                local[i].Negotiation is { Codec: { } codec } negotiation &&
                negotiation.Extensions.Any(extension => extension.Uri == RtpHeaderExtension.AudioLevelUri) &&
                negotiation.Extensions.Any(extension => extension.Uri == RtpHeaderExtension.MidUri) &&
                codec.RtcpFeedback.Contains(RtpRtcpFeedback.Nack),
                "The audio level, MID and NACK were not negotiated.");
            AudioPipeline left = StartSmokeStreamSession(local[i]);
            sessions.Add(left);
            AudioPipeline right = StartSmokeStreamSession(remote[i]);
            sessions.Add(right);
            Require(CarriesAudio(left.OutboundAudio!, right.InboundAudio!, timeout.Token), $"m-line {i} did not carry audio from the offerer.");
            Require(CarriesAudio(right.OutboundAudio!, left.InboundAudio!, timeout.Token), $"m-line {i} did not carry audio from the answerer.");
        }

        Require(offerer.Transport.Statistics.RejectedSrtpPackets == 0 && answerer.Transport.Statistics.RejectedSrtpPackets == 0, "SRTP rejected packets of the bundle.");
    }
    finally
    {
        foreach (AudioPipeline session in sessions)
        {
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        offerer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        answerer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // A peer whose certificate does not match its fingerprint fails DTLS.
    WebRtcPeerConnection client = WebRtcPeerConnection.Create(SmokePeerConnectionOptions());
    WebRtcPeerConnection server = WebRtcPeerConnection.Create(SmokePeerConnectionOptions());
    WebRtcPeerConnection stranger = WebRtcPeerConnection.Create(SmokePeerConnectionOptions());
    try
    {
        client.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
        stranger.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
        Task.WhenAll(client.WaitForGatheringCompleteAsync(timeout.Token), server.WaitForGatheringCompleteAsync(timeout.Token)).GetAwaiter().GetResult();
        WebRtcLocalOffer offer = client.CreateOfferAsync(cancellationToken: timeout.Token).GetAwaiter().GetResult();
        string otherFingerprint = SmokeFingerprintLine(stranger.CreateOfferAsync(cancellationToken: timeout.Token).GetAwaiter().GetResult().Description.Sdp);
        WebRtcRemoteOfferResult applied = server.SetRemoteOfferAsync(offer.Description.Sdp, timeout.Token).GetAwaiter().GetResult();
        applied.Added[0].Direction = SdpMediaDirection.SendRecv;
        string answer = server.CreateAnswerAsync(timeout.Token).GetAwaiter().GetResult().Sdp;
        client.SetRemoteAnswerAsync(answer.Replace(SmokeFingerprintLine(answer), otherFingerprint, StringComparison.Ordinal), offer.OfferId, timeout.Token).GetAwaiter().GetResult();
        try
        {
            client.WaitForConnectedAsync(timeout.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("The peer connection accepted a peer whose fingerprint did not match.");
        }
        catch (WebRtcPeerConnectionException ex) when (ex.Failure == WebRtcPeerConnectionFailure.DtlsFailed)
        {
        }
    }
    finally
    {
        client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        stranger.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void SmokeTurnStreamRelays()
{
    // Relay-only peer connections through TURN over TCP and over TLS (RFC 6062 client transport, RFC 5766 section 2.1).
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var turn = new HPD.Media.Tests.Shared.RelayingTurnServer(streams: true);
    try
    {
        foreach ((IceServerOptions server, string label) in new[] { (turn.TcpOptions, "TCP"), (turn.TlsOptions, "TLS") })
        {
            WebRtcPeerConnectionOptions relayOnly = SmokePeerConnectionOptions() with { IceServers = new[] { server }, IcePolicy = IceGatheringPolicy.RelayOnly };
            WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(relayOnly);
            WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(relayOnly);
            try
            {
                WebRtcTransceiver local = offerer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
                (string offer, string answer) = SmokeNegotiate(offerer, answerer, timeout.Token);
                Require(!offer.Contains("typ host", StringComparison.Ordinal) && offer.Contains("typ relay", StringComparison.Ordinal), $"The TURN over {label} offer did not carry only the relay.");
                Require(!answer.Contains("typ host", StringComparison.Ordinal), $"The TURN over {label} answer revealed a host.");
                Task.WhenAll(offerer.WaitForConnectedAsync(timeout.Token), answerer.WaitForConnectedAsync(timeout.Token)).GetAwaiter().GetResult();
                WebRtcTransceiver remote = answerer.Transceivers[0];
                ValueTask<RtpIncomingPacket?> read = remote.Receiver.ReadAsync(timeout.Token);
                for (int attempt = 0; attempt < 50 && !read.IsCompleted; attempt++)
                {
                    local.Sender.Send(0, new RtpOutgoingPayload { Payload = new byte[160], Timestamp = 160, Extensions = new RtpExtensionValues { AudioLevel = RtpAudioLevel.Silence } });
                    Thread.Sleep(20);
                }

                using RtpIncomingPacket? relayed = read.AsTask().GetAwaiter().GetResult();
                Require(relayed is not null, $"RTP did not cross the TURN over {label} relay.");
                Require(turn.PeerSources.All(source => turn.RelayedEndPoints.Contains(source)), $"Media bypassed the TURN over {label} relay.");
            }
            finally
            {
                offerer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                answerer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }

        Require(turn.TlsServerNames.Contains("localhost"), "TURN over TLS did not send the server name.");
    }
    finally
    {
        turn.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static WebRtcPeerConnectionOptions SmokePeerConnectionOptions() => new()
{
    Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
    Srtp = new SmokeSrtpProvider(),
    FormatRules = AudioSdpFormatRules.Default,
    Codecs = new RtpCodecCapabilities
    {
        Audio = [new RtpCodecCapability { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0, RtcpFeedback = [RtpRtcpFeedback.Nack] }]
    },
    BindAddress = IPAddress.Loopback
};

static (string Offer, string Answer) SmokeNegotiate(WebRtcPeerConnection offerer, WebRtcPeerConnection answerer, CancellationToken cancellationToken)
{
    Task.WhenAll(offerer.WaitForGatheringCompleteAsync(cancellationToken), answerer.WaitForGatheringCompleteAsync(cancellationToken)).GetAwaiter().GetResult();
    WebRtcLocalOffer offer = offerer.CreateOfferAsync(cancellationToken: cancellationToken).GetAwaiter().GetResult();
    WebRtcRemoteOfferResult remote = answerer.SetRemoteOfferAsync(offer.Description.Sdp, cancellationToken).GetAwaiter().GetResult();
    Require(remote.Status == WebRtcSessionStatus.Success, "The bundled offer was refused.");
    foreach (WebRtcTransceiver added in remote.Added)
    {
        added.Direction = SdpMediaDirection.SendRecv;
    }

    string answer = answerer.CreateAnswerAsync(cancellationToken).GetAwaiter().GetResult().Sdp;
    Require(offerer.SetRemoteAnswerAsync(answer, offer.OfferId, cancellationToken).GetAwaiter().GetResult() == WebRtcSessionStatus.Success, "The bundled answer was refused.");
    return (offer.Description.Sdp, answer);
}

static AudioPipeline StartSmokeStreamSession(WebRtcTransceiver transceiver)
{
    WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
    Require(RtpAudioMediaMap.TryCreate(
        RtpAudioMediaMapSide.FromSdp(negotiated.LocalSection),
        RtpAudioMediaMapSide.FromSdp(negotiated.RemoteSection),
        negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
        negotiated.Direction,
        transceiver.Mid,
        negotiated.Generation,
        null,
        out RtpAudioMediaMap? map) == RtpAudioMediaMapStatus.Success, "The transceiver's media map was not built.");
    return AudioPipeline.Start(new AudioPipelineOptions
    {
        Sender = transceiver.Sender,
        Receivers = [transceiver.Receiver],
        MediaMap = map!,
        Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()])
    });
}

static string SmokeFingerprintLine(string sdp) =>
    sdp.Split("\r\n").First(line => line.StartsWith("a=fingerprint:", StringComparison.Ordinal));

static void SmokePlainMediaSessions()
{
    // Two plain-RTP sessions over real loopback UDP sockets, audio both ways.
    using var leftSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    using var rightSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    leftSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    rightSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    var leftPath = new UdpDatagramPath(leftSocket, (IPEndPoint)rightSocket.LocalEndPoint!, new UdpDatagramPathOptions(), ownsSocket: false);
    var rightPath = new UdpDatagramPath(rightSocket, (IPEndPoint)leftSocket.LocalEndPoint!, new UdpDatagramPathOptions(), ownsSocket: false);
    try
    {
        RunMediaSessionPair(leftPath, RtpKeying.None, rightPath, RtpKeying.None, "Plain RTP");
    }
    finally
    {
        leftPath.DisposeAsync().AsTask().GetAwaiter().GetResult();
        rightPath.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void SmokeL16MediaSessions()
{
    // L16 over plain RTP: 16 kHz mono on payload type 96, and 48 kHz stereo split into four packets per frame.
    foreach (RtpAudioCodec codec in new[] { RtpAudioCodec.L16(16000), RtpAudioCodec.L16(48000, 2) })
    {
        (IDatagramPath left, IDatagramPath right) = SmokeInMemoryDatagramPath.CreatePair();
        RunMediaSessionPair(left, RtpKeying.None, right, RtpKeying.None, $"L16/{codec.RtpMap.ClockRate}", codec);
    }
}

static void SmokeJitterBufferAndSchedulingMediaSessions()
{
    // A plain-RTP pair with the jitter buffer and scheduling on: a 200 ms burst is paced out, played
    // through the jitter buffer, and a cleared queue stops sending.
    (IDatagramPath leftPath, IDatagramPath rightPath) = SmokeInMemoryDatagramPath.CreatePair();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    RtpAudioCodec codec = RtpAudioCodec.Pcmu();
    RtpAudioMediaMap map = CreateSmokeMediaMap(codec);
    MediaSessionOptions Options(IDatagramPath path) => new()
    {
        Path = path,
        Keying = RtpKeying.None,
        MediaMap = map,
        Codecs = RtpAudioCodec.Combine([codec]),
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        JitterBuffer = new RtpJitterBufferOptions(),
        Scheduling = new AudioSendScheduling()
    };

    Task<MediaSession> leftStart = MediaSession.StartAsync(Options(leftPath), timeout.Token).AsTask();
    Task<MediaSession> rightStart = MediaSession.StartAsync(Options(rightPath), timeout.Token).AsTask();
    MediaSession[] sessions = Task.WhenAll(leftStart, rightStart).GetAwaiter().GetResult();
    try
    {
        IClearableAudioSink outbound = sessions[0].OutboundAudio!;
        AudioFormat format = outbound.PreferredFormat!.Value;
        var frame = new AudioFrame { Data = new byte[320], Format = format, SamplesPerChannel = 160 };
        for (int i = 0; i < 10; i++)
        {
            Require(outbound.TryWrite(frame), "The paced session refused a frame of a 200 ms burst.");
        }

        Require(outbound.QueuedDuration > TimeSpan.Zero, "The paced session sent a burst without queueing it.");
        outbound.FlushAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(outbound.QueuedDuration == TimeSpan.Zero, "Flushing the paced session left frames queued.");

        AudioReadResult read = sessions[1].InboundAudio!.ReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(read.HasFrame && read.Frame.SamplesPerChannel == 160, "The jitter buffer did not play a 20 ms frame.");
        // On a machine that holds the sender up a packet can come after its turn, and is counted late, or be discarded to take back the delay.
        RtpJitterBufferStatistics jitter;
        while ((jitter = sessions[1].JitterBufferStatistics!.Value).PlayedPackets + jitter.LatePackets + jitter.DiscardedPackets < 10)
        {
            Require(!timeout.IsCancellationRequested, $"The jitter buffer did not take the paced packets: {jitter}.");
            Thread.Sleep(10);
        }

        Require(
            sessions[1].ReceivedRtpPackets == 10 && sessions[1].DroppedRtpPackets == jitter.LatePackets,
            $"The jitter buffer session miscounted the paced packets: {sessions[1].ReceivedRtpPackets} received, {sessions[1].DroppedRtpPackets} dropped, {jitter}.");

        for (int i = 0; i < 10; i++)
        {
            outbound.TryWrite(frame);
        }

        outbound.ClearAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(outbound.QueuedDuration == TimeSpan.Zero, "Clearing the paced session left frames queued.");
    }
    finally
    {
        sessions[0].DisposeAsync().AsTask().GetAwaiter().GetResult();
        sessions[1].DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void SmokeSdesMediaSessions()
{
    // Every SDES suite: a=crypto lines formatted and parsed back, SRTP material derived for each side (an MKI on
    // the offerer's key only, as SIP peers send), and two sessions keyed with it exchanging audio over loopback UDP.
    byte[] mki = [0x00, 0x00, 0x00, 0x01];
    int suites = 0;
    foreach (SdesCryptoSuite suite in SdesCryptoSuites.All)
    {
        string name = SdesCryptoSuites.GetName(suite);
        string offerLine = SdesCrypto.Format(new SdesCryptoAttribute(1, name, suite, [SdesCrypto.Generate(suite) with { Mki = mki }], []));
        string answerLine = SdesCrypto.Format(new SdesCryptoAttribute(1, name, suite, [SdesCrypto.Generate(suite)], []));
        Require(SdesCrypto.TryParse(offerLine, out SdesCryptoAttribute? offer, out SdesParseError offerError), $"The {name} offer line did not parse back ({offerError}).");
        Require(SdesCrypto.TryParse(answerLine, out SdesCryptoAttribute? answer, out SdesParseError answerError), $"The {name} answer line did not parse back ({answerError}).");
        Require(
            offer!.Suite == suite && answer!.Suite == suite && offer.Keys[0].Mki.Span.SequenceEqual(mki) && answer.Keys[0].Mki.IsEmpty,
            $"The {name} crypto lines did not round-trip.");

        SrtpProtectionMaterial offerer = SdesCrypto.CreateMaterial(offer, answer!);
        SrtpProtectionMaterial answerer = SdesCrypto.CreateMaterial(answer!, offer);
        Require(
            offerer.Profile == SdesCryptoSuites.GetProfile(suite) &&
            offerer.OutboundMasterKey.Span.SequenceEqual(answerer.InboundMasterKey.Span) &&
            offerer.OutboundMki.Span.SequenceEqual(mki) && answerer.InboundMki.Span.SequenceEqual(mki),
            $"The {name} material does not pair the two sides.");

        (UdpDatagramPath left, UdpDatagramPath right) = SmokeUdpPathPair();
        try
        {
            RunMediaSessionPair(left, RtpKeying.Sdes(offerer), right, RtpKeying.Sdes(answerer), $"SDES {name}");
        }
        finally
        {
            left.DisposeAsync().AsTask().GetAwaiter().GetResult();
            right.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        suites++;
    }

    Require(suites == 8, $"Expected 8 SDES suites, found {suites}.");
}

static bool OpusLoads()
{
    string? path = Environment.GetEnvironmentVariable("HPD_LIBOPUS_PATH");
    if (!LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { LibraryPath = string.IsNullOrEmpty(path) ? null : path }, out LibOpusCodecProviderFactory? factory, out _))
    {
        return false;
    }

    factory!.Dispose();
    return true;
}

static void SmokeRfc4733Calls()
{
    // Two calls with telephone-event negotiated: digits sent on one arrive on the other as RFC 4733 DtmfEvents.
    WebRtcCallOptions options = RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback, RtcpInterval = TimeSpan.FromMilliseconds(200) };
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    WebRtcCall offerer = WebRtcCall.OfferAsync(options, null, cancellationToken: timeout.Token).GetAwaiter().GetResult();
    WebRtcCall? answerer = null;
    try
    {
        // telephone-event runs at the audio codec's clock: 48000 beside Opus, 8000 beside the G.711 fallback when libopus is absent.
        string telephoneEvent = OpusLoads() ? "telephone-event/48000" : "telephone-event/8000";
        Require(offerer.LocalDescription.Sdp.Contains(telephoneEvent, StringComparison.Ordinal), $"The WebRTC offer did not carry {telephoneEvent}.");
        answerer = WebRtcCall.AnswerAsync(offerer.LocalDescription, options, null, cancellationToken: timeout.Token).GetAwaiter().GetResult();
        offerer.AcceptAnswerAsync(answerer.LocalDescription, timeout.Token).GetAwaiter().GetResult();
        Task.WhenAll(offerer.WaitForConnectedAsync(timeout.Token), answerer.WaitForConnectedAsync(timeout.Token)).GetAwaiter().GetResult();
        Require(offerer.Dtmf.CanSend, "The call cannot send DTMF with telephone-event negotiated.");

        Task<List<DtmfEvent>> received = SmokeReadDigitsAsync(answerer, 4, timeout.Token);
        offerer.Dtmf.SendAsync("12#9", null, timeout.Token).AsTask().GetAwaiter().GetResult();
        List<DtmfEvent> digits = received.WaitAsync(timeout.Token).GetAwaiter().GetResult();
        Require(string.Concat(digits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))) == "12#9", "The RFC 4733 digits did not arrive in order.");
        Require(
            digits.All(dtmf => dtmf.Source == DtmfSource.Rfc4733 && dtmf.Duration is { } duration &&
                duration >= TimeSpan.FromMilliseconds(80) && duration <= TimeSpan.FromMilliseconds(120)),
            "An RFC 4733 digit had the wrong source or duration.");
    }
    finally
    {
        answerer?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        offerer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static async Task<List<DtmfEvent>> SmokeReadDigitsAsync(Call call, int count, CancellationToken cancellationToken)
{
    var digits = new List<DtmfEvent>();
    await foreach (DtmfEvent dtmf in call.Dtmf.ReadAsync(cancellationToken))
    {
        digits.Add(dtmf);
        if (digits.Count == count)
        {
            break;
        }
    }

    return digits;
}

static void SmokeLatchingMediaSession()
{
    // The peer is behind a NAT-like relay that changes its source port: it signals its own address, its packets
    // arrive from the relay, and it accepts packets only from the relay. Audio reaches it only once the session
    // latches onto the relay's address.
    using var peerSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    using var relaySocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    using var sessionSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    peerSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    relaySocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    sessionSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    var peerEnd = (IPEndPoint)peerSocket.LocalEndPoint!;
    var relayEnd = (IPEndPoint)relaySocket.LocalEndPoint!;
    var sessionEnd = (IPEndPoint)sessionSocket.LocalEndPoint!;
    using var stop = new CancellationTokenSource();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    Task relay = SmokeRelayAsync(relaySocket, peerEnd, sessionEnd, stop.Token);

    RtpAudioMediaMap map = CreateSmokeMediaMap(RtpAudioCodec.Pcmu());
    var changes = new List<RtpRemoteChange>();
    var sessionPath = new UdpDatagramPath(sessionSocket, peerEnd, new UdpDatagramPathOptions { AcceptAnySource = true }, ownsSocket: false);
    var peerPath = new UdpDatagramPath(peerSocket, relayEnd, new UdpDatagramPathOptions(), ownsSocket: false);
    var heardAtPeer = new SmokeLevelSink();
    MediaSession session = MediaSession.StartAsync(new MediaSessionOptions
    {
        Path = sessionPath,
        Keying = RtpKeying.None,
        MediaMap = map,
        Codecs = RtpAudioCodec.Pcmu().Factory,
        InboundAudioSink = new SmokeLevelSink(),
        Latching = new RtpLatchingOptions(),
        RemoteChanged = change =>
        {
            lock (changes)
            {
                changes.Add(change);
            }
        }
    }, timeout.Token).AsTask().GetAwaiter().GetResult();
    MediaSession peer = MediaSession.StartAsync(new MediaSessionOptions
    {
        Path = peerPath,
        Keying = RtpKeying.None,
        MediaMap = map,
        Codecs = RtpAudioCodec.Pcmu().Factory,
        InboundAudioSink = heardAtPeer
    }, timeout.Token).AsTask().GetAwaiter().GetResult();
    try
    {
        // Before the peer speaks the session sends to the signaled address, which nothing reads.
        SmokeStreamTone(session.OutboundAudio!, 440, 10);
        Thread.Sleep(100);
        Require(heardAtPeer.LoudFrames == 0 && session.RemoteRtpEndPoint!.Equals(peerEnd), "The session reached the peer before latching.");

        Task peerSpeaks = Task.Run(() => SmokeStreamTone(peer.OutboundAudio!, 880, 30));
        SmokeStreamTone(session.OutboundAudio!, 440, 30);
        peerSpeaks.GetAwaiter().GetResult();
        SmokeWaitUntil(() => heardAtPeer.LoudFrames > 10, timeout.Token, $"The peer behind the relay heard {heardAtPeer.LoudFrames} frames.");
        Require(session.RemoteRtpEndPoint!.Equals(relayEnd) && session.RemoteSwitches == 1, "The session did not latch onto the relay.");
        lock (changes)
        {
            Require(
                changes.Count == 1 && changes[0] == new RtpRemoteChange(peerEnd, relayEnd, false, RtpRemoteChangeReason.InitialLatch),
                "The session did not report one initial latch.");
        }
    }
    finally
    {
        session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        peer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        stop.Cancel();
        relaySocket.Close();
        relay.ContinueWith(static _ => { }, TaskScheduler.Default).GetAwaiter().GetResult();
        sessionPath.DisposeAsync().AsTask().GetAwaiter().GetResult();
        peerPath.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static async Task SmokeRelayAsync(Socket relay, IPEndPoint peer, IPEndPoint session, CancellationToken cancellationToken)
{
    byte[] buffer = new byte[2048];
    while (!cancellationToken.IsCancellationRequested)
    {
        try
        {
            SocketReceiveFromResult result = await relay.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken);
            IPEndPoint target = ((IPEndPoint)result.RemoteEndPoint).Equals(peer) ? session : peer;
            await relay.SendToAsync(buffer.AsMemory(0, result.ReceivedBytes), SocketFlags.None, target, cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            return;
        }
    }
}

static void SmokeSipOfferAnswerAndHold()
{
    // Two SIP media bindings negotiated by two SipSdpNegotiators (PCMU, telephone-event 101, SDES best effort):
    // audio both ways over SRTP, an RFC 4733 digit, hold with a sendonly re-offer, and resume.
    var options = new SipMediaOptions { Sdes = SdesMode.BestEffort, Inactivity = null, RtcpInterval = TimeSpan.FromMilliseconds(250) };
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    SipRtpMedia caller = SipRtpMedia.Bind(options, IPAddress.Loopback, null, null);
    SipRtpMedia callee = SipRtpMedia.Bind(options, IPAddress.Loopback, null, null);
    try
    {
        var callerSdp = new SipSdpNegotiator(options, caller.LocalAddresses);
        var calleeSdp = new SipSdpNegotiator(options, callee.LocalAddresses);
        string offer = callerSdp.CreateOffer();
        Require(
            offer.Contains("a=rtpmap:101 telephone-event/8000", StringComparison.Ordinal) && offer.Contains("a=crypto:", StringComparison.Ordinal) &&
            offer.Contains($"m=audio {caller.LocalAddresses.RtpPort} RTP/AVP 0 8 101", StringComparison.Ordinal),
            "The SIP offer does not carry PCMU, PCMA, telephone-event and crypto lines.");
        (string answer, SipNegotiatedMedia calleeMedia) = calleeSdp.AnswerAsync(offer, SdpMediaDirection.SendRecv, timeout.Token).AsTask().GetAwaiter().GetResult();
        SipNegotiatedMedia callerMedia = callerSdp.ApplyAnswerAsync(answer, false, timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(
            callerMedia.Suite == SdesCryptoSuite.AesCm128HmacSha1_80 && calleeMedia.Suite == callerMedia.Suite &&
            callerMedia.MediaMap.SendTelephoneEvent is { PayloadType: 101, ClockRate: 8000 } && !callerMedia.RtcpMux,
            "The SIP answer did not settle on SDES AES_CM_128_HMAC_SHA1_80 with telephone-event and separate RTCP.");

        var heardByCaller = new SmokeLevelSink();
        var heardByCallee = new SmokeLevelSink();
        var digits = new List<RtpTelephoneEventObservation>();
        var handlers = new SipRtpMediaHandlers
        {
            TelephoneEventReceived = observation =>
            {
                lock (digits)
                {
                    digits.Add(observation);
                }
            }
        };
        AudioPipeline calleeSession = callee.StartAsync(calleeMedia, heardByCallee, handlers, timeout.Token).AsTask().GetAwaiter().GetResult();
        AudioPipeline callerSession = caller.StartAsync(callerMedia, heardByCaller, null, timeout.Token).AsTask().GetAwaiter().GetResult();
        SmokeSipAudioBothWays(callerSession, calleeSession, heardByCaller, heardByCallee, timeout.Token, "established");

        Require(callerSession.CanSendDtmf, "The SIP session cannot send DTMF with telephone-event negotiated.");
        callerSession.SendDtmfAsync(new[] { DtmfDigit.Five }, TimeSpan.FromMilliseconds(100), timeout.Token).AsTask().GetAwaiter().GetResult();
        SmokeWaitUntil(() => { lock (digits) { return digits.Count == 1; } }, timeout.Token, "The SIP callee did not receive the RFC 4733 digit.");
        lock (digits)
        {
            Require(digits[0] is { Code: 5, EndSeen: true }, "The SIP callee received the wrong RFC 4733 digit.");
        }

        // Hold: the caller re-offers sendonly; both sessions carry on in place, and only the caller sends.
        string hold = callerSdp.CreateOffer(SdpMediaDirection.SendOnly);
        Require(hold.Contains("a=sendonly", StringComparison.Ordinal), "The hold re-offer is not sendonly.");
        (string holdAnswer, SipNegotiatedMedia calleeHeld) = calleeSdp.AnswerAsync(hold, SdpMediaDirection.SendRecv, timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(holdAnswer.Contains("a=recvonly", StringComparison.Ordinal), "The hold answer is not recvonly.");
        SipNegotiatedMedia callerHeld = callerSdp.ApplyAnswerAsync(holdAnswer, false, timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(calleeHeld.Changes == SipMediaChange.Direction && callerHeld.Changes == SipMediaChange.Direction, "Hold changed more than the direction.");
        Require(
            ReferenceEquals(callee.ApplyAsync(calleeHeld, timeout.Token).AsTask().GetAwaiter().GetResult(), calleeSession) &&
            ReferenceEquals(caller.ApplyAsync(callerHeld, timeout.Token).AsTask().GetAwaiter().GetResult(), callerSession),
            "Hold replaced a session instead of changing it in place.");
        Require(!calleeSession.MediaMap.CanSend && !callerSession.MediaMap.CanReceive && callerSession.MediaMap.CanSend, "Hold did not stop the callee sending.");
        heardByCallee.Reset();
        SmokeStreamTone(callerSession.OutboundAudio!, 440, 25);
        SmokeWaitUntil(() => heardByCallee.LoudFrames > 5, timeout.Token, "The held callee no longer hears the caller.");

        // Resume.
        (string resumeAnswer, SipNegotiatedMedia calleeResumed) = calleeSdp.AnswerAsync(callerSdp.CreateOffer(), SdpMediaDirection.SendRecv, timeout.Token).AsTask().GetAwaiter().GetResult();
        SipNegotiatedMedia callerResumed = callerSdp.ApplyAnswerAsync(resumeAnswer, false, timeout.Token).AsTask().GetAwaiter().GetResult();
        calleeSession = callee.ApplyAsync(calleeResumed, timeout.Token).AsTask().GetAwaiter().GetResult();
        callerSession = caller.ApplyAsync(callerResumed, timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(calleeSession.MediaMap.CanSend && callerSession.MediaMap.CanReceive, "Resume did not restore sendrecv.");
        SmokeSipAudioBothWays(callerSession, calleeSession, heardByCaller, heardByCallee, timeout.Token, "resumed");
        Require(callerSession.DroppedRtpPackets == 0 && calleeSession.DroppedRtpPackets == 0, "The SIP sessions dropped packets.");
    }
    finally
    {
        caller.DisposeAsync().AsTask().GetAwaiter().GetResult();
        callee.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void SmokeSipAudioBothWays(AudioPipeline caller, AudioPipeline callee, SmokeLevelSink heardByCaller, SmokeLevelSink heardByCallee, CancellationToken cancellationToken, string label)
{
    heardByCaller.Reset();
    heardByCallee.Reset();
    Task callerSends = Task.Run(() => SmokeStreamTone(caller.OutboundAudio!, 440, 25), cancellationToken);
    SmokeStreamTone(callee.OutboundAudio!, 1000, 25);
    callerSends.GetAwaiter().GetResult();
    SmokeWaitUntil(() => heardByCaller.LoudFrames > 5 && heardByCallee.LoudFrames > 5, cancellationToken, $"The {label} SIP call did not carry audio both ways.");
}

static void SmokeDtmfTones()
{
    // All 16 keys from the tone generator, through G.711 (mu-law and A-law), read back by the detector in order.
    var digits = new DtmfDigit[16];
    for (int i = 0; i < digits.Length; i++)
    {
        digits[i] = (DtmfDigit)i;
    }

    var generator = new DtmfToneGenerator(8000);
    foreach (DtmfDigit digit in digits)
    {
        generator.Enqueue(digit, TimeSpan.FromMilliseconds(80));
    }

    var pcm = new List<short>();
    short[] block = new short[160];
    while (generator.IsActive)
    {
        int written = generator.Render(block);
        pcm.AddRange(block.AsSpan(0, written).ToArray());
        if (written == 0)
        {
            break;
        }
    }

    pcm.AddRange(new short[800]);
    string expected = string.Concat(digits.Select(DtmfDigits.ToChar));
    foreach (AudioEncoding law in new[] { AudioEncoding.Pcmu, AudioEncoding.Pcma })
    {
        short[] coded = [.. pcm.Select(sample => HPD.Audio.Codecs.G711.G711Codec.DecodeSample(HPD.Audio.Codecs.G711.G711Codec.EncodeSample(sample, law), law))];
        List<DtmfEvent> found = SmokeDetectDtmf(coded, 8000);
        string keys = string.Concat(found.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit)));
        Require(keys == expected, $"The tones through {law} decoded as '{keys}', not '{expected}'.");
        Require(found.All(dtmf => dtmf.Source == DtmfSource.InBand && dtmf.Duration is { } duration && duration >= TimeSpan.FromMilliseconds(60)), $"A tone through {law} was too short.");
    }
}

static List<DtmfEvent> SmokeDetectDtmf(short[] samples, int sampleRate)
{
    var found = new List<DtmfEvent>();
    var detector = new DtmfToneDetector(sampleRate);
    detector.Process(samples, DateTimeOffset.UnixEpoch, found.Add);
    detector.Flush(found.Add);
    return found;
}

static void SmokeComfortNoise()
{
    // RFC 3389 comfort noise at -40 dBov, white and spectrally shaped, renders at its level within 1 dB.
    foreach (byte[] coefficients in new[] { Array.Empty<byte>(), new[] { ComfortNoiseGenerator.QuantizeReflectionCoefficient(0.7), ComfortNoiseGenerator.QuantizeReflectionCoefficient(-0.3) } })
    {
        var generator = new ComfortNoiseGenerator(8000);
        generator.Update(40, coefficients);
        Require(generator.IsActive && generator.Level == 40 && generator.Order == coefficients.Length, "The comfort-noise generator did not take the update.");
        short[] noise = new short[8000 * 4];
        for (int offset = 0; offset < noise.Length; offset += 160)
        {
            generator.Render(noise.AsSpan(offset, 160));
        }

        // Skip the 10 ms fade-in.
        double level = 20 * Math.Log10(SmokeRms(noise.AsSpan(800)) / ComfortNoiseGenerator.LevelToRms(40));
        Require(Math.Abs(level) <= 1.0, $"Comfort noise of order {coefficients.Length} rendered {level:F2} dB off its level.");
    }
}

static (UdpDatagramPath Left, UdpDatagramPath Right) SmokeUdpPathPair()
{
    var leftSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    var rightSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    leftSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    rightSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    return (
        new UdpDatagramPath(leftSocket, (IPEndPoint)rightSocket.LocalEndPoint!, new UdpDatagramPathOptions(), ownsSocket: true),
        new UdpDatagramPath(rightSocket, (IPEndPoint)leftSocket.LocalEndPoint!, new UdpDatagramPathOptions(), ownsSocket: true));
}

/// <summary>Writes 20 ms frames of a tone on a real-time clock, as a capture device would.</summary>
static void SmokeStreamTone(IAudioSink sink, double frequency, int frames)
{
    AudioFormat format = sink.PreferredFormat!.Value;
    int samples = format.SampleRate / 50;
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
    for (int frame = 0; frame < frames; frame++)
    {
        timer.WaitForNextTickAsync().AsTask().GetAwaiter().GetResult();
        byte[] pcm = new byte[samples * format.ChannelCount * 2];
        for (int i = 0; i < samples; i++)
        {
            short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * format.ChannelCount) + channel) * 2), value);
            }
        }

        Require(sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }), "A session refused a tone frame.");
    }
}

static void SmokeResampler()
{
    // A 1 kHz tone 8 kHz -> 48 kHz -> 8 kHz in 20 ms frames keeps its level within 0.1 dB.
    short[] tone = new short[8000];
    for (int i = 0; i < tone.Length; i++)
    {
        tone[i] = (short)Math.Round(16000 * Math.Sin(2 * Math.PI * 1000 * i / 8000));
    }

    var up = new AudioResampler(8000, 48000, 1);
    var down = new AudioResampler(48000, 8000, 1);
    short[] wide = new short[up.GetMaxOutputLength(160)];
    short[] narrow = new short[down.GetMaxOutputLength(960)];
    var result = new List<short>(8000);
    for (int offset = 0; offset < tone.Length; offset += 160)
    {
        int widened = up.Process(tone.AsSpan(offset, 160), wide);
        Require(widened == 960, "The resampler did not turn 20 ms at 8 kHz into 20 ms at 48 kHz.");
        int narrowed = down.Process(wide.AsSpan(0, widened), narrow);
        Require(narrowed == 160, "The resampler did not turn 20 ms at 48 kHz into 20 ms at 8 kHz.");
        result.AddRange(narrow.AsSpan(0, narrowed).ToArray());
    }

    double gain = 20 * Math.Log10(SmokeRms(result.ToArray().AsSpan(800, 6400)) / SmokeRms(tone.AsSpan(800, 6400)));
    Require(Math.Abs(gain) <= 0.1, $"The resampler round trip changed the level by {gain:F3} dB.");

    var target = new SmokeCountingViewSink();
    var viewSink = new ResamplingFrameViewSink(target, 16000, AudioResamplerQuality.LowLatency);
    var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
    Require(viewSink.TryWrite(new AudioFrameView(new byte[320], format, 160)) && target.LastSamples == 320, "The resampling view sink did not resample a frame.");
}

static double SmokeRms(ReadOnlySpan<short> samples)
{
    double sum = 0;
    foreach (short sample in samples)
    {
        sum += (double)sample * sample;
    }

    return Math.Sqrt(sum / samples.Length);
}

static void RunMediaSessionPair(IDatagramPath leftPath, RtpKeying leftKeying, IDatagramPath rightPath, RtpKeying rightKeying, string label, RtpAudioCodec? codec = null)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    RtpAudioCodec resolved = codec ?? RtpAudioCodec.Pcmu();
    RtpAudioMediaMap map = CreateSmokeMediaMap(resolved);
    Task<MediaSession> leftStart = MediaSession.StartAsync(SmokeSessionOptions(leftPath, leftKeying, map, resolved), timeout.Token).AsTask();
    Task<MediaSession> rightStart = MediaSession.StartAsync(SmokeSessionOptions(rightPath, rightKeying, map, resolved), timeout.Token).AsTask();
    MediaSession[] sessions = Task.WhenAll(leftStart, rightStart).GetAwaiter().GetResult();
    try
    {
        Require(CarriesAudio(sessions[0].OutboundAudio!, sessions[1].InboundAudio!, timeout.Token), $"{label} session did not carry audio left to right.");
        Require(CarriesAudio(sessions[1].OutboundAudio!, sessions[0].InboundAudio!, timeout.Token), $"{label} session did not carry audio right to left.");
        Require(sessions[0].ReceivedRtpPackets > 0 && sessions[1].ReceivedRtpPackets > 0, $"{label} sessions did not count received RTP packets.");
    }
    finally
    {
        sessions[0].DisposeAsync().AsTask().GetAwaiter().GetResult();
        sessions[1].DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static bool CarriesAudio(IAudioSink outbound, IAudioSource inbound, CancellationToken cancellationToken)
{
    AudioFormat format = outbound.PreferredFormat!.Value;
    int samples = format.SampleRate / 50;
    var frame = new AudioFrame { Data = new byte[samples * format.ChannelCount * 2], Format = format, SamplesPerChannel = samples };
    ValueTask<AudioReadResult> read = inbound.ReadAsync(cancellationToken);
    for (int attempt = 0; attempt < 100 && !read.IsCompleted; attempt++)
    {
        if (!outbound.TryWrite(frame))
        {
            return false;
        }

        Thread.Sleep(20);
    }

    AudioReadResult received = read.AsTask().GetAwaiter().GetResult();
    return received.HasFrame && received.Frame.Format.SampleRate == format.SampleRate;
}

static MediaSessionOptions SmokeSessionOptions(IDatagramPath path, RtpKeying keying, RtpAudioMediaMap map, RtpAudioCodec? codec = null) => new()
{
    Path = path,
    Keying = keying,
    MediaMap = map,
    Codecs = RtpAudioCodec.Combine([codec ?? RtpAudioCodec.Pcmu()]),
    RtcpInterval = TimeSpan.FromMilliseconds(200)
};

static RtpAudioMediaMap CreateSmokeMediaMap(RtpAudioCodec codec)
{
    var local = new SdpMediaOfferOptions
    {
        Kind = SdpMediaKind.Audio,
        Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } }
    };
    SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(local, "RTP/AVP");
    Require(SdpMediaNegotiator.TryAnswer(offer, local, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer), $"The {codec.RtpMap.EncodingName} audio offer was not answered.");
    Require(
        RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(answer), RtpAudioMediaMapSide.FromSdp(offer), RtpAudioNegotiationRole.Answerer, answer.Direction, answer.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map) == RtpAudioMediaMapStatus.Success,
        $"The {codec.RtpMap.EncodingName} audio media map was not created.");
    return map!;
}


// A video call as a consumer makes it: the defaults' video, two calls over loopback, a picture there and back.
static void SmokeWebRtcVideoCall()
{
    WebRtcCallOptions options = RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Video = RealtimeMediaDefaults.Video
    };
    if (options.Video!.Codecs.Capabilities.Count == 0)
    {
        Require(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HPD_LIBVPX_PATH")), "libvpx did not load from HPD_LIBVPX_PATH.");
        Console.WriteLine("WebRTC video call smoke skipped: libvpx is not available.");
        return;
    }

    SmokeWebRtcVideoCallAsync(options).GetAwaiter().GetResult();
    Console.WriteLine("WebRTC video call smoke: VP8 there and back.");
}

static async Task SmokeWebRtcVideoCallAsync(WebRtcCallOptions options)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    await using WebRtcCall offerer = await WebRtcCall.OfferAsync(options, cancellationToken: timeout.Token);
    await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, options, cancellationToken: timeout.Token);
    await offerer.AcceptAnswerAsync(answerer.LocalDescription, timeout.Token);
    await Task.WhenAll(offerer.WaitForConnectedAsync(timeout.Token), answerer.WaitForConnectedAsync(timeout.Token));

    var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 240 };
    byte[] data = new byte[format.ByteLength];
    data.AsSpan().Fill(128);
    VideoFrame picture = VideoFrame.CreateContiguous(format, data);
    foreach ((WebRtcCall from, WebRtcCall to) in new[] { (offerer, answerer), (answerer, offerer) })
    {
        await using IAsyncEnumerator<OwnedVideoFrame> received = to.Video.ReadAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        Task<bool> arrived = received.MoveNextAsync().AsTask();
        using var tick = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (!arrived.IsCompleted)
        {
            from.Video.Outbound.TryWrite(picture);
            await tick.WaitForNextTickAsync(timeout.Token);
        }

        Require(await arrived, "The video call ended before a picture arrived.");
        using OwnedVideoFrame frame = received.Current;
        Require(frame.Frame.Format.Width == 320 && frame.Frame.Format.Height == 240, "The video call changed the picture size.");
    }
}

static void SmokeWebRtcCall()
{
    WebRtcCallOptions options = RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback };
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

    // The answering side: a host whose handler echoes every frame, admitted through the endpoint.
    var handled = new TaskCompletionSource<CallEnd?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var host = new CallHost(async (call, ct) =>
    {
        try
        {
            await call.WaitForConnectedAsync(ct);
            while (true)
            {
                AudioReadResult frame = await call.Audio.Inbound!.ReadAsync(ct);
                if (!frame.HasFrame || !call.Audio.Outbound!.TryWrite(frame.Frame))
                {
                    return;
                }
            }
        }
        finally
        {
            _ = call.WaitForEndAsync().ContinueWith(_ => handled.TrySetResult(call.End), TaskScheduler.Default);
        }
    }, new CallHostOptions { MaxCalls = 1 });
    var endpoint = new WebRtcCallEndpoint(host, options);
    WebRtcCall offerer = WebRtcCall.OfferAsync(options, "pc_smoke_offerer", cancellationToken: timeout.Token).GetAwaiter().GetResult();
    try
    {
        Require(offerer.Id == "pc_smoke_offerer", "The offering call did not keep its id.");
        WebRtcOfferResponse answer = endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = offerer.LocalDescription.Sdp, Sections = offerer.LocalDescription.Sections }, caller: null, timeout.Token).GetAwaiter().GetResult();
        Require(answer.PcId.StartsWith("pc_", StringComparison.Ordinal) && host.ActiveCalls == 1, "The endpoint did not admit the call into the host.");
        try
        {
            endpoint.HandleOfferAsync(new WebRtcOfferRequest { Sdp = offerer.LocalDescription.Sdp, Sections = offerer.LocalDescription.Sections }, caller: null, timeout.Token).GetAwaiter().GetResult();
            throw new InvalidOperationException("The host admitted a second call beyond MaxCalls = 1.");
        }
        catch (CallException ex) when (ex.Reason == CallFailure.Busy)
        {
        }

        offerer.AcceptAnswerAsync(new WebRtcCallDescription { Sdp = answer.Sdp, Sections = answer.Sections }, timeout.Token).GetAwaiter().GetResult();
        offerer.WaitForConnectedAsync(timeout.Token).GetAwaiter().GetResult();
        if (!host.TryGetCall(answer.PcId, out Call? answerer) || answerer is not WebRtcCall)
        {
            throw new InvalidOperationException("The host does not hold the answered call.");
        }

        Require(CarriesAudio(offerer.Audio.Outbound!, offerer.Audio.Inbound!, timeout.Token), "The call did not carry audio there and back.");
        Require(offerer.Audio.Statistics.ReceivedPackets > 0 && answerer.Audio.Statistics.ReceivedPackets > 0, "The call statistics did not count received packets.");

        endpoint.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Require(host.ActiveCalls == 0 && answerer.State == CallState.Closed, "Disposing the endpoint did not end its call.");
        Require(handled.Task.WaitAsync(timeout.Token).GetAwaiter().GetResult() == CallEnd.HostStopped, "The ended call did not report HostStopped.");
    }
    finally
    {
        offerer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        endpoint.DisposeAsync().AsTask().GetAwaiter().GetResult();
        host.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    string json = System.Text.Json.JsonSerializer.Serialize(
        new WebRtcOfferResponse { Sdp = "v=0", Sections = new Dictionary<string, WebRtcSectionKind> { ["0"] = WebRtcSectionKind.Voice }, PcId = "pc_1" },
        WebRtcCallJsonContext.Default.WebRtcOfferResponse);
    Require(json.Contains("\"pc_id\":\"pc_1\"", StringComparison.Ordinal), "The endpoint JSON lost its pipecat names.");
    Require(json.Contains("\"sections\":{\"0\":\"voice\"}", StringComparison.Ordinal), "The endpoint JSON lost the sections' names.");
    WebRtcCandidateRequest? candidates = System.Text.Json.JsonSerializer.Deserialize(
        """{"pc_id":"pc_1","candidates":[{"candidate":"candidate:1 1 udp 1 192.0.2.1 9 typ host","sdp_mid":"0","sdp_mline_index":0}]}""",
        WebRtcCallJsonContext.Default.WebRtcCandidateRequest);
    Require(candidates is { PcId: "pc_1" } && candidates.Candidates[0].SdpMLineIndex == 0, "The endpoint candidate JSON did not parse.");
}

static void SmokeCarrierCall()
{
    const string accountSid = "AC0123456789abcdef0123456789abcdef";
    const string callSid = "CA0123456789abcdef0123456789abcdef";
    const string authToken = "smoke-auth-token";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

    // Signatures: the SDK's vector (RequestValidatorTest), computed and validated.
    KeyValuePair<string, string>[] vectorForm =
    [
        new("CallSid", "CA1234567890ABCDE"),
        new("Caller", "+14158675309"),
        new("Digits", "1234"),
        new("From", "+14158675309"),
        new("To", "+18005551212")
    ];
    const string vectorUrl = "https://mycompany.com/myapp.php?foo=1&bar=2";
    Require(TwilioCarrier.ComputeSignature("12345", vectorUrl, vectorForm) == "RSOYDt4T1cUTdK1PDd93/VVr8B8=", "The Twilio signature did not match the SDK vector.");
    Require(TwilioCarrier.ValidateSignature("12345", vectorUrl, vectorForm, "RSOYDt4T1cUTdK1PDd93/VVr8B8="), "The SDK vector's signature did not validate.");
    Require(!TwilioCarrier.ValidateSignature("12345", vectorUrl, vectorForm, "RSOYDt4T1cUTdK1PDd93/VVr8B8"), "A wrong signature validated.");

    var api = new SmokeTwilioApi();
    using var carrier = new TwilioCarrier(new TwilioCarrierOptions { AccountSid = accountSid, AuthToken = authToken, HttpHandler = api });

    // TwiML, with the caller's number as a stream parameter and XML escaping.
    var announced = new CarrierIncomingCall { Carrier = TwilioCarrier.CarrierName, CallId = callSid, From = "+14158675309", To = "+18005551212", AccountId = accountSid };
    CarrierHttpResponse connect = carrier.Connect(announced, "wss://smoke.example/phone/twilio/media/t", new Dictionary<string, string> { ["agent"] = "a&b" });
    Require(connect.Status == 200 && connect.ContentType == "text/xml" &&
        connect.Body!.Contains("<Connect><Stream url=\"wss://smoke.example/phone/twilio/media/t\">", StringComparison.Ordinal) &&
        connect.Body.Contains("name=\"hpd_from\" value=\"+14158675309\"", StringComparison.Ordinal) &&
        connect.Body.Contains("value=\"a&amp;b\"", StringComparison.Ordinal) &&
        connect.Body.EndsWith("</Connect></Response>", StringComparison.Ordinal), "The Twilio TwiML for a connected call is wrong.");
    Require(carrier.Reject(CarrierRejectReason.Busy).Body!.Contains("<Reject reason=\"busy\"", StringComparison.Ordinal), "The Twilio TwiML for a busy call is wrong.");

    // A call through the endpoint: a signed webhook mints a token, the signed upgrade spends it,
    // and the media socket (a loopback WebSocket pair) admits a carrier call into the host.
    var admitted = new TaskCompletionSource<CarrierCall>(TaskCreationOptions.RunContinuationsAsynchronously);
    var host = new CallHost(async (call, ct) =>
    {
        admitted.TrySetResult((CarrierCall)call);
        await call.WaitForEndAsync();
    });
    var endpoint = new CarrierCallEndpoint(host, new CarrierCallEndpointOptions { Carriers = [carrier] });
    try
    {
        const string webhookUrl = "https://smoke.example/phone/twilio";
        KeyValuePair<string, string>[] form = [new("AccountSid", accountSid), new("CallSid", callSid), new("From", "+14158675309"), new("To", "+18005551212")];
        string body = string.Join('&', form.Select(field => field.Key + "=" + Uri.EscapeDataString(field.Value)));
        CarrierHttpResponse twiml = endpoint.HandleWebhookAsync(TwilioCarrier.CarrierName, new CarrierHttpRequest
        {
            Url = webhookUrl,
            Method = "POST",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Twilio-Signature"] = TwilioCarrier.ComputeSignature(authToken, webhookUrl, form) },
            Body = System.Text.Encoding.UTF8.GetBytes(body),
            ContentType = "application/x-www-form-urlencoded"
        }, timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(twiml.Status == 200 && twiml.Body is not null, "The signed Twilio webhook was not answered.");
        string streamUrl = System.Xml.Linq.XDocument.Parse(twiml.Body!).Root!.Element("Connect")!.Element("Stream")!.Attribute("url")!.Value;
        Require(streamUrl.StartsWith("wss://smoke.example/phone/twilio/media/", StringComparison.Ordinal), "The TwiML stream URL is not the wss media route.");
        CarrierHttpResponse unsigned = endpoint.HandleWebhookAsync(TwilioCarrier.CarrierName, new CarrierHttpRequest
        {
            Url = webhookUrl,
            Method = "POST",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Body = System.Text.Encoding.UTF8.GetBytes(body),
            ContentType = "application/x-www-form-urlencoded"
        }, timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(unsigned.Status == 403 && unsigned.Body is null, "An unsigned Twilio webhook was not refused with an empty 403.");

        string token = streamUrl[(streamUrl.LastIndexOf('/') + 1)..];
        var upgrade = new CarrierHttpRequest
        {
            Url = "https://smoke.example/phone/twilio/media/" + token,
            Method = "GET",
            Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-Twilio-Signature"] = TwilioCarrier.ComputeSignature(authToken, streamUrl, []) }
        };
        Require(endpoint.AuthorizeMediaSocket(TwilioCarrier.CarrierName, token, upgrade, out CarrierMediaGrant? grant) is null && grant?.CallId == callSid, "The signed upgrade with a fresh token was refused.");
        Require(endpoint.AuthorizeMediaSocket(TwilioCarrier.CarrierName, token, upgrade, out _)?.Status == 403, "A spent stream token was accepted again.");

        (WebSocket server, WebSocket client) = SmokeWebSocketPair();
        Task media = endpoint.RunMediaSocketAsync(grant!, server, timeout.Token);
        using var twilio = new SmokeTwilioPeer(client);
        twilio.Send("""{"event":"connected","protocol":"Call","version":"1.0.0"}""");
        twilio.Send($$$"""{"event":"start","sequenceNumber":"1","start":{"accountSid":"{{{accountSid}}}","streamSid":"{{{SmokeTwilioPeer.StreamSid}}}","callSid":"{{{callSid}}}","tracks":["inbound"],"mediaFormat":{"encoding":"audio/x-mulaw","sampleRate":8000,"channels":1},"customParameters":{"hpd_from":"+14158675309","hpd_to":"+18005551212","hpd_direction":"inbound"}},"streamSid":"{{{SmokeTwilioPeer.StreamSid}}}"}""");
        CarrierCall call = admitted.Task.WaitAsync(timeout.Token).GetAwaiter().GetResult();
        Require(call.Id == callSid && call.Info.From == "+14158675309" && call.Info.MediaFormat.SampleRate == 8000 && call.State == CallState.Connected, "The admitted carrier call does not describe the stream's start.");

        // Inbound: five 20 ms mu-law messages of a 1 kHz tone arrive as 8 kHz frames.
        byte[] mulaw = new byte[160];
        for (int i = 0; i < mulaw.Length; i++)
        {
            mulaw[i] = HPD.Audio.Codecs.G711.G711Codec.EncodeSample((short)Math.Round(10000 * Math.Sin(2 * Math.PI * 1000 * i / 8000)), AudioEncoding.Pcmu);
        }

        string payload = Convert.ToBase64String(mulaw);
        for (int chunk = 1; chunk <= 5; chunk++)
        {
            twilio.Send($$"""{"event":"media","sequenceNumber":"{{chunk + 1}}","media":{"track":"inbound","chunk":"{{chunk}}","timestamp":"{{(chunk - 1) * 20}}","payload":"{{payload}}"},"streamSid":"{{SmokeTwilioPeer.StreamSid}}"}""");
        }

        for (int i = 0; i < 5; i++)
        {
            AudioReadResult read = call.Audio.Inbound!.ReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            Require(read.HasFrame && read.Frame.Format.SampleRate == 8000 && read.Frame.Format.ChannelCount == 1 && read.Frame.SamplesPerChannel == 160, "A Twilio media message did not arrive as a 20 ms 8 kHz frame.");
        }

        // DTMF from the caller. The reader subscribes on its first MoveNextAsync, before the digit.
        IAsyncEnumerator<DtmfEvent> digits = call.Dtmf.ReadAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        Task<bool> next = digits.MoveNextAsync().AsTask();
        twilio.Send($$$"""{"event":"dtmf","streamSid":"{{{SmokeTwilioPeer.StreamSid}}}","sequenceNumber":"7","dtmf":{"track":"inbound_track","digit":"5"}}""");
        Require(next.GetAwaiter().GetResult() && digits.Current.Digit == DtmfDigit.Five && digits.Current.Source == DtmfSource.Carrier, "The Twilio DTMF digit did not arrive as a carrier digit.");
        digits.DisposeAsync().AsTask().GetAwaiter().GetResult();

        // Outbound: frames go out as 160-byte media messages, a flush completes on the mark echo,
        // and a clear reaches Twilio.
        var frame = new AudioFrame { Data = new byte[320], Format = call.Audio.Outbound!.PreferredFormat!.Value, SamplesPerChannel = 160 };
        for (int i = 0; i < 5; i++)
        {
            call.Audio.Outbound.WriteAsync(frame, timeout.Token).AsTask().GetAwaiter().GetResult();
        }

        call.Audio.Outbound.FlushAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        Require(twilio.MediaMessages == 5 && twilio.PayloadBytes == 800 && twilio.MarksEchoed >= 1 && call.CarrierStatistics.MarksAcknowledged >= 1, "The outbound frames or the flush mark did not reach Twilio.");
        call.Audio.ClearAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        SmokeWaitUntil(() => twilio.Clears == 1, timeout.Token, "The clear did not reach Twilio.");

        // DTMF to the caller: Twilio's media stream has no digit message, so the digits go out as dual tones in
        // the outbound audio, which a detector reads back from the mu-law Twilio received.
        Require(call.Dtmf.CanSend, "The carrier call cannot send DTMF tones.");
        int mediaBeforeDigits = twilio.MediaMessages;
        call.Dtmf.SendAsync("123", null, timeout.Token).AsTask().GetAwaiter().GetResult();
        SmokeWaitUntil(() => twilio.MediaMessages >= mediaBeforeDigits + 22, timeout.Token, "The DTMF tones did not reach Twilio.");
        short[] toneAudio = twilio.ReceivedAudio()[(mediaBeforeDigits * 160)..];
        List<DtmfEvent> toneDigits = SmokeDetectDtmf(toneAudio, 8000);
        Require(
            string.Concat(toneDigits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit))) == "123" && toneDigits.All(dtmf => dtmf.Source == DtmfSource.InBand),
            $"The carrier's DTMF tones decoded as '{string.Concat(toneDigits.Select(dtmf => DtmfDigits.ToChar(dtmf.Digit)))}', not '123'.");

        // Twilio's stop ends the call as a remote hang-up, with no REST request.
        twilio.Send($$$"""{"event":"stop","sequenceNumber":"8","streamSid":"{{{SmokeTwilioPeer.StreamSid}}}","stop":{"accountSid":"{{{accountSid}}}","callSid":"{{{callSid}}}"}}""");
        call.WaitForEndAsync().WaitAsync(timeout.Token).GetAwaiter().GetResult();
        media.WaitAsync(timeout.Token).GetAwaiter().GetResult();
        Require(call.End == CallEnd.RemoteHungUp, $"Twilio's stop ended the call as {call.End}, not as a remote hang-up.");
        Require(api.Requests.Count == 0, "Twilio's stop led to a REST request.");
        SmokeWaitUntil(() => host.ActiveCalls == 0, timeout.Token, "The host kept the call Twilio's stop ended.");     // the host hears the end after the call reports it
    }
    finally
    {
        endpoint.DisposeAsync().AsTask().GetAwaiter().GetResult();
        host.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    // REST hang-up: Basic auth, the call's URL, and Status=completed, against a fake handler.
    Require(carrier.HangUpAsync(callSid, timeout.Token).AsTask().GetAwaiter().GetResult(), "The REST hang-up did not succeed.");
    SmokeTwilioRequest hangUp = api.Requests.Single();
    string expectedAuth = "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(accountSid + ":" + authToken));
    Require(hangUp.Method == "POST" && hangUp.Url == $"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Calls/{callSid}.json" &&
        hangUp.Authorization == expectedAuth && hangUp.Body == "Status=completed", "The REST hang-up request is wrong.");

    SmokeBridge();
}

static void SmokeBridge()
{
    // An 8 kHz mono leg (a phone) and a 48 kHz stereo leg (a browser), bridged both ways.
    AudioFormat phoneFormat = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
    AudioFormat browserFormat = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 };
    var phone = new SmokeBridgeLeg("smoke-phone", phoneFormat);
    var browser = new SmokeBridgeLeg("smoke-browser", browserFormat);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    phone.Connect();
    browser.Connect();
    AudioBridge bridge = AudioBridge.Start(phone, browser);
    try
    {
        // One second of 1 kHz from the phone and 440 Hz from the browser, in 20 ms frames.
        for (int frame = 0; frame < 50; frame++)
        {
            short[] narrow = new short[160];
            for (int i = 0; i < narrow.Length; i++)
            {
                narrow[i] = (short)Math.Round(10000 * Math.Sin(2 * Math.PI * 1000 * ((frame * 160) + i) / 8000));
            }

            short[] wide = new short[960 * 2];
            for (int i = 0; i < 960; i++)
            {
                wide[2 * i] = wide[(2 * i) + 1] = (short)Math.Round(10000 * Math.Sin(2 * Math.PI * 440 * ((frame * 960) + i) / 48000));
            }

            phone.Receive(narrow, 160);
            browser.Receive(wide, 960);
            Thread.Sleep(2);
        }

        SmokeWaitUntil(() => browser.Sent.SampleCount >= 48000 * 2 * 9 / 10 && phone.Sent.SampleCount >= 8000 * 9 / 10, timeout.Token, "The bridge did not forward a second of audio each way.");
        Require(browser.Sent.AllFormats(browserFormat) && phone.Sent.AllFormats(phoneFormat), "The bridge wrote a frame in the wrong format.");
        short[] toBrowser = browser.Sent.Samples();
        short[] left = new short[toBrowser.Length / 2];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = toBrowser[2 * i];
            Require(toBrowser[2 * i] == toBrowser[(2 * i) + 1], "The bridge did not copy the phone's mono audio into both browser channels.");
        }

        double sentRms = 10000 / Math.Sqrt(2);
        double toBrowserGain = 20 * Math.Log10(SmokeRms(left.AsSpan(4800, 28800)) / sentRms);
        double toPhoneGain = 20 * Math.Log10(SmokeRms(phone.Sent.Samples().AsSpan(800, 4800)) / sentRms);
        Require(Math.Abs(toBrowserGain) <= 1 && Math.Abs(toPhoneGain) <= 1, $"The bridge changed the level by {toBrowserGain:F2} dB to the browser and {toPhoneGain:F2} dB to the phone.");

        phone.HangUpAsync(CallEnd.RemoteHungUp).AsTask().GetAwaiter().GetResult();
        bridge.Completion.WaitAsync(timeout.Token).GetAwaiter().GetResult();
        Require(ReferenceEquals(bridge.EndedBy, phone) && browser.End == CallEnd.HungUp, "The phone hanging up did not hang up the browser leg.");
    }
    finally
    {
        bridge.DisposeAsync().AsTask().GetAwaiter().GetResult();
        phone.DisposeAsync().AsTask().GetAwaiter().GetResult();
        browser.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static (WebSocket Server, WebSocket Client) SmokeWebSocketPair()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    try
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        TcpClient accepted = listener.AcceptTcpClient();
        WebSocket server = WebSocket.CreateFromStream(accepted.GetStream(), new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
        WebSocket peer = WebSocket.CreateFromStream(client.GetStream(), new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.Zero });
        return (server, peer);
    }
    finally
    {
        listener.Stop();
    }
}

static void SmokeWaitUntil(Func<bool> condition, CancellationToken cancellationToken, string message)
{
    while (!condition())
    {
        Require(!cancellationToken.IsCancellationRequested, message);
        Thread.Sleep(5);
    }
}

static WebRtcPeerConnectionOptions SmokeDescriptionPeerOptions() => SmokePeerConnectionOptions() with
{
    Codecs = new RtpCodecCapabilities
    {
        Audio =
        [
            new RtpCodecCapability
            {
                Kind = RtpMediaKind.Audio,
                MimeType = "audio/opus",
                ClockRate = 48000,
                Channels = 2,
                PayloadType = 111,
                SdpFmtpLine = "minptime=10;useinbandfec=1",
                RtcpFeedback = [new RtpRtcpFeedback("transport-cc")]
            },
            new RtpCodecCapability { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0 }
        ]
    }
};

/// <summary>The answer a peer connection writes to a remote offer: what a local peer would send back.</summary>
static WebRtcSessionDescription SmokeAnswerTo(string offerSdp)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    WebRtcPeerConnection answering = WebRtcPeerConnection.Create(SmokeDescriptionPeerOptions());
    try
    {
        WebRtcRemoteOfferResult remote = answering.SetRemoteOfferAsync(offerSdp, timeout.Token).GetAwaiter().GetResult();
        Require(remote.Status == WebRtcSessionStatus.Success, "The remote offer was refused.");
        foreach (WebRtcTransceiver added in remote.Added)
        {
            added.Direction = SdpMediaDirection.SendRecv;
        }

        return answering.CreateAnswerAsync(timeout.Token).GetAwaiter().GetResult();
    }
    finally
    {
        answering.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

static void WriteRtpPacket(Span<byte> packet, ushort sequenceNumber, uint ssrc)
{
    packet.Clear();
    packet[0] = 0x80;
    packet[1] = 0x60;
    packet[2] = (byte)(sequenceNumber >> 8);
    packet[3] = (byte)sequenceNumber;
    packet[4] = 0x01;
    packet[5] = 0x02;
    packet[6] = 0x03;
    packet[7] = 0x04;
    packet[8] = (byte)(ssrc >> 24);
    packet[9] = (byte)(ssrc >> 16);
    packet[10] = (byte)(ssrc >> 8);
    packet[11] = (byte)ssrc;

    for (int i = 12; i < 24; i++)
    {
        packet[i] = (byte)i;
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

internal sealed class FixedKeyExporter : IKeyExporter
{
    public bool TryExport(string label, ReadOnlySpan<byte> context, Span<byte> destination)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] = (byte)(i + 1);
        }

        return label == "EXTRACTOR-dtls_srtp" && context.IsEmpty;
    }
}

internal sealed class SmokeNoOpPacketProtector : IPacketProtector
{
    public int MaximumExpansionBytes => 0;

    public PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = inputLength;
        return PacketProtectionStatus.Success;
    }

    public PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = inputLength;
        return PacketProtectionStatus.Success;
    }
}

/// <summary>Counts decoded frames that carry a tone rather than silence (RMS above 1000).</summary>
internal sealed class SmokeLevelSink : IAudioFrameViewSink
{
    private int loudFrames;

    public int LoudFrames => Volatile.Read(ref loudFrames);

    public void Reset() => Volatile.Write(ref loudFrames, 0);

    public bool TryWrite(in AudioFrameView frame)
    {
        ReadOnlySpan<byte> data = frame.Data;
        int stride = frame.Format.ChannelCount * 2;
        double sum = 0;
        for (int offset = 0; offset + 1 < data.Length; offset += stride)
        {
            short sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data[offset..]);
            sum += (double)sample * sample;
        }

        if (frame.SamplesPerChannel > 0 && Math.Sqrt(sum / frame.SamplesPerChannel) > 1000)
        {
            Interlocked.Increment(ref loudFrames);
        }

        return true;
    }
}

internal sealed class SmokeCountingViewSink : IAudioFrameViewSink
{
    public int LastSamples { get; private set; }

    public bool TryWrite(in AudioFrameView frame)
    {
        LastSamples = frame.SamplesPerChannel;
        return true;
    }
}

internal sealed class SmokeRealtimeDecoder(AudioFormat outputFormat) : IRealtimeAudioDecoder
{
    public AudioFormat OutputFormat { get; } = outputFormat;

    public AudioDecoderCapabilities Capabilities => AudioDecoderCapabilities.None;

    public int DecodeCount { get; private set; }

    public AudioCodecStatus Decode(in AudioDecodeInputView input, IAudioFrameViewSink sink)
    {
        DecodeCount++;
        Span<byte> pcm = stackalloc byte[320];
        return sink.TryWrite(new AudioFrameView(pcm, OutputFormat, 160))
            ? AudioCodecStatus.Success
            : AudioCodecStatus.SinkBackpressure;
    }
}

internal sealed class SmokeRealtimeEncoder(AudioFormat inputFormat, EncodedAudioFormat outputFormat) : IRealtimeAudioEncoder
{
    public AudioFormat InputFormat { get; } = inputFormat;

    public EncodedAudioFormat OutputFormat { get; } = outputFormat;

    public int EncodeCount { get; private set; }

    public AudioCodecStatus Encode(in AudioFrameView frame, IEncodedAudioFrameViewSink sink)
    {
        EncodeCount++;
        ReadOnlySpan<byte> payload = [0x7F, 0x80, 0x81];
        return sink.TryWrite(new EncodedAudioFrameView(OutputFormat, payload, frame.Duration))
            ? AudioCodecStatus.Success
            : AudioCodecStatus.SinkBackpressure;
    }
}

internal sealed class SmokeFrameSink : IAudioFrameViewSink
{
    public int FrameCount { get; private set; }

    public bool TryWrite(in AudioFrameView frame)
    {
        FrameCount++;
        return frame.Format.SampleFormat == AudioSampleFormat.Pcm16 && frame.Data.Length > 0;
    }
}

internal sealed class InMemoryDatagramPath : IDatagramPath, IDisposable
{
    private readonly Queue<byte[]> receives = new();

    public List<byte[]> SentDatagrams { get; } = [];

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 50000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 50001);

    public PathState State => PathState.Ready;

    public void EnqueueReceive(ReadOnlyMemory<byte> datagram)
    {
        receives.Enqueue(datagram.ToArray());
    }

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<PathStateChange?>((PathStateChange?)null);
    }

    public ValueTask<DatagramReceiveResult> ReceiveAsync(
        Memory<byte> destination,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (receives.Count == 0)
        {
            return new ValueTask<DatagramReceiveResult>(new DatagramReceiveResult { HasDatagram = false });
        }

        byte[] datagram = receives.Dequeue();
        datagram.CopyTo(destination);
        return new ValueTask<DatagramReceiveResult>(new DatagramReceiveResult
        {
            HasDatagram = true,
            BytesWritten = datagram.Length,
            LocalEndPoint = LocalEndPoint,
            RemoteEndPoint = RemoteEndPoint,
            ReceivedAt = DateTimeOffset.UtcNow,
            Hint = DatagramProtocolHint.SrtpOrSrtcp
        });
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SentDatagrams.Add(payload.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void Dispose()
    {
    }
}

internal sealed class SmokeInMemoryDatagramPath : IDatagramPath
{
    private readonly System.Threading.Channels.Channel<byte[]> inbound = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
    private SmokeInMemoryDatagramPath? peer;

    public static (IDatagramPath Left, IDatagramPath Right) CreatePair()
    {
        var left = new SmokeInMemoryDatagramPath { LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 1), RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 2) };
        var right = new SmokeInMemoryDatagramPath { LocalEndPoint = new IPEndPoint(IPAddress.Loopback, 2), RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
        left.peer = right;
        right.peer = left;
        return (left, right);
    }

    public IPEndPoint LocalEndPoint { get; private init; } = null!;

    public IPEndPoint RemoteEndPoint { get; private init; } = null!;

    public PathState State => PathState.Ready;

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => new((PathStateChange?)null);

    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        byte[] datagram = await inbound.Reader.ReadAsync(cancellationToken);
        datagram.CopyTo(destination);
        return new DatagramReceiveResult
        {
            HasDatagram = true,
            BytesWritten = datagram.Length,
            LocalEndPoint = LocalEndPoint,
            RemoteEndPoint = RemoteEndPoint,
            ReceivedAt = DateTimeOffset.UtcNow,
            Hint = DatagramProtocolClassifier.Classify(datagram)
        };
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        peer!.inbound.Writer.TryWrite(payload.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Twilio's side of a media socket: sends what the test scripts, counts media and clears, and echoes marks at once.</summary>
internal sealed class SmokeTwilioPeer : IDisposable
{
    public const string StreamSid = "MZ0123456789abcdef0123456789abcdef";

    private readonly WebSocket socket;
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly Task receiving;
    private int mediaMessages;
    private int payloadBytes;
    private int marksEchoed;
    private int clears;
    private readonly List<byte> received = [];

    public SmokeTwilioPeer(WebSocket socket)
    {
        this.socket = socket;
        receiving = Task.Run(ReceiveAsync);
    }

    public int MediaMessages => Volatile.Read(ref mediaMessages);

    public int PayloadBytes => Volatile.Read(ref payloadBytes);

    public int MarksEchoed => Volatile.Read(ref marksEchoed);

    public int Clears => Volatile.Read(ref clears);

    /// <summary>Gets the mu-law bytes of every media message so far, decoded to 16-bit PCM.</summary>
    public short[] ReceivedAudio()
    {
        lock (received)
        {
            return [.. received.Select(sample => HPD.Audio.Codecs.G711.G711Codec.DecodeSample(sample, AudioEncoding.Pcmu))];
        }
    }

    public void Send(string json)
    {
        sendGate.Wait();
        try
        {
            socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            sendGate.Release();
        }
    }

    public void Dispose()
    {
        socket.Abort();
        try
        {
            receiving.GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
        }

        socket.Dispose();
        sendGate.Dispose();
    }

    private async Task ReceiveAsync()
    {
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            int length = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None);
                length += result.Count;
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return;
            }

            using var message = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, length));
            System.Text.Json.JsonElement root = message.RootElement;
            Require(root.GetProperty("streamSid").GetString() == StreamSid, "A message to Twilio named another stream.");
            switch (root.GetProperty("event").GetString())
            {
                case "media":
                    byte[] mulaw = root.GetProperty("media").GetProperty("payload").GetBytesFromBase64();
                    lock (received)
                    {
                        received.AddRange(mulaw);
                    }

                    Interlocked.Add(ref payloadBytes, mulaw.Length);
                    Interlocked.Increment(ref mediaMessages);
                    break;
                case "mark":
                    string name = root.GetProperty("mark").GetProperty("name").GetString()!;
                    Send($$$"""{"event":"mark","sequenceNumber":"9","streamSid":"{{{StreamSid}}}","mark":{"name":"{{{name}}}"}}""");
                    Interlocked.Increment(ref marksEchoed);
                    break;
                case "clear":
                    Interlocked.Increment(ref clears);
                    break;
                default:
                    throw new InvalidOperationException("Twilio got a message it does not accept.");
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}

internal sealed record SmokeTwilioRequest(string Method, string Url, string? Authorization, string Body);

/// <summary>Twilio's REST API: records each request and answers 200 with a completed call.</summary>
internal sealed class SmokeTwilioApi : HttpMessageHandler
{
    private readonly List<SmokeTwilioRequest> requests = [];

    public IReadOnlyList<SmokeTwilioRequest> Requests
    {
        get
        {
            lock (requests)
            {
                return [.. requests];
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (requests)
        {
            requests.Add(new SmokeTwilioRequest(request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"sid":"CA0123456789abcdef0123456789abcdef","status":"completed"}""", System.Text.Encoding.UTF8, "application/json")
        };
    }
}

/// <summary>A call leg the smoke drives: audio written into its inbound side, and what it sends recorded.</summary>
internal sealed class SmokeBridgeLeg : Call
{
    private readonly CallAudioRoute voice;
    private readonly AudioFormat format;

    public SmokeBridgeLeg(string id, AudioFormat format)
        : base(id, CallDirection.Inbound, new CallIdentity("smoke"), new SmokeBridgeLegOptions { Audio = new CallAudioOptions { InboundFrameCapacity = 200 } })
    {
        voice = SupportAudio(Audio);
        this.format = format;
        Sent = new SmokeRecordingSink(format);
        voice.CreateEndpoints(format, canReceive: true, canSend: true);
    }

    public SmokeRecordingSink Sent { get; }

    public override CallStatistics Statistics => default;

    public void Connect()
    {
        voice.AttachOutbound(Sent);
        voice.OpenOutbound();
        SetConnected();
    }

    public void Receive(short[] interleaved, int samplesPerChannel) =>
        voice.InboundSink!.TryWrite(new AudioFrameView(System.Runtime.InteropServices.MemoryMarshal.AsBytes(interleaved.AsSpan()), format, samplesPerChannel));

    protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

    private sealed record SmokeBridgeLegOptions : CallOptions;
}

/// <summary>A clearable sink that copies every frame it is given.</summary>
internal sealed class SmokeRecordingSink(AudioFormat format) : IClearableAudioSink
{
    private readonly List<short> samples = [];
    private bool formatsMatch = true;

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => AudioSinkState.Open;

    public TimeSpan QueuedDuration => TimeSpan.Zero;

    public int SampleCount
    {
        get
        {
            lock (samples)
            {
                return samples.Count;
            }
        }
    }

    public short[] Samples()
    {
        lock (samples)
        {
            return [.. samples];
        }
    }

    public bool AllFormats(AudioFormat expected)
    {
        lock (samples)
        {
            return formatsMatch && expected.Equals(format);
        }
    }

    public bool TryWrite(in AudioFrame frame)
    {
        lock (samples)
        {
            formatsMatch &= frame.Format.Equals(format);
            samples.AddRange(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(frame.Data.Span));
        }

        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        TryWrite(frame);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class SmokeSrtpProvider : IWebRtcPacketProtectorFactoryProvider
{
    public IPacketProtectorFactory Create(SrtpProtectionMaterial material, int replayWindowSize) =>
        new SrtpPacketProtectorFactoryBuilder().Create(material, new SrtpPacketProtectionOptions());
}

file sealed class SmokePipelineSink : IOwnedVideoFrameSink
{
    public SemaphoreSlim Arrived { get; } = new(0);

    public int Width { get; private set; }

    public int Height { get; private set; }

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        Width = frame.Frame.Format.Width;
        Height = frame.Frame.Format.Height;
        Arrived.Release();
        return true;
    }
}
