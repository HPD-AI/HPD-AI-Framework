#nullable enable

using System.Xml.Linq;

namespace HPD.Media.Architecture.Tests;

public sealed class RealtimeMediaDependencyDagTests
{
    [Fact]
    public void SourceProjects_KeepExpectedDirectProjectReferences()
    {
        Dictionary<string, ProjectInfo> projects = LoadProjects();
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["HPD.Buffers"] = [],
            ["HPD.Audio.Primitives"] = ["HPD.Buffers"],
            ["HPD.Calls"] = ["HPD.Audio.Primitives", "HPD.Audio.Resampling", "HPD.Video.Primitives"],
            ["HPD.Calls.Bridging"] = ["HPD.Calls", "HPD.Audio.Primitives", "HPD.Audio.Resampling", "HPD.Video.Primitives"],
            ["HPD.Audio.Codecs"] = ["HPD.Audio.Primitives", "HPD.Buffers"],
            ["HPD.Audio.Codecs.G711"] = ["HPD.Audio.Codecs", "HPD.Audio.Primitives", "HPD.Media.Diagnostics"],
            ["HPD.Audio.Codecs.Opus"] = ["HPD.Audio.Codecs", "HPD.Audio.Primitives"],
            ["HPD.Audio.Resampling"] = ["HPD.Audio.Primitives"],
            ["HPD.Calls.Carriers"] = ["HPD.Calls", "HPD.Audio.Codecs", "HPD.Audio.Codecs.G711", "HPD.Audio.Primitives", "HPD.Audio.Resampling"],
            ["HPD.Calls.Carriers.Twilio"] = ["HPD.Calls.Carriers"],
            // The audio pipeline: decoders, jitter buffer, DTMF and send scheduling on the senders and receivers of an RTP transport.
            ["HPD.Audio.Rtp"] = ["HPD.Calls", "HPD.Audio.Codecs", "HPD.Audio.Codecs.G711", "HPD.Audio.Primitives", "HPD.Audio.Resampling", "HPD.Media.Rtcp", "HPD.Media.Rtp.Audio", "HPD.Media.Rtp.Audio.Sdp", "HPD.Media.RtpTransport", "HPD.Media.Sdp"],
            // The RTP call: the base of every call whose audio runs on an audio pipeline (SIP, WebRTC and LiveKit calls).
            ["HPD.Calls.Rtp"] = ["HPD.Calls", "HPD.Audio.Codecs", "HPD.Audio.Codecs.G711", "HPD.Audio.Primitives", "HPD.Audio.Resampling", "HPD.Audio.Rtp", "HPD.Media.Rtp", "HPD.Media.Rtp.Audio", "HPD.Media.RtpTransport", "HPD.Media.Sdp", "HPD.Media.Transport", "HPD.Video.Codecs", "HPD.Video.Pipeline", "HPD.Video.Primitives"],
            ["HPD.Calls.Sip"] = ["HPD.Calls", "HPD.Audio.Primitives", "HPD.Audio.Rtp", "HPD.Calls.Rtp", "HPD.Media.Rtp.Audio", "HPD.Media.RtpTransport", "HPD.Media.Sdes", "HPD.Media.Sdp", "HPD.Media.Sip", "HPD.Media.Srtp", "HPD.Media.Transport"],
            // LiveKit calls: rooms and calls on the room client, audio and video pipelines on its transceivers; codecs and DTLS come through options.
            ["HPD.Calls.LiveKit"] = ["HPD.Calls", "HPD.Audio.Codecs", "HPD.Audio.Primitives", "HPD.Audio.Rtp", "HPD.Calls.Rtp", "HPD.Media.LiveKit", "HPD.Media.Rtp.Audio", "HPD.Media.Rtp.Audio.Sdp", "HPD.Media.RtpTransport", "HPD.Media.Sdp", "HPD.Media.Srtp", "HPD.Media.Transport", "HPD.Media.WebRTC", "HPD.Media.Rtp.Video.Sdp", "HPD.Video.Codecs", "HPD.Video.Pipeline"],
            // Detectors: voice activity reads frames through the primitives and the resampler; the end-of-turn contract stands
            // alone; each model package adds ONNX Runtime on top of its base package only.
            ["HPD.Audio.VoiceActivity"] = ["HPD.Audio.Primitives", "HPD.Audio.Resampling"],
            ["HPD.Audio.VoiceActivity.Silero"] = ["HPD.Audio.VoiceActivity"],
            ["HPD.Audio.TurnDetection"] = [],
            ["HPD.Audio.TurnDetection.SmartTurn"] = ["HPD.Audio.TurnDetection"],
            ["HPD.Calls.WebRTC"] = ["HPD.Calls", "HPD.Audio.Primitives", "HPD.Audio.Rtp", "HPD.Calls.Rtp", "HPD.Media.Rtp.Audio", "HPD.Media.RtpTransport", "HPD.Media.Sctp", "HPD.Media.Sdp", "HPD.Media.Srtp", "HPD.Media.Transport", "HPD.Media.WebRTC", "HPD.Media.Rtp.Video.Sdp", "HPD.Video.Codecs", "HPD.Video.Pipeline"],
            ["HPD.RealtimeMedia"] = ["HPD.Calls.Bridging", "HPD.Calls.Carriers", "HPD.Calls.Carriers.Twilio", "HPD.Audio.Codecs.Opus", "HPD.Audio.Codecs.Opus.Native", "HPD.Calls.LiveKit", "HPD.Calls.Sip", "HPD.Calls.WebRTC", "HPD.Media.Dtls.BouncyCastle", "HPD.Video.Codecs.Vpx", "HPD.Video.Codecs.Vpx.Native"],
            ["HPD.Audio.Codecs.Opus.Native"] = [],
            ["HPD.RealtimeMedia.Hosting"] = ["HPD.Calls", "HPD.Calls.LiveKit", "HPD.Calls.Sip", "HPD.RealtimeMedia"],
            ["HPD.RealtimeMedia.AspNetCore"] = ["HPD.Calls", "HPD.Calls.Carriers", "HPD.Calls.Sip", "HPD.Calls.WebRTC", "HPD.RealtimeMedia", "HPD.RealtimeMedia.Hosting"],
            ["HPD.Media.Transport"] = ["HPD.Buffers"],
            ["HPD.Media.Rtp"] = ["HPD.Buffers", "HPD.Media.Diagnostics"],
            ["HPD.Media.Rtp.Audio"] = ["HPD.Audio.Codecs", "HPD.Media.Rtp"],
            ["HPD.Media.Rtp.Audio.Sdp"] = ["HPD.Audio.Codecs", "HPD.Media.Rtp.Audio", "HPD.Media.Sdp"],
            ["HPD.Media.Rtp.Repair"] = ["HPD.Media.Rtcp.Feedback", "HPD.Media.Rtp"],
            ["HPD.Media.Rtcp"] = ["HPD.Media.Diagnostics", "HPD.Media.Rtp"],
            ["HPD.Media.Rtcp.Feedback"] = ["HPD.Media.Rtcp", "HPD.Media.Rtp"],
            ["HPD.Media.Rtcp.Twcc"] = ["HPD.Media.Rtcp", "HPD.Media.Rtp"],
            ["HPD.Media.Sdp"] = [],
            ["HPD.Media.Sdes"] = ["HPD.Media.Sdp", "HPD.Media.Transport"],
            ["HPD.Media.Srtp"] = ["HPD.Media.Diagnostics", "HPD.Media.Transport"],
            // The media-neutral RTP transport: senders, receivers, pacer, RTCP, keying and latching over one datagram path. Negotiated
            // parameters arrive as typed values and keys as packet protector factories, so it references no SDP, WebRTC or audio project.
            ["HPD.Media.RtpTransport"] = ["HPD.Buffers", "HPD.Media.Congestion", "HPD.Media.Diagnostics", "HPD.Media.Rtcp", "HPD.Media.Rtcp.Feedback", "HPD.Media.Rtcp.Twcc", "HPD.Media.Rtp", "HPD.Media.Rtp.Repair", "HPD.Media.Srtp", "HPD.Media.Transport"],
            // The bundled peer connection runs its media on one RTP transport (senders, receivers, NACK, RTCP) and its data channels
            // on the SCTP association.
            ["HPD.Media.WebRTC"] = ["HPD.Media.RtpTransport", "HPD.Media.Sctp", "HPD.Media.Sdp", "HPD.Media.Stun", "HPD.Media.Transport"],
            // SCTP over DTLS application data: it knows only the secure transport contract.
            ["HPD.Media.Sctp"] = ["HPD.Media.Transport"],
            // The LiveKit room client: the signal connection and room engine drive the bundled peer connection; no audio types.
            ["HPD.Media.LiveKit"] = ["HPD.Media.RtpTransport", "HPD.Media.Sdp", "HPD.Media.Transport", "HPD.Media.WebRTC"],
            ["HPD.Media.Stun"] = [],
            ["HPD.Media.Sip"] = ["HPD.Buffers", "HPD.Media.Diagnostics", "HPD.Media.Stun"],
            ["HPD.Media.Dtls.BouncyCastle"] = ["HPD.Media.Transport"],
            // Congestion control: the delay and loss estimates, probes, the allocator and the RFC 8083 circuit breaker are pure
            // computation over time-stamped events, so the package reaches no RTP, RTCP, SDP, transport or audio project.
            ["HPD.Media.Congestion"] = ["HPD.Media.Diagnostics"],
            ["HPD.Media.Diagnostics"] = ["HPD.Events"],
            // Video (V-S3): frames and pools on the buffers; codec contracts on the frames; each backend on the contracts. The native
            // package carries only libraries, which the backend finds by path.
            ["HPD.Video.Primitives"] = ["HPD.Buffers"],
            ["HPD.Video.Codecs"] = ["HPD.Video.Primitives", "HPD.Buffers"],
            ["HPD.Video.Codecs.Vpx"] = ["HPD.Video.Codecs", "HPD.Video.Primitives"],
            ["HPD.Video.Codecs.Vpx.Native"] = [],
            ["HPD.Video.Codecs.OpenH264"] = ["HPD.Video.Codecs", "HPD.Video.Primitives"],
            // The video payload formats and their SDP rules. The rules need only the codec types, not the packetisers.
            ["HPD.Media.Rtp.Video"] = ["HPD.Video.Codecs", "HPD.Media.Rtp"],
            ["HPD.Media.Rtp.Video.Sdp"] = ["HPD.Video.Codecs", "HPD.Media.Sdp"],
            // The video pipeline (V-S4): payload formats, their SDP rules and the RTP transport, over the codec contracts alone.
            ["HPD.Video.Pipeline"] = ["HPD.Video.Codecs", "HPD.Video.Primitives", "HPD.Media.Rtp", "HPD.Media.Rtp.Video", "HPD.Media.Rtp.Video.Sdp", "HPD.Media.RtpTransport", "HPD.Buffers"]
        };

        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), projects.Keys.Order(StringComparer.Ordinal));
        foreach ((string projectName, string[] expectedReferences) in expected)
        {
            Assert.True(projects.TryGetValue(projectName, out ProjectInfo? project), $"Missing project {projectName}.");
            Assert.Equal(
                expectedReferences.Order(StringComparer.Ordinal),
                project.DirectReferences.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void SourceProjects_DoNotCreateForbiddenTransitiveDependencies()
    {
        Dictionary<string, ProjectInfo> projects = LoadProjects();

        AssertNoTransitiveReference(projects, "HPD.Buffers", IsRealtimeMediaProject);
        AssertNoTransitiveReference(projects, "HPD.Audio.Primitives", name => name.StartsWith("HPD.Media.", StringComparison.Ordinal));
        AssertNoTransitiveReference(projects, "HPD.Audio.Primitives", name => name.StartsWith("HPD.Audio.Codecs", StringComparison.Ordinal));
        AssertNoTransitiveReference(projects, "HPD.Media.Rtp", name => name is "HPD.Media.Rtcp" or "HPD.Media.Srtp" or "HPD.Media.WebRTC" or "HPD.Audio.Codecs");
        AssertNoTransitiveReference(projects, "HPD.Media.Rtcp", name => name is "HPD.Media.Rtcp.Feedback" or "HPD.Media.Rtcp.Twcc" or "HPD.Media.Rtp.Repair" or "HPD.Media.WebRTC" or "HPD.Media.Srtp" or "HPD.Audio.Codecs");
        // The generic SDP negotiator stands alone: it reaches no project at all, so no HPD.Media.Rtp* project (design section 9).
        AssertNoTransitiveReference(projects, "HPD.Media.Sdp", _ => true);
        // SDES keys travel in SDP and become transport-level SRTP material; the package never reaches the SRTP engine.
        AssertNoTransitiveReference(projects, "HPD.Media.Sdes", name => name is "HPD.Media.Srtp" or "HPD.Media.WebRTC" || IsAudioVideoOrCallProject(name));
        AssertNoTransitiveReference(projects, "HPD.Media.Srtp", name => name is "HPD.Media.WebRTC" or "HPD.Media.Sdp" or "HPD.Media.Rtp" || IsAudioVideoOrCallProject(name));
        AssertNoTransitiveReference(projects, "HPD.Media.WebRTC", name => name is "HPD.Audio.Codecs.Opus" or "HPD.Media.Rtp.Audio" or "HPD.Events");
        // The peer connection may reach the RTP transport (design section 9) but no audio, video or call project: codecs come
        // through its options as capabilities.
        AssertNoTransitiveReference(projects, "HPD.Media.WebRTC", IsAudioVideoOrCallProject);
        // The RTP transport reaches no SDP, WebRTC, audio, video, call, Opus, DTLS or SCTP project (design section 9).
        AssertNoTransitiveReference(projects, "HPD.Media.RtpTransport", name =>
            name is "HPD.Media.Sdp" or "HPD.Media.WebRTC" or "HPD.Media.Sctp" ||
            IsAudioVideoOrCallProject(name) ||
            name.Contains("Opus", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Media.Dtls.", StringComparison.Ordinal));
        // Congestion control reaches only the diagnostics: no RTP, RTCP, SDP, WebRTC, transport, audio, call, Opus or DTLS project
        // (design section 9).
        AssertNoTransitiveReference(projects, "HPD.Media.Congestion", name => name is not ("HPD.Media.Diagnostics" or "HPD.Events"));
        AssertNoTransitiveReference(projects, "HPD.Media.Congestion", name =>
            name.StartsWith("HPD.Media.Rtp", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Media.Rtcp", StringComparison.Ordinal) ||
            name is "HPD.Media.Sdp" or "HPD.Media.WebRTC" or "HPD.Media.Transport" ||
            IsAudioVideoOrCallProject(name) ||
            name.Contains("Opus", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Media.Dtls.", StringComparison.Ordinal));
        // The STUN codec is shared by WebRTC and SIP and stands alone.
        AssertNoTransitiveReference(projects, "HPD.Media.Stun", name => name != "HPD.Buffers");
        // The SIP core knows nothing above signaling: no audio, video, SDP, RTP/RTCP, SRTP, media transport, or WebRTC.
        AssertNoTransitiveReference(projects, "HPD.Media.Sip", name =>
            IsAudioVideoOrCallProject(name) ||
            name.StartsWith("HPD.Media.Rtp", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Media.Rtcp", StringComparison.Ordinal) ||
            name is "HPD.Media.Sdp" or "HPD.Media.Sdes" or "HPD.Media.Srtp" or "HPD.Media.Transport" or "HPD.Media.WebRTC" or "HPD.Media.Dtls.BouncyCastle");
        AssertNoTransitiveReference(projects, "HPD.Audio.Codecs.Opus", name => name.StartsWith("HPD.Media.", StringComparison.Ordinal));
        AssertNoTransitiveReference(projects, "HPD.Audio.Resampling", name => name is not ("HPD.Audio.Primitives" or "HPD.Buffers"));
        // The call model knows no media project, no codec and no transport (design section 9, replacing the old Audio.Calls rule).
        // Of video it knows the frames only (V-S5 design section 2.5).
        AssertNoTransitiveReference(projects, "HPD.Calls", name =>
            name.StartsWith("HPD.Media.", StringComparison.Ordinal) || name.StartsWith("HPD.Audio.Codecs", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Video.", StringComparison.Ordinal) && name != "HPD.Video.Primitives");
        AssertNoTransitiveReference(projects, "HPD.Calls.Carriers", name => (name.StartsWith("HPD.Media.", StringComparison.Ordinal) && name != "HPD.Media.Diagnostics") || name.StartsWith("HPD.Audio.Codecs.Opus", StringComparison.Ordinal) || name.StartsWith("HPD.Calls.Carriers.", StringComparison.Ordinal) || name is "HPD.Audio.Rtp" or "HPD.Calls.Rtp" or "HPD.Calls.WebRTC" or "HPD.Calls.Bridging");
        HashSet<string> carrierClosure = [.. GetTransitiveRealtimeReferences(projects, "HPD.Calls.Carriers"), "HPD.Calls.Carriers"];
        foreach (string provider in projects.Keys.Where(name => name.StartsWith("HPD.Calls.Carriers.", StringComparison.Ordinal)))
        {
            // A carrier provider package builds only on the carrier-neutral core.
            AssertNoTransitiveReference(projects, provider, name => !carrierClosure.Contains(name));
        }

        AssertNoTransitiveReference(projects, "HPD.Calls.Bridging", name => name.StartsWith("HPD.Media.", StringComparison.Ordinal) || name.StartsWith("HPD.Audio.Codecs", StringComparison.Ordinal) || name.StartsWith("HPD.Calls.Carriers", StringComparison.Ordinal) || name is "HPD.Audio.Rtp" or "HPD.Calls.Rtp" or "HPD.Calls.WebRTC");
        AssertNoTransitiveReference(projects, "HPD.Audio.Rtp", name => name is "HPD.Media.WebRTC" or "HPD.Media.Dtls.BouncyCastle" or "HPD.Audio.Codecs.Opus" or "HPD.Media.Sctp" || name.StartsWith("HPD.Calls.", StringComparison.Ordinal));
        // The RTP call stands on the audio pipeline and the transport: no WebRTC, SIP, LiveKit, carrier, Opus or DTLS project.
        AssertNoTransitiveReference(projects, "HPD.Calls.Rtp", name =>
            name is "HPD.Media.WebRTC" or "HPD.Media.Dtls.BouncyCastle" or "HPD.Audio.Codecs.Opus" or "HPD.Media.Sip" or "HPD.Media.LiveKit" or "HPD.Media.Sctp" ||
            name.StartsWith("HPD.Calls.", StringComparison.Ordinal) && name != "HPD.Calls.Rtp" ||
            name.StartsWith("HPD.RealtimeMedia", StringComparison.Ordinal));
        AssertNoTransitiveReference(projects, "HPD.Calls.Sip", name => name is "HPD.Media.WebRTC" or "HPD.Media.Dtls.BouncyCastle" or "HPD.Audio.Codecs.Opus" or "HPD.Calls.WebRTC" || name.StartsWith("HPD.Calls.Carriers", StringComparison.Ordinal));
        AssertNoTransitiveReference(projects, "HPD.Calls.WebRTC", name => name is "HPD.Audio.Codecs.Opus" or "HPD.Events");
        AssertNoTransitiveReference(projects, "HPD.Calls.WebRTC", name => name is "HPD.Media.Dtls.BouncyCastle");
        AssertNoTransitiveReference(projects, "HPD.Media.Dtls.BouncyCastle", name => name != "HPD.Media.Transport" && name != "HPD.Buffers");
        // SCTP carries data channels only: no RTP, RTCP, SDP, SRTP, WebRTC, audio or video project, and no DTLS implementation.
        AssertNoTransitiveReference(projects, "HPD.Media.Sctp", name =>
            name.StartsWith("HPD.Media.Rtp", StringComparison.Ordinal) || name.StartsWith("HPD.Media.Rtcp", StringComparison.Ordinal) ||
            IsAudioVideoOrCallProject(name) ||
            name is "HPD.Media.Sdp" or "HPD.Media.Sdes" or "HPD.Media.Srtp" or "HPD.Media.WebRTC" or "HPD.Media.Dtls.BouncyCastle" or "HPD.Media.Stun");
        // Detectors know nothing of calls, codecs, transports or each other's models.
        AssertNoTransitiveReference(projects, "HPD.Audio.VoiceActivity", name => name is not ("HPD.Audio.Primitives" or "HPD.Audio.Resampling" or "HPD.Buffers"));
        AssertNoTransitiveReference(projects, "HPD.Audio.VoiceActivity.Silero", name => name is not ("HPD.Audio.VoiceActivity" or "HPD.Audio.Primitives" or "HPD.Audio.Resampling" or "HPD.Buffers"));
        AssertNoTransitiveReference(projects, "HPD.Audio.TurnDetection", _ => true);
        AssertNoTransitiveReference(projects, "HPD.Audio.TurnDetection.SmartTurn", name => name != "HPD.Audio.TurnDetection");
        // LiveKit protocol support has no audio or video types; codecs come from the layers above it.
        AssertNoTransitiveReference(projects, "HPD.Media.LiveKit", name => IsAudioVideoOrCallProject(name) || name.Contains("Opus", StringComparison.Ordinal));
        // DTLS comes through the peer connection's options, so the room client carries no TLS implementation. The SRTP engine is the
        // RTP transport's (its keying creates the protectors), so the room client reaches it through the transport.
        AssertNoTransitiveReference(projects, "HPD.Media.LiveKit", name => name is "HPD.Media.Dtls.BouncyCastle");
        // LiveKit calls get Opus and DTLS through their options, as WebRTC calls do, and need no web server: a LiveKit client is
        // outbound only, so it runs in a worker service.
        AssertNoTransitiveReference(projects, "HPD.Calls.LiveKit", name =>
            name.Contains("Opus", StringComparison.Ordinal) ||
            name is "HPD.Media.Dtls.BouncyCastle" or "HPD.RealtimeMedia" or "HPD.RealtimeMedia.Hosting" or "HPD.RealtimeMedia.AspNetCore" or "HPD.Calls.WebRTC" or "HPD.Calls.Sip");
    }

    [Fact]
    public void VideoProjects_DoNotCreateForbiddenTransitiveDependencies()
    {
        Dictionary<string, ProjectInfo> projects = LoadProjects();

        // Transport, negotiation and routes carry no video types (V-S3 design section 3.2). Several of them have no audio rule to
        // extend, so they are listed here; the listed projects must exist, so that a rename cannot empty the rule.
        string[] transportAndRoutes = projects.Keys.Where(IsTransportNegotiationOrRoute).ToArray();
        Assert.Contains("HPD.Media.Rtp", transportAndRoutes);
        Assert.Contains("HPD.Media.Rtcp.Twcc", transportAndRoutes);
        Assert.Contains("HPD.Media.Dtls.BouncyCastle", transportAndRoutes);
        foreach (string project in transportAndRoutes)
        {
            AssertNoTransitiveReference(projects, project, name => name.StartsWith("HPD.Video.", StringComparison.Ordinal));
        }

        // Only the umbrella, and what is built on it, brings a video codec backend or its native package (V-S5 design sections 2.5
        // and 4.1): every route takes codecs through their contracts.
        Assert.Contains("HPD.Video.Codecs.Vpx.Native", GetTransitiveRealtimeReferences(projects, "HPD.RealtimeMedia"));
        foreach (string project in projects.Keys.Where(name =>
                     !name.StartsWith("HPD.RealtimeMedia", StringComparison.Ordinal) && !name.StartsWith("HPD.Video.Codecs.", StringComparison.Ordinal)))
        {
            AssertNoTransitiveReference(projects, project, name => name.StartsWith("HPD.Video.Codecs.", StringComparison.Ordinal));
        }

        // A route that is not built on the RTP call carries frames at most; SIP is built on it, and names no video type.
        foreach (string project in projects.Keys.Where(name =>
                     name.StartsWith("HPD.Calls", StringComparison.Ordinal) && name != "HPD.Calls.Rtp" &&
                     !GetTransitiveRealtimeReferences(projects, name).Contains("HPD.Calls.Rtp")))
        {
            AssertNoTransitiveReference(projects, project, name =>
                name.StartsWith("HPD.Video.", StringComparison.Ordinal) && name != "HPD.Video.Primitives");
        }

        // The payload formats and their SDP rules reach the codec contracts and their own side of RTP or SDP: no codec backend,
        // no audio project, no transport and no route.
        AssertNoTransitiveReference(projects, "HPD.Media.Rtp.Video", name =>
            name is not ("HPD.Video.Codecs" or "HPD.Video.Primitives" or "HPD.Buffers" or "HPD.Media.Rtp" or "HPD.Media.Diagnostics" or "HPD.Events"));
        AssertNoTransitiveReference(projects, "HPD.Media.Rtp.Video.Sdp", name =>
            name is not ("HPD.Video.Codecs" or "HPD.Video.Primitives" or "HPD.Buffers" or "HPD.Media.Sdp"));

        // The video pipeline takes codecs through their contracts, so it reaches no backend, and it is neutral to the route: no
        // audio, call, peer connection, SIP or LiveKit project (V-S4 design section 2).
        AssertNoTransitiveReference(projects, "HPD.Video.Pipeline", name =>
            name.StartsWith("HPD.Audio.", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Calls", StringComparison.Ordinal) ||
            name.StartsWith("HPD.Video.Codecs.", StringComparison.Ordinal) ||
            name is "HPD.Media.WebRTC" or "HPD.Media.Sip" or "HPD.Media.LiveKit");

        // Video codecs know no media project.
        string[] codecs = projects.Keys.Where(name => name.StartsWith("HPD.Video.Codecs", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(codecs);
        foreach (string project in codecs)
        {
            AssertNoTransitiveReference(projects, project, name => name.StartsWith("HPD.Media.", StringComparison.Ordinal));
        }

        // Video never reaches audio. Audio reaches no video but the frames, which the call model it is built on carries
        // (V-S5 design section 2.5).
        foreach (string project in projects.Keys.Where(name => name.StartsWith("HPD.Video.", StringComparison.Ordinal)))
        {
            AssertNoTransitiveReference(projects, project, name => name.StartsWith("HPD.Audio.", StringComparison.Ordinal));
        }

        foreach (string project in projects.Keys.Where(name => name.StartsWith("HPD.Audio.", StringComparison.Ordinal)))
        {
            AssertNoTransitiveReference(projects, project, name =>
                name.StartsWith("HPD.Video.", StringComparison.Ordinal) && name != "HPD.Video.Primitives");
        }
    }

    [Fact]
    public void TheSipRoute_NamesNoVideoType()
    {
        // SIP is audio only. It reaches the video contracts through the RTP call it is built on, and uses none of them.
        string[] found = [.. new[] { "HPD-Calls.Sip", "HPD-Media.Sip" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(FindSourceRoot().FullName, project), "*.cs", SearchOption.AllDirectories))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(path), @"HPD\.Video|\b(RtpVideo|CallVideo|Video(Pipeline|Frame|Codec|Send|Playout))\w*"))
            .Select(path => Path.GetFileName(path))];

        Assert.Empty(found);
    }

    [Fact]
    public void MediaTransport_DeclaresNoRtpType()
    {
        // The datagram transport contract is protocol-neutral: no public type of HPD.Media.Transport carries an RTP name. A source scan
        // pins it without reflection.
        string root = Path.Combine(FindSourceRoot().FullName, "HPD-Media.Transport");
        var declaration = new System.Text.RegularExpressions.Regex(
            @"^\s*(?:public|internal)\s+(?:(?:sealed|static|abstract|readonly|partial|ref|unsafe)\s+)*(?:class|struct|interface|enum|record(?:\s+struct)?)\s+(?<name>\w*Rtp\w*)",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        string[] found = [.. Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                           !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(path => declaration.Matches(File.ReadAllText(path)).Select(match => $"{Path.GetFileName(path)}: {match.Groups["name"].Value}"))];

        Assert.Empty(found);
    }

    [Fact]
    public void LiveKitProjects_DoNotReferenceAspNetCore()
    {
        DirectoryInfo sourceRoot = FindSourceRoot();
        foreach (string project in new[] { "HPD-Media.LiveKit", "HPD-Calls.LiveKit", "HPD-RealtimeMedia.Hosting" })
        {
            XDocument document = XDocument.Load(Path.Combine(sourceRoot.FullName, project, project + ".csproj"));
            Assert.DoesNotContain(document.Descendants("FrameworkReference"), reference =>
                ((string?)reference.Attribute("Include"))?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true);
            Assert.DoesNotContain(document.Descendants("PackageReference"), reference =>
                ((string?)reference.Attribute("Include"))?.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public void DetectorBasePackages_HaveNoPackageReferences()
    {
        // The base detector packages carry no native dependency; ONNX Runtime comes only with a model package.
        DirectoryInfo sourceRoot = FindSourceRoot();
        foreach (string project in new[] { "HPD-Audio.VoiceActivity", "HPD-Audio.TurnDetection" })
        {
            XDocument document = XDocument.Load(Path.Combine(sourceRoot.FullName, project, project + ".csproj"));
            Assert.Empty(document.Descendants("PackageReference"));
        }
    }

    [Fact]
    public void SourceProjects_HaveNativeAotAnalyzerFlagsEnabled()
    {
        foreach (ProjectInfo project in LoadProjects().Values)
        {
            Assert.True(project.IsAotCompatible, $"{project.Name} must set IsAotCompatible=true.");
            Assert.True(project.EnableTrimAnalyzer, $"{project.Name} must set EnableTrimAnalyzer=true.");
            Assert.True(project.EnableSingleFileAnalyzer, $"{project.Name} must set EnableSingleFileAnalyzer=true.");
        }
    }

    [Fact]
    public void OnlyDiagnosticsDependsOnSemanticEventsAssembly()
    {
        Dictionary<string, ProjectInfo> projects = LoadProjects();
        string[] eventConsumers = projects.Values
            .Where(project => project.DirectReferences.Contains("HPD.Events", StringComparer.Ordinal))
            .Select(project => project.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["HPD.Media.Diagnostics"], eventConsumers);
    }

    [Fact]
    public void SourceProjectGraph_IsAcyclic()
    {
        Dictionary<string, ProjectInfo> projects = LoadProjects();
        foreach (string project in projects.Keys)
        {
            AssertNoCycle(projects, project, [], []);
        }
    }

    private static void AssertNoTransitiveReference(
        Dictionary<string, ProjectInfo> projects,
        string projectName,
        Func<string, bool> forbidden)
    {
        HashSet<string> references = GetTransitiveRealtimeReferences(projects, projectName);
        string[] violations = references
            .Where(forbidden)
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.True(violations.Length == 0, $"{projectName} has forbidden references: {string.Join(", ", violations)}.");
    }

    private static HashSet<string> GetTransitiveRealtimeReferences(
        Dictionary<string, ProjectInfo> projects,
        string projectName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>(projects[projectName].DirectReferences.Where(projects.ContainsKey));
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            if (!visited.Add(current))
            {
                continue;
            }

            foreach (string reference in projects[current].DirectReferences)
            {
                if (projects.ContainsKey(reference))
                {
                    stack.Push(reference);
                }
            }
        }

        return visited;
    }

    private static void AssertNoCycle(
        Dictionary<string, ProjectInfo> projects,
        string projectName,
        HashSet<string> visited,
        HashSet<string> path)
    {
        if (!path.Add(projectName))
        {
            Assert.Fail($"Project reference cycle detected through {projectName}.");
        }

        if (visited.Add(projectName))
        {
            foreach (string reference in projects[projectName].DirectReferences)
            {
                if (projects.ContainsKey(reference))
                {
                    AssertNoCycle(projects, reference, visited, path);
                }
            }
        }

        path.Remove(projectName);
    }

    private static Dictionary<string, ProjectInfo> LoadProjects()
    {
        DirectoryInfo srcRoot = FindSourceRoot();
        return Directory.EnumerateFiles(srcRoot.FullName, "*.csproj", SearchOption.AllDirectories)
            .Select(ReadProject)
            .ToDictionary(project => project.Name, StringComparer.Ordinal);
    }

    private static ProjectInfo ReadProject(string projectPath)
    {
        XDocument document = XDocument.Load(projectPath);
        string name = ToAssemblyName(Path.GetFileNameWithoutExtension(projectPath));
        string[] directReferences = document
            .Descendants("ProjectReference")
            .Select(element => element.Attribute("Include")?.Value)
            .OfType<string>()
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(GetProjectReferenceName)
            .ToArray();

        string? property(string propertyName)
        {
            return document
                .Descendants(propertyName)
                .Select(element => element.Value.Trim())
                .FirstOrDefault(value => value.Length > 0);
        }

        return new ProjectInfo(
            name,
            directReferences,
            string.Equals(property("IsAotCompatible"), "true", StringComparison.OrdinalIgnoreCase),
            string.Equals(property("EnableTrimAnalyzer"), "true", StringComparison.OrdinalIgnoreCase),
            string.Equals(property("EnableSingleFileAnalyzer"), "true", StringComparison.OrdinalIgnoreCase));
    }

    private static DirectoryInfo FindSourceRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = new DirectoryInfo(Path.Combine(
                current.FullName,
                "dotnet",
                "shared",
                "src",
                "HPD-RealtimeMedia",
                "src"));
            if (candidate.Exists)
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate HPD-RealtimeMedia source root.");
    }

    private static bool IsRealtimeMediaProject(string name) =>
        IsAudioVideoOrCallProject(name) || name.StartsWith("HPD.Media.", StringComparison.Ordinal);

    private static bool IsAudioVideoOrCallProject(string name) =>
        name.StartsWith("HPD.Audio.", StringComparison.Ordinal) ||
        name.StartsWith("HPD.Video.", StringComparison.Ordinal) ||
        name.StartsWith("HPD.Calls", StringComparison.Ordinal);

    private static bool IsTransportNegotiationOrRoute(string name) =>
        name is "HPD.Media.Transport" or "HPD.Media.Stun" or "HPD.Media.Srtp" or "HPD.Media.Rtp" or "HPD.Media.Rtp.Repair" or
            "HPD.Media.Rtcp" or "HPD.Media.Sdp" or "HPD.Media.RtpTransport" or "HPD.Media.Congestion" or "HPD.Media.WebRTC" or
            "HPD.Media.Sip" or "HPD.Media.LiveKit" or "HPD.Media.Sctp" ||
        name.StartsWith("HPD.Media.Rtcp.", StringComparison.Ordinal) ||
        name.StartsWith("HPD.Media.Dtls.", StringComparison.Ordinal);

    private static string GetProjectReferenceName(string include)
    {
        string normalized = include.Replace('\\', '/');
        string fileName = normalized[(normalized.LastIndexOf('/') + 1)..];
        return ToAssemblyName(Path.GetFileNameWithoutExtension(fileName));
    }

    // Project files are named HPD-Media.Rtp.csproj; their assemblies are HPD.Media.Rtp.
    private static string ToAssemblyName(string projectFileName) => projectFileName.Replace('-', '.');

    private sealed record ProjectInfo(
        string Name,
        IReadOnlyCollection<string> DirectReferences,
        bool IsAotCompatible,
        bool EnableTrimAnalyzer,
        bool EnableSingleFileAnalyzer);
}
