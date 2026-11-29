#nullable enable

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HPD.Audio.Codecs;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Audio.Sip;

/// <summary>
/// RFC 3264 offer/answer for the audio of one SIP dialog: creates offers (initial INVITE, the 200 to an
/// offer-less INVITE, hold and resume re-offers), answers peers' offers, and applies answers, including
/// provisional answers for early media. Each exchange yields a <see cref="SipNegotiatedMedia"/> that
/// <see cref="SipRtpMedia"/> runs.
/// </summary>
/// <remarks>
/// <para>
/// Descriptions carry one audio stream: <c>m=audio</c> on <c>RTP/AVP</c> (<c>RTP/SAVP</c> with
/// <see cref="SdesMode.Required"/>) listing the configured codecs, telephone-event, and comfort noise when
/// enabled, the media-level direction, an <c>a=rtpmap</c> for every payload type (static ones included),
/// <c>a=rtcp-mux</c> when offered or answered, <c>a=ptime</c>, <c>a=rtcp</c> while RTCP is separate, and
/// <c>a=crypto</c> lines. No <c>a=mid</c> is written unless the offer carries one. <see cref="SdpWriter"/> writes
/// every description, in its RFC 8866 line order.
/// </para>
/// <para>
/// Answers keep the offer's m-lines in number and order (RFC 3264 section 6). The first usable audio line is
/// accepted with the offer's transport profile; video, <c>m=image</c> (T.38), <c>m=text</c>, further audio lines,
/// multicast connections, and DTLS-SRTP (<c>UDP/TLS/RTP/SAVP(F)</c>) lines are rejected with port 0 and
/// <c>a=inactive</c>, keeping their media token, transport, and formats
/// (<see cref="SdpAudioNegotiation.CreateRejected"/>). The answer
/// carries one codec and the telephone-event and comfort-noise formats at its clock rate (decision 18), unless
/// <see cref="SipMediaOptions.AnswerWithSingleCodec"/> is off.
/// </para>
/// <para>
/// Hold is detected in every form peers use: <c>sendonly</c>, <c>recvonly</c>, <c>inactive</c> (media-level or
/// inherited from the session level), <c>c=0.0.0.0</c> (RFC 2543; sending is suspended whatever the attribute,
/// as livekit/sip <c>media_port.go:945-966</c> and pjsua <c>pjsua_media.c:1968-1969</c> treat it), and port 0 on the
/// accepted stream, which removes it (<see cref="SipMediaChange.Removed"/>).
/// </para>
/// <para>
/// The <c>o=</c> line keeps one random session id for the dialog; its version increases only when the local
/// description changes (RFC 3264 section 8, pjmedia <c>sdp_neg.c:566-572, 2441-2447</c>). Local SDES keys stay the
/// same across exchanges until the suite changes or <see cref="RenewKeys"/> is called, so an unchanged re-offer
/// gets a byte-identical answer with the same keys (livekit/sip <c>media_port_test.go:286-319</c>).
/// </para>
/// <para>
/// A failed exchange can be undone. <see cref="RollbackOffer"/> withdraws the outstanding offer when the peer
/// rejects it (488 or 491 to a re-INVITE or UPDATE, or a failure after a provisional answer): the local
/// description, its <c>o=</c> version, the local keys, and the negotiated media return to what they were before the
/// offer, so the next offer continues the version sequence the peer saw (RFC 3264 section 8). <see cref="RollbackAnswer"/>
/// withdraws this side's last answer when the signaling discards it unsent (a re-INVITE cancelled before its 2xx),
/// returning the media negotiated before it.
/// </para>
/// <para>
/// One negotiator serves one dialog. Calls are serialized: a call made while another runs waits for it.
/// </para>
/// </remarks>
public sealed class SipSdpNegotiator
{
    /// <summary>The static payload type of comfort noise at 8 kHz (RFC 3551 section 6).</summary>
    internal const byte ComfortNoisePayloadType = 13;

    // A packet's payload stays within a 1500-byte datagram with the RTP header, an SRTP tag, and an MKI.
    private const int MaxPayloadBytes = 1400;

    private static readonly SdpParser Parser = new(new SdpParserOptions { Tolerant = true });
    private static readonly SdpWriter Writer = new();

    private readonly SipMediaOptions options;
    private readonly SipMediaAddresses local;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<SdesCryptoSuite, SdesKeyParameter> localKeys = [];
    private readonly ulong sessionId;
    private ulong version = 1;
    private PendingOffer? pending;
    private Negotiated? current;
    private ulong generation;
    private string? localDescription;
    private StrongBox<SdpSessionDescription>? remoteDescription;
    private Snapshot? beforeAnswer;

    /// <summary>Initializes a negotiator for one dialog.</summary>
    /// <param name="options">The media options.</param>
    /// <param name="local">The local media addresses, normally <see cref="SipRtpMedia.LocalAddresses"/>.</param>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public SipSdpNegotiator(SipMediaOptions options, SipMediaAddresses local)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(local);
        options.Validate();
        this.options = options;
        this.local = local;
        Span<byte> random = stackalloc byte[8];
        RandomNumberGenerator.Fill(random);
        sessionId = (BinaryPrimitives.ReadUInt64BigEndian(random) & 0x7FFF_FFFF_FFFF_FFFFUL) | 1UL;
    }

    /// <summary>Gets the last local description this negotiator wrote (offer or answer), or null before the first.</summary>
    public string? LocalDescription => Volatile.Read(ref localDescription);

    /// <summary>Gets the last remote description applied (offer or answer), or null before the first.</summary>
    public SdpSessionDescription? RemoteDescription => Volatile.Read(ref remoteDescription)?.Value;

    /// <summary>Gets the media of the last completed exchange (or provisional answer), or null before the first.</summary>
    public SipNegotiatedMedia? CurrentMedia => Volatile.Read(ref current)?.Media;

    /// <summary>Gets the <c>o=</c> session id this dialog's descriptions carry.</summary>
    public ulong SessionId => sessionId;

    /// <summary>Gets the <c>o=</c> version of the last local description.</summary>
    public ulong SessionVersion => Volatile.Read(ref version);

    /// <summary>
    /// Gets a value indicating whether an offer from <see cref="CreateOffer"/> waits for its final answer, so
    /// <see cref="RollbackOffer"/> can withdraw it.
    /// </summary>
    public bool HasOutstandingOffer => Volatile.Read(ref pending) is not null;

    /// <summary>
    /// Gets a value indicating whether the last exchange was this side's answer to a peer's offer, so
    /// <see cref="RollbackAnswer"/> can withdraw it.
    /// </summary>
    public bool CanRollbackAnswer => Volatile.Read(ref beforeAnswer) is not null;

    /// <summary>
    /// Discards the local SDES keys, so the next offer or answer carries fresh ones: for a re-INVITE after
    /// <see cref="RtpSessionAlert.KeyExpired"/>, or to rotate keys on a schedule.
    /// </summary>
    public void RenewKeys()
    {
        gate.Wait();
        try
        {
            localKeys.Clear();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Creates an offer: for an initial INVITE, for the 200 OK to an INVITE without SDP, or for a re-INVITE. A
    /// hold re-offer passes <see cref="SdpMediaDirection.SendOnly"/> (or <see cref="SdpMediaDirection.Inactive"/>);
    /// with <see cref="SipHoldStyle.LegacyZeroAddress"/> it also carries <c>c=0.0.0.0</c>. Resume passes
    /// <see cref="SdpMediaDirection.SendRecv"/>. The answer goes to <see cref="ApplyAnswerAsync"/>.
    /// </summary>
    /// <param name="direction">The direction to offer.</param>
    /// <returns>The SDP text.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The direction is not defined.</exception>
    /// <exception cref="InvalidOperationException">No configured codec is available.</exception>
    public string CreateOffer(SdpMediaDirection direction = SdpMediaDirection.SendRecv)
    {
        if (!Enum.IsDefined(direction))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "The direction is not defined.");
        }

        gate.Wait();
        try
        {
            Snapshot before = Capture();
            LocalFormats formats = BuildLocalFormats(pinned: current?.LocalAudio);
            bool secure = options.Sdes == SdesMode.Required;
            string protocol = secure ? "RTP/SAVP" : "RTP/AVP";
            var crypto = new List<SdesCryptoAttribute>();
            if (options.Sdes != SdesMode.Off)
            {
                for (int i = 0; i < options.CryptoSuites.Count; i++)
                {
                    SdesCryptoSuite suite = options.CryptoSuites[i];
                    crypto.Add(LocalCrypto(i + 1, SdesCryptoSuites.GetName(suite), suite));
                }
            }

            // Once rtcp-mux is in use, later offers keep offering it (RFC 5761 section 5.1.3).
            bool offerMux = options.OfferRtcpMux || current is { Removed: false, Media.RtcpMux: true };
            bool zeroAddress = options.HoldStyle == SipHoldStyle.LegacyZeroAddress &&
                direction is SdpMediaDirection.SendOnly or SdpMediaDirection.Inactive;

            var attributes = new List<SdpAttribute>();
            AddPacketTimeAttributes(attributes);
            attributes.Add(SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute { Port = local.RtcpPort }));
            foreach (SdesCryptoAttribute line in crypto)
            {
                attributes.Add(new SdpAttribute { Name = SdesCrypto.AttributeName, Value = SdesCrypto.Format(line) });
            }

            SdpMediaSection audio = SdpAudioNegotiation.CreateOffer(
                new SdpAudioOfferOptions
                {
                    Mid = null,
                    Port = local.RtpPort,
                    Direction = direction,
                    PayloadTypes = formats.PayloadTypes,
                    RtpMaps = formats.RtpMaps,
                    Fmtps = formats.Fmtps,
                    Attributes = attributes.ToArray()
                },
                protocol) with
            {
                RtcpMux = offerMux
            };

            string text = Render([audio], ConnectionFor(zeroAddress), out ulong nextVersion);
            CommitLocal(text, nextVersion);
            pending = new PendingOffer(audio, crypto, offerMux, direction, zeroAddress, before);
            beforeAnswer = null;
            return text;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Applies the peer's answer to the outstanding offer. A provisional answer (183 Session Progress, for early
    /// media) leaves the offer outstanding: a final answer without SDP keeps the provisional media (the signaling
    /// then does not call this method again), and a final answer with SDP replaces it, reporting what changed
    /// (SIPSorcery issue 414: some peers answer the 200 differently from the 183).
    /// </summary>
    /// <param name="answer">The answer's SDP text.</param>
    /// <param name="provisional">True for an answer in a provisional response.</param>
    /// <param name="cancellationToken">A token that cancels a host name lookup.</param>
    /// <returns>The negotiated media.</returns>
    /// <exception cref="InvalidOperationException">No offer is outstanding.</exception>
    /// <exception cref="SipSdpException">The answer cannot be used; <see cref="SipSdpException.Failure"/> says why. The negotiated state is unchanged.</exception>
    public async ValueTask<SipNegotiatedMedia> ApplyAnswerAsync(string answer, bool provisional = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(answer);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PendingOffer offer = pending ?? throw new InvalidOperationException("No offer is outstanding: create one with CreateOffer first.");
            SdpSessionDescription description = Parse(answer);
            ReadOnlySpan<SdpMediaSection> sections = description.MediaSections.Span;
            if (sections.Length != 1)
            {
                throw new SipSdpException(
                    SipSdpFailure.AnswerMismatch,
                    string.Create(CultureInfo.InvariantCulture, $"The answer has {sections.Length} m-lines; the offer has 1 (RFC 3264 section 6)."));
            }

            SdpMediaSection remote = sections[0];
            if (remote.Kind != SdpMediaKind.Audio)
            {
                throw new SipSdpException(SipSdpFailure.AnswerMismatch, "The answer's m-line is not audio.");
            }

            if (remote.Port == 0)
            {
                if (current is not { Removed: false } previous)
                {
                    throw new SipSdpException(SipSdpFailure.NoAudio, "The answer rejected the audio stream (port 0).");
                }

                SipNegotiatedMedia removed = RemovedMedia(previous.Media, provisional);
                current = previous with { Media = removed, Removed = true };
                Volatile.Write(ref remoteDescription, new StrongBox<SdpSessionDescription>(description));
                pending = provisional ? pending : null;
                beforeAnswer = null;
                return removed;
            }

            if (!IsRtpProfile(remote.Protocol))
            {
                throw new SipSdpException(SipSdpFailure.AnswerMismatch, $"The answer's transport {remote.Protocol} is not an RTP profile this side offered.");
            }

            RemoteAddresses addresses = await ResolveRemoteAsync(remote, description, cancellationToken).ConfigureAwait(false);
            (SrtpProtectionMaterial? material, SdesCryptoSuite? suite) = SelectAnsweredCrypto(remote, offer);

            bool mux = offer.OfferedMux && (remote.RtcpMux || HasAttribute(description.Attributes.Span, "rtcp-mux"));
            SdpMediaDirection localDirection = Intersect(offer.Direction, Reverse(remote.Direction));
            if (addresses.LegacyHold)
            {
                localDirection = RemoveSend(localDirection);
            }

            if (offer.ZeroAddress)
            {
                localDirection = RemoveReceive(localDirection);
            }

            if (RtpAudioMediaMap.TryCreate(
                    offer.Audio,
                    ReadOnlySpan<SdpAttribute>.Empty,
                    remote,
                    description.Attributes.Span,
                    RtpAudioNegotiationRole.Offerer,
                    localDirection,
                    mid: remote.Mid,
                    generation + 1,
                    current?.Media.MediaMap,
                    out RtpAudioMediaMap? map) != RtpAudioMediaMapStatus.Success || map is null)
            {
                throw new SipSdpException(SipSdpFailure.NoCommonCodec, "The answer lists no codec that was offered.");
            }

            SipNegotiatedMedia media = CreateMedia(map, addresses, mux, material, suite, provisional, offer.Audio, remote);
            current = new Negotiated(media, 0, offer.Audio, CodecSignature(offer.Audio, remote), Removed: false);
            generation++;
            Volatile.Write(ref remoteDescription, new StrongBox<SdpSessionDescription>(description));
            if (!provisional)
            {
                pending = null;
            }

            beforeAnswer = null;
            return media;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Answers the peer's offer: an initial INVITE, or a re-INVITE or UPDATE that holds, resumes, moves, or rekeys
    /// the call. An unchanged re-offer gets a byte-identical
    /// answer and media whose <see cref="SipNegotiatedMedia.Changes"/> is <see cref="SipMediaChange.None"/>. A
    /// re-offer that sets the accepted stream's port to 0 gets an answer that rejects it and media with
    /// <see cref="SipMediaChange.Removed"/>.
    /// </summary>
    /// <param name="offer">The offer's SDP text.</param>
    /// <param name="preferred">The direction this side wants; a peer's hold narrows it (RFC 3264 section 6.1).</param>
    /// <param name="cancellationToken">A token that cancels a host name lookup.</param>
    /// <returns>The answer's SDP text and the negotiated media.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The direction is not defined.</exception>
    /// <exception cref="InvalidOperationException">No configured codec is available.</exception>
    /// <exception cref="SipSdpException">The offer cannot be accepted; <see cref="SipSdpException.Failure"/> says why. The negotiated state is unchanged.</exception>
    public async ValueTask<(string Answer, SipNegotiatedMedia Media)> AnswerAsync(
        string offer,
        SdpMediaDirection preferred = SdpMediaDirection.SendRecv,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!Enum.IsDefined(preferred))
        {
            throw new ArgumentOutOfRangeException(nameof(preferred), preferred, "The direction is not defined.");
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Snapshot before = Capture();
            SdpSessionDescription description = Parse(offer);
            SdpMediaSection[] sections = description.MediaSections.ToArray();
            int? previousIndex = current is { Removed: false } active ? active.AudioIndex : null;
            if (previousIndex is int index && index >= sections.Length)
            {
                throw new SipSdpException(SipSdpFailure.Malformed, "The re-offer has fewer m-lines than the session it modifies (RFC 3264 section 8).");
            }

            // Every m-line is answered, in order (RFC 3264 section 6): rejected unless it is the accepted audio.
            var lines = new SdpMediaSection[sections.Length];
            Accepted? accepted = null;
            int acceptedIndex = -1;
            bool removed = false;
            SipSdpException? firstFailure = null;
            for (int i = 0; i < sections.Length; i++)
            {
                SdpMediaSection section = sections[i];
                lines[i] = SdpAudioNegotiation.CreateRejected(section);
                if (accepted is not null)
                {
                    continue;
                }

                if (previousIndex is int kept)
                {
                    if (i != kept)
                    {
                        continue;
                    }

                    if (section.Kind != SdpMediaKind.Audio || section.Port == 0)
                    {
                        removed = true;
                        continue;
                    }
                }
                else if (section.Kind != SdpMediaKind.Audio || section.Port == 0)
                {
                    continue;
                }

                try
                {
                    accepted = await AcceptAsync(section, description, preferred, cancellationToken).ConfigureAwait(false);
                    acceptedIndex = i;
                    lines[i] = accepted.Answer;
                }
                catch (SipSdpException failure)
                {
                    firstFailure ??= failure;
                }
            }

            if (accepted is null)
            {
                if (removed && current is { } previous)
                {
                    string rejectedText = Render(lines, ConnectionFor(zeroAddress: false), out ulong rejectedVersion);
                    SipNegotiatedMedia removedMedia = RemovedMedia(previous.Media, provisional: false);
                    CommitLocal(rejectedText, rejectedVersion);
                    current = previous with { Media = removedMedia, Removed = true };
                    Volatile.Write(ref remoteDescription, new StrongBox<SdpSessionDescription>(description));
                    pending = null;
                    beforeAnswer = before;
                    return (rejectedText, removedMedia);
                }

                throw firstFailure ?? new SipSdpException(SipSdpFailure.NoAudio, "The offer has no audio stream that can be accepted.");
            }

            string text = Render(lines, ConnectionFor(zeroAddress: false), out ulong nextVersion);
            CommitLocal(text, nextVersion);
            current = new Negotiated(accepted.Media, acceptedIndex, accepted.Answer, accepted.Signature, Removed: false);
            generation++;
            Volatile.Write(ref remoteDescription, new StrongBox<SdpSessionDescription>(description));

            // A peer's offer supersedes one of ours that is still waiting (an UPDATE during early media).
            pending = null;
            beforeAnswer = before;
            return (text, accepted.Media);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Withdraws the outstanding offer after the peer rejected it, such as a 488 or 491 to a re-INVITE or UPDATE, a
    /// failure after a provisional answer, or a final answer without the expected SDP. The local description, its
    /// <c>o=</c> version, the local SDES keys, the pending offer, the remote description, and the negotiated media
    /// return to what they were before <see cref="CreateOffer"/>; the next offer is numbered as if the withdrawn one had
    /// never been written.
    /// </summary>
    /// <returns>
    /// The media to run again when a provisional answer to the withdrawn offer had changed it (early media on a
    /// re-INVITE): the media from before the offer, with <see cref="SipNegotiatedMedia.Changes"/> relative to the
    /// provisional media it replaces. Null when no answer had been applied, so the running media is still right, or
    /// when the withdrawn offer was the dialog's first, so there is no earlier media (<see cref="CurrentMedia"/> is then
    /// null and the caller releases what the provisional answer started).
    /// </returns>
    /// <exception cref="InvalidOperationException">No offer is outstanding (<see cref="HasOutstandingOffer"/> is false).</exception>
    public SipNegotiatedMedia? RollbackOffer()
    {
        gate.Wait();
        try
        {
            PendingOffer offer = pending ?? throw new InvalidOperationException("No offer is outstanding; there is nothing to roll back.");
            Negotiated? applied = current;
            Restore(offer.Before);
            return RestoreMedia(applied, offer.Before.Current);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Withdraws this side's last answer (<see cref="AnswerAsync"/>) after the signaling discarded it unsent, such as
    /// the answer to a re-INVITE cancelled before its 2xx was sent. The local description, its <c>o=</c> version, the
    /// local SDES keys, the pending offer, the remote description, and the negotiated media return to what they were
    /// before the peer's offer.
    /// </summary>
    /// <returns>
    /// The media negotiated before the discarded answer, with <see cref="SipNegotiatedMedia.Changes"/> relative to the
    /// discarded media, for the caller to run again (<see cref="SipRtpMedia.ApplyAsync"/>); null when the discarded
    /// answer was the dialog's first, so there is no earlier media and the caller releases the media it started.
    /// </returns>
    /// <exception cref="InvalidOperationException">The last exchange was not this side's answer (<see cref="CanRollbackAnswer"/> is false).</exception>
    public SipNegotiatedMedia? RollbackAnswer()
    {
        gate.Wait();
        try
        {
            Snapshot before = beforeAnswer ?? throw new InvalidOperationException("The last exchange was not an answer from this side; there is nothing to roll back.");
            Negotiated? applied = current;
            Restore(before);
            return before.Current is null ? null : RestoreMedia(applied, before.Current);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Captures what a rollback restores. Holds <see cref="gate"/>.</summary>
    private Snapshot Capture() => new(
        localDescription,
        version,
        pending,
        current,
        remoteDescription,
        [.. localKeys]);

    /// <summary>Puts a captured state back; the media generation keeps counting up. Holds <see cref="gate"/>.</summary>
    private void Restore(Snapshot snapshot)
    {
        Volatile.Write(ref version, snapshot.Version);
        Volatile.Write(ref localDescription, snapshot.LocalDescription);

        pending = snapshot.Pending;
        current = snapshot.Current;
        Volatile.Write(ref remoteDescription, snapshot.Remote);
        localKeys.Clear();
        foreach ((SdesCryptoSuite suite, SdesKeyParameter key) in snapshot.Keys)
        {
            localKeys[suite] = key;
        }

        beforeAnswer = null;
    }

    /// <summary>
    /// Returns the restored media to run again, with its changes relative to the media being withdrawn, or null when
    /// the withdrawn exchange applied nothing. Holds <see cref="gate"/>.
    /// </summary>
    private SipNegotiatedMedia? RestoreMedia(Negotiated? withdrawn, Negotiated? restored)
    {
        if (ReferenceEquals(withdrawn, restored) || restored is null)
        {
            return null;
        }

        SipNegotiatedMedia media;
        if (restored.Removed)
        {
            media = restored.Media;
        }
        else
        {
            SipMediaChange changes = Compare(withdrawn, restored.Media, restored.CodecSignature);
            media = restored.Media.WithChanges(changes);
        }

        current = restored with { Media = media };
        return media;
    }

    private async ValueTask<Accepted> AcceptAsync(
        SdpMediaSection offered,
        SdpSessionDescription description,
        SdpMediaDirection preferred,
        CancellationToken cancellationToken)
    {
        // Same transport profile as offered (RFC 3264 section 6.1); DTLS-SRTP, TCP, and other profiles are not run.
        if (!IsRtpProfile(offered.Protocol))
        {
            throw new SipSdpException(SipSdpFailure.UnsupportedTransport, $"The audio transport {offered.Protocol} is not RTP/AVP, RTP/SAVP, RTP/AVPF, or RTP/SAVPF.");
        }

        RemoteAddresses addresses = await ResolveRemoteAsync(offered, description, cancellationToken).ConfigureAwait(false);
        SdesCryptoAttribute? remoteCrypto = SelectOfferedCrypto(offered);
        SdesCryptoAttribute? localCrypto = remoteCrypto is null
            ? null
            : LocalCrypto(remoteCrypto.Tag, remoteCrypto.SuiteName, remoteCrypto.Suite!.Value);

        LocalFormats formats = BuildLocalFormats(pinned: null);
        var offerOptions = new SdpAudioOfferOptions
        {
            Mid = null,
            Port = local.RtpPort,
            Direction = preferred,
            PayloadTypes = formats.PayloadTypes,
            RtpMaps = formats.RtpMaps,
            Fmtps = formats.Fmtps,
            SingleCodec = options.AnswerWithSingleCodec,
            PreferRemoteOrder = options.PreferRemoteCodecOrder
        };

        if (!SdpAudioNegotiation.TryAnswer(offered, offerOptions, offered.Protocol!, out SdpMediaSection answer))
        {
            throw new SipSdpException(SipSdpFailure.NoCommonCodec, "The audio offer lists no codec this side accepts.");
        }

        // c=0.0.0.0 holds the call whatever the attribute says: a peer that sends is answered recvonly, one that
        // does not is answered inactive.
        SdpMediaDirection remoteDirection = addresses.LegacyHold
            ? (CanSend(offered.Direction) ? SdpMediaDirection.SendOnly : SdpMediaDirection.Inactive)
            : offered.Direction;
        SdpMediaDirection direction = SdpAudioNegotiation.AnswerDirection(remoteDirection, preferred);
        bool mux = options.AcceptRtcpMux && (offered.RtcpMux || HasAttribute(description.Attributes.Span, "rtcp-mux"));

        var attributes = new List<SdpAttribute>();
        AddPacketTimeAttributes(attributes);
        if (!mux)
        {
            attributes.Add(SdpMediaAttributes.CreateRtcp(new SdpRtcpAttribute { Port = local.RtcpPort }));
        }

        if (localCrypto is not null)
        {
            attributes.Add(new SdpAttribute { Name = SdesCrypto.AttributeName, Value = SdesCrypto.Format(localCrypto) });
        }

        answer = answer with
        {
            Connection = null,
            Direction = direction,
            Attributes = attributes.ToArray(),
            RtcpMux = mux,
            RtcpFeedback = ReadOnlyMemory<SdpRtcpFeedback>.Empty,
            ExtMaps = ReadOnlyMemory<SdpExtMap>.Empty
        };

        if (RtpAudioMediaMap.TryCreate(
                answer,
                ReadOnlySpan<SdpAttribute>.Empty,
                offered,
                description.Attributes.Span,
                RtpAudioNegotiationRole.Answerer,
                direction,
                answer.Mid,
                generation + 1,
                current?.Media.MediaMap,
                out RtpAudioMediaMap? map) != RtpAudioMediaMapStatus.Success || map is null)
        {
            throw new SipSdpException(SipSdpFailure.NoCommonCodec, "The audio offer lists no codec this side can run.");
        }

        SrtpProtectionMaterial? material = remoteCrypto is null ? null : SdesCrypto.CreateMaterial(localCrypto!, remoteCrypto);
        SipNegotiatedMedia media = CreateMedia(map, addresses, mux, material, remoteCrypto?.Suite, provisional: false, answer, offered);
        return new Accepted(answer, media, CodecSignature(answer, offered));
    }

    // RFC 4568 section 7.1.2: the first offered line that is supported, configured, valid, single-key, and free of
    // session parameters other than WSH is answered with the same tag and suite and a fresh local key. Lines with
    // KDR, UNENCRYPTED_*, UNAUTHENTICATED_SRTP, FEC_*, or several keys are skipped (decision 16); MKIs are accepted.
    private SdesCryptoAttribute? SelectOfferedCrypto(in SdpMediaSection offered)
    {
        bool secure = IsSecureProfile(offered.Protocol);
        bool anyCrypto = HasAttribute(offered.Attributes.Span, SdesCrypto.AttributeName);
        if (options.Sdes == SdesMode.Off)
        {
            if (secure)
            {
                throw new SipSdpException(SipSdpFailure.CryptoUnusable, $"The audio offer requires SRTP ({offered.Protocol}) and SDES is off.");
            }

            return null;
        }

        SdesCryptoSuite[] accepted = [.. options.AcceptedCryptoSuites];
        foreach (SdesCryptoAttribute line in SdesCrypto.Read(offered))
        {
            if (SdesCrypto.IsUsable(line, accepted))
            {
                return line;
            }
        }

        if (secure)
        {
            // pjmedia transport_srtp_sdes.c:548-560: RTP/SAVP without a usable key cannot be answered.
            throw new SipSdpException(SipSdpFailure.CryptoUnusable, "The RTP/SAVP audio offer has no a=crypto line with a usable suite, key, and parameters.");
        }

        if (options.Sdes == SdesMode.Required)
        {
            throw anyCrypto
                ? new SipSdpException(SipSdpFailure.CryptoUnusable, "The audio offer's a=crypto lines name no usable suite, key, or parameters, and SDES is required.")
                : new SipSdpException(SipSdpFailure.CryptoRequired, "The audio offer has no a=crypto line, and SDES is required.");
        }

        return null;
    }

    // pjmedia transport_srtp_sdes.c:805-815: the answer carries at most one crypto line, whose tag and suite match an
    // offered line. Without one, a best-effort RTP/AVP offer falls back to plain RTP.
    private (SrtpProtectionMaterial? Material, SdesCryptoSuite? Suite) SelectAnsweredCrypto(
        in SdpMediaSection answer,
        PendingOffer offer)
    {
        int rawLines = 0;
        foreach (SdpAttribute attribute in answer.Attributes.Span)
        {
            if (attribute.Name.Equals(SdesCrypto.AttributeName, StringComparison.OrdinalIgnoreCase))
            {
                rawLines++;
            }
        }

        if (offer.Crypto.Count == 0)
        {
            if (IsSecureProfile(answer.Protocol))
            {
                throw new SipSdpException(SipSdpFailure.AnswerMismatch, $"The answer uses {answer.Protocol}, but no SRTP keys were offered.");
            }

            return (null, null);
        }

        if (rawLines > 1)
        {
            throw new SipSdpException(SipSdpFailure.AnswerMismatch, "The answer has more than one a=crypto line (RFC 4568 section 7.1.3).");
        }

        IReadOnlyList<SdesCryptoAttribute> lines = SdesCrypto.Read(answer);
        if (lines.Count == 1)
        {
            SdesCryptoAttribute line = lines[0];
            SdesCryptoAttribute? offered = null;
            foreach (SdesCryptoAttribute candidate in offer.Crypto)
            {
                if (candidate.Tag == line.Tag)
                {
                    offered = candidate;
                    break;
                }
            }

            if (offered is null)
            {
                throw new SipSdpException(
                    SipSdpFailure.AnswerMismatch,
                    string.Create(CultureInfo.InvariantCulture, $"The answer's a=crypto tag {line.Tag} was not offered."));
            }

            if (line.Suite is null || line.Suite != offered.Suite)
            {
                throw new SipSdpException(
                    SipSdpFailure.AnswerMismatch,
                    string.Create(CultureInfo.InvariantCulture, $"The answer's a=crypto tag {line.Tag} names {line.SuiteName}; {offered.SuiteName} was offered with that tag."));
            }

            if (!SdesCrypto.IsUsable(line, [offered.Suite.Value]))
            {
                throw new SipSdpException(SipSdpFailure.CryptoUnusable, "The answer's a=crypto line has several keys or session parameters this side does not support.");
            }

            return (SdesCrypto.CreateMaterial(offered, line), offered.Suite);
        }

        if (rawLines > 0)
        {
            throw new SipSdpException(SipSdpFailure.CryptoUnusable, "The answer's a=crypto line does not parse.");
        }

        if (options.Sdes == SdesMode.Required || IsSecureProfile(answer.Protocol))
        {
            throw new SipSdpException(SipSdpFailure.CryptoRequired, "The answer has no a=crypto line, and SRTP is required.");
        }

        return (null, null);
    }

    private SipNegotiatedMedia CreateMedia(
        RtpAudioMediaMap map,
        RemoteAddresses addresses,
        bool mux,
        SrtpProtectionMaterial? material,
        SdesCryptoSuite? suite,
        bool provisional,
        in SdpMediaSection localAudio,
        in SdpMediaSection remoteAudio)
    {
        var media = new SipNegotiatedMedia
        {
            MediaMap = map,
            RemoteRtp = addresses.Rtp,
            RemoteRtcp = mux ? null : addresses.Rtcp,
            RtcpMux = mux,
            RemoteLegacyHold = addresses.LegacyHold,
            Srtp = material,
            Suite = material is null ? null : suite,
            SendPacketTime = ComputeSendPacketTime(map),
            Provisional = provisional
        };

        SipMediaChange changes = CompareWithCurrent(media, CodecSignature(localAudio, remoteAudio));
        return changes == SipMediaChange.None ? media : media.WithChanges(changes);
    }

    private SipMediaChange CompareWithCurrent(SipNegotiatedMedia next, string signature) => Compare(current, next, signature);

    private static SipMediaChange Compare(Negotiated? from, SipNegotiatedMedia next, string signature)
    {
        if (from is not { Removed: false } previous)
        {
            return SipMediaChange.Remote | SipMediaChange.Direction | SipMediaChange.Codecs | SipMediaChange.Keys | SipMediaChange.Rtcp;
        }

        SipNegotiatedMedia before = previous.Media;
        SipMediaChange changes = SipMediaChange.None;
        if (!SipMediaComparison.SameEndPoint(before.RemoteRtp, next.RemoteRtp) || !SipMediaComparison.SameEndPoint(before.RemoteRtcp, next.RemoteRtcp))
        {
            changes |= SipMediaChange.Remote;
        }

        if (before.MediaMap.LocalDirection != next.MediaMap.LocalDirection || before.RemoteLegacyHold != next.RemoteLegacyHold)
        {
            changes |= SipMediaChange.Direction;
        }

        if (!string.Equals(previous.CodecSignature, signature, StringComparison.Ordinal) || before.SendPacketTime != next.SendPacketTime)
        {
            changes |= SipMediaChange.Codecs;
        }

        if (before.Suite != next.Suite || !SipMediaComparison.SameMaterial(before.Srtp, next.Srtp))
        {
            changes |= SipMediaChange.Keys;
        }

        if (before.RtcpMux != next.RtcpMux)
        {
            changes |= SipMediaChange.Rtcp;
        }

        return changes;
    }

    private static SipNegotiatedMedia RemovedMedia(SipNegotiatedMedia previous, bool provisional) => new()
    {
        MediaMap = previous.MediaMap,
        RemoteRtp = null,
        RemoteRtcp = null,
        RtcpMux = previous.RtcpMux,
        RemoteLegacyHold = false,
        Srtp = previous.Srtp,
        Suite = previous.Suite,
        SendPacketTime = previous.SendPacketTime,
        Provisional = provisional,
        Changes = SipMediaChange.Removed | (previous.RemoteRtp is null && previous.RemoteRtcp is null ? SipMediaChange.None : SipMediaChange.Remote)
    };

    // The remote RTP address is the m-line's c= (else the session's) and port; an FQDN goes through ResolveHost.
    // RTCP: a=rtcp with an address -> that; a=rtcp with a port -> the RTP address and that port; else RTP port + 1
    // (RFC 3605; libre re/src/sdp/media.c:638-656).
    private async ValueTask<RemoteAddresses> ResolveRemoteAsync(SdpMediaSection media, SdpSessionDescription description, CancellationToken cancellationToken)
    {
        if ((media.Connection ?? description.Connection) is not { } connection)
        {
            throw new SipSdpException(SipSdpFailure.Malformed, "The audio stream has no c= line at the media or session level.");
        }

        if (connection.Ttl is not null || connection.AddressCount is not null)
        {
            throw new SipSdpException(SipSdpFailure.UnsupportedTransport, $"The audio connection {connection.Address} is multicast.");
        }

        IPAddress address = await ResolveAsync(connection.Address, connection.AddressType, cancellationToken).ConfigureAwait(false);
        if (SipMediaAddresses.IsMulticast(address))
        {
            throw new SipSdpException(SipSdpFailure.UnsupportedTransport, $"The audio connection {connection.Address} is multicast.");
        }

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return new RemoteAddresses(null, null, LegacyHold: true);
        }

        if (address.AddressFamily != local.Address.AddressFamily)
        {
            throw new SipSdpException(
                SipSdpFailure.UnsupportedTransport,
                $"The audio connection {connection.Address} is {Family(address)}, and the local media address is {Family(local.Address)}.");
        }

        var rtp = new IPEndPoint(address, media.Port);
        IPEndPoint? rtcp = null;
        if (SdpMediaAttributes.TryGetRtcp(media, out SdpRtcpAttribute attribute))
        {
            if (attribute.Port != 0)
            {
                if (attribute.Connection is { } rtcpConnection)
                {
                    IPAddress rtcpAddress = await ResolveAsync(rtcpConnection.Address, rtcpConnection.AddressType, cancellationToken).ConfigureAwait(false);
                    if (!rtcpAddress.Equals(IPAddress.Any) && !rtcpAddress.Equals(IPAddress.IPv6Any) && rtcpAddress.AddressFamily == address.AddressFamily)
                    {
                        rtcp = new IPEndPoint(rtcpAddress, attribute.Port);
                    }
                }
                else
                {
                    rtcp = new IPEndPoint(address, attribute.Port);
                }
            }
        }
        else if (media.Port < IPEndPoint.MaxPort)
        {
            rtcp = new IPEndPoint(address, media.Port + 1);
        }

        return new RemoteAddresses(rtp, rtcp, LegacyHold: false);
    }

    private async ValueTask<IPAddress> ResolveAsync(string host, SdpAddressType addressType, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return literal;
        }

        IPAddress[] addresses;
        try
        {
            addresses = options.ResolveHost is { } resolve
                ? await resolve(host, cancellationToken).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SipSdpException(SipSdpFailure.UnsupportedTransport, $"The connection host {host} could not be resolved.", ex);
        }

        AddressFamily wanted = addressType == SdpAddressType.IP6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        IPAddress? fallback = null;
        foreach (IPAddress candidate in addresses)
        {
            if (candidate.AddressFamily == wanted)
            {
                return candidate;
            }

            fallback ??= candidate.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 ? candidate : null;
        }

        return fallback ?? throw new SipSdpException(SipSdpFailure.UnsupportedTransport, $"The connection host {host} resolved to no address.");
    }

    // RFC 3264 section 5.1: this side sends at the peer's a=ptime (else its own), clamped to the peer's a=maxptime, to
    // packet times the codec carries (Opus 10/20/40/60 ms; G.711 and L16 any multiple of 10 ms), and to 1500 bytes.
    private TimeSpan ComputeSendPacketTime(RtpAudioMediaMap map)
    {
        double requested = (map.RemotePacketTime ?? options.PacketTime).TotalMilliseconds;
        int milliseconds = Math.Max(10, (int)Math.Round(requested / 10, MidpointRounding.AwayFromZero) * 10);
        if (map.RemoteMaxPacketTime is { } max)
        {
            milliseconds = Math.Min(milliseconds, Math.Max(10, (int)(max.TotalMilliseconds / 10) * 10));
        }

        EncodedAudioFormat codec = map.PrimaryFormat.EncodedFormat;
        int clockRate = codec.RtpClockRate ?? codec.SampleRate;
        int bytesPerMillisecond = codec.Encoding switch
        {
            AudioEncoding.Pcmu or AudioEncoding.Pcma => clockRate * codec.ChannelCount / 1000,
            AudioEncoding.L16 or AudioEncoding.L16LittleEndian => clockRate * codec.ChannelCount * 2 / 1000,
            _ => 0
        };

        if (codec.Encoding == AudioEncoding.Opus)
        {
            milliseconds = milliseconds >= 60 ? 60 : milliseconds >= 40 ? 40 : milliseconds >= 20 ? 20 : 10;
        }
        else if (bytesPerMillisecond > 0)
        {
            milliseconds = Math.Min(milliseconds, Math.Max(10, MaxPayloadBytes / bytesPerMillisecond / 10 * 10));
        }

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, 200));
    }

    private void AddPacketTimeAttributes(List<SdpAttribute> attributes)
    {
        attributes.Add(SdpMediaAttributes.CreatePacketTime(options.PacketTime));
        if (options.MaxPacketTime is { } max)
        {
            attributes.Add(SdpMediaAttributes.CreateMaxPacketTime(max));
        }
    }

    // Codecs in preference order, then telephone-event (101 at 8 kHz, a dynamic payload type at other codec clocks),
    // then comfort noise (13 at 8 kHz). A re-offer keeps the payload type numbers the session already uses (RFC 3264
    // section 8.3.2), so a peer that answered with other numbers is not asked to renumber.
    private LocalFormats BuildLocalFormats(SdpMediaSection? pinned)
    {
        var payloadTypes = new List<byte>();
        var rtpMaps = new List<SdpRtpMap>();
        var fmtps = new List<SdpFmtp>();
        var used = new HashSet<byte>();
        var codecClocks = new List<(int ClockRate, bool Opus)>();
        foreach (RtpAudioCodec codec in options.Codecs)
        {
            if (!codec.IsAvailable())
            {
                continue;
            }

            SdpRtpMap map = codec.RtpMap;
            byte payloadType = Assign(Pin(pinned, map.EncodingName, map.ClockRate, map.ChannelCount) ?? map.PayloadType, used);
            payloadTypes.Add(payloadType);
            rtpMaps.Add(map with { PayloadType = payloadType });
            if (codec.FmtpParameters is { Length: > 0 } parameters)
            {
                fmtps.Add(new SdpFmtp { PayloadType = payloadType, Parameters = parameters });
            }

            bool opus = map.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase);
            if (!codecClocks.Exists(clock => clock.ClockRate == map.ClockRate))
            {
                codecClocks.Add((map.ClockRate, opus));
            }
        }

        if (payloadTypes.Count == 0)
        {
            throw new InvalidOperationException("No configured codec is available.");
        }

        if (options.TelephoneEvents)
        {
            AddAuxiliary("telephone-event", 8000, options.TelephoneEventPayloadType, "0-15");
            foreach ((int clockRate, _) in codecClocks)
            {
                if (clockRate != 8000)
                {
                    AddAuxiliary("telephone-event", clockRate, null, "0-15");
                }
            }
        }

        if (options.ComfortNoise)
        {
            foreach ((int clockRate, bool opus) in codecClocks)
            {
                // Opus carries its own discontinuous transmission; RFC 3389 comfort noise goes with the other codecs.
                if (!opus)
                {
                    AddAuxiliary("CN", clockRate, clockRate == 8000 ? ComfortNoisePayloadType : null, null);
                }
            }
        }

        return new LocalFormats(payloadTypes.ToArray(), rtpMaps.ToArray(), fmtps.ToArray());

        void AddAuxiliary(string encoding, int clockRate, byte? preferred, string? parameters)
        {
            byte payloadType = Assign(Pin(pinned, encoding, clockRate, null) ?? preferred ?? 96, used);
            payloadTypes.Add(payloadType);
            rtpMaps.Add(new SdpRtpMap { PayloadType = payloadType, EncodingName = encoding, ClockRate = clockRate });
            if (parameters is not null)
            {
                fmtps.Add(new SdpFmtp { PayloadType = payloadType, Parameters = parameters });
            }
        }
    }

    private static byte? Pin(SdpMediaSection? pinned, string encoding, int clockRate, int? channelCount)
    {
        if (pinned is not { } section)
        {
            return null;
        }

        ReadOnlySpan<SdpRtpMap> maps = section.RtpMaps.Span;
        foreach (byte payloadType in section.PayloadTypes.Span)
        {
            if (SdpAudioNegotiation.TryResolveRtpMap(maps, payloadType, out SdpRtpMap map) &&
                map.EncodingName.Equals(encoding, StringComparison.OrdinalIgnoreCase) &&
                map.ClockRate == clockRate &&
                (map.ChannelCount ?? 1) == (channelCount ?? 1))
            {
                return payloadType;
            }
        }

        return null;
    }

    private static byte Assign(byte preferred, HashSet<byte> used)
    {
        if (used.Add(preferred))
        {
            return preferred;
        }

        for (byte candidate = 96; candidate <= 127; candidate++)
        {
            if (used.Add(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("The offer needs more payload types than the dynamic range holds.");
    }

    private SdesCryptoAttribute LocalCrypto(int tag, string suiteName, SdesCryptoSuite suite)
    {
        if (!localKeys.TryGetValue(suite, out SdesKeyParameter key))
        {
            key = SdesCrypto.Generate(suite);
            localKeys[suite] = key;
        }

        return new SdesCryptoAttribute(tag, suiteName, suite, [key], []);
    }

    private SdpConnectionData ConnectionFor(bool zeroAddress)
    {
        bool ipv6 = local.Address.AddressFamily == AddressFamily.InterNetworkV6;
        return new SdpConnectionData
        {
            AddressType = ipv6 ? SdpAddressType.IP6 : SdpAddressType.IP4,
            Address = zeroAddress ? (ipv6 ? "::" : "0.0.0.0") : local.Address.ToString()
        };
    }

    // RFC 3264 section 8: the o= version increases only when the description changes. Everything but the version
    // is the same for every description of the dialog, so a description written with the current version that
    // equals the last one is unchanged.
    private string Render(SdpMediaSection[] sections, SdpConnectionData connection, out ulong nextVersion)
    {
        string? last = localDescription;
        string text = Write(sections, connection, version);
        if (last is null || string.Equals(last, text, StringComparison.Ordinal))
        {
            nextVersion = version;
            return text;
        }

        nextVersion = version + 1;
        return Write(sections, connection, nextVersion);
    }

    private string Write(SdpMediaSection[] sections, SdpConnectionData connection, ulong sessionVersion)
    {
        var description = new SdpSessionDescription
        {
            Origin = string.Create(
                CultureInfo.InvariantCulture,
                $"{options.OriginUserName} {sessionId} {sessionVersion} IN {(local.Address.AddressFamily == AddressFamily.InterNetworkV6 ? "IP6" : "IP4")} {local.Address}"),
            SessionName = options.SessionName,
            Connection = connection,
            MediaSections = sections
        };

        var buffer = new ArrayBufferWriter<char>(512);
        SdpStatus status = Writer.TryWrite(description, buffer);
        if (status != SdpStatus.Success)
        {
            // Every section is built here from validated options and parsed offers, so this is a defect, not input.
            throw new InvalidOperationException($"The local description could not be written ({status}).");
        }

        return new string(buffer.WrittenSpan);
    }

    private void CommitLocal(string text, ulong nextVersion)
    {
        Volatile.Write(ref version, nextVersion);
        Volatile.Write(ref localDescription, text);
    }

    private static SdpSessionDescription Parse(string sdp)
    {
        SdpStatus status = Parser.TryParse(sdp, out SdpSessionDescription description);
        if (status != SdpStatus.Success)
        {
            throw new SipSdpException(SipSdpFailure.Malformed, $"The SDP does not parse ({status}).");
        }

        return description;
    }

    private static string CodecSignature(in SdpMediaSection localAudio, in SdpMediaSection remoteAudio)
    {
        var builder = new StringBuilder(128);
        Append(builder, localAudio);
        builder.Append('|');
        Append(builder, remoteAudio);
        return builder.ToString();

        static void Append(StringBuilder builder, in SdpMediaSection section)
        {
            ReadOnlySpan<SdpRtpMap> maps = section.RtpMaps.Span;
            foreach (byte payloadType in section.PayloadTypes.Span)
            {
                builder.Append(payloadType.ToString(CultureInfo.InvariantCulture)).Append('=');
                if (SdpAudioNegotiation.TryResolveRtpMap(maps, payloadType, out SdpRtpMap map))
                {
                    builder.Append(map.EncodingName.ToUpperInvariant()).Append('/').Append(map.ClockRate.ToString(CultureInfo.InvariantCulture))
                        .Append('/').Append((map.ChannelCount ?? 1).ToString(CultureInfo.InvariantCulture));
                }

                foreach (SdpFmtp fmtp in section.Fmtps.Span)
                {
                    if (fmtp.PayloadType == payloadType)
                    {
                        builder.Append(';').Append(fmtp.Parameters);
                    }
                }

                builder.Append(',');
            }
        }
    }

    private static bool HasAttribute(ReadOnlySpan<SdpAttribute> attributes, string name)
    {
        foreach (SdpAttribute attribute in attributes)
        {
            if (attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRtpProfile(string? protocol) =>
        protocol is not null &&
        (protocol.Equals("RTP/AVP", StringComparison.OrdinalIgnoreCase) ||
         protocol.Equals("RTP/SAVP", StringComparison.OrdinalIgnoreCase) ||
         protocol.Equals("RTP/AVPF", StringComparison.OrdinalIgnoreCase) ||
         protocol.Equals("RTP/SAVPF", StringComparison.OrdinalIgnoreCase));

    private static bool IsSecureProfile(string? protocol) =>
        protocol is not null &&
        (protocol.Equals("RTP/SAVP", StringComparison.OrdinalIgnoreCase) || protocol.Equals("RTP/SAVPF", StringComparison.OrdinalIgnoreCase));

    private static string Family(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";

    private static bool CanSend(SdpMediaDirection direction) => direction is SdpMediaDirection.SendRecv or SdpMediaDirection.SendOnly;

    private static bool CanReceive(SdpMediaDirection direction) => direction is SdpMediaDirection.SendRecv or SdpMediaDirection.RecvOnly;

    private static SdpMediaDirection Compose(bool send, bool receive) => (send, receive) switch
    {
        (true, true) => SdpMediaDirection.SendRecv,
        (true, false) => SdpMediaDirection.SendOnly,
        (false, true) => SdpMediaDirection.RecvOnly,
        _ => SdpMediaDirection.Inactive
    };

    private static SdpMediaDirection Intersect(SdpMediaDirection left, SdpMediaDirection right) =>
        Compose(CanSend(left) && CanSend(right), CanReceive(left) && CanReceive(right));

    private static SdpMediaDirection RemoveSend(SdpMediaDirection direction) => Compose(false, CanReceive(direction));

    private static SdpMediaDirection RemoveReceive(SdpMediaDirection direction) => Compose(CanSend(direction), false);

    private static SdpMediaDirection Reverse(SdpMediaDirection direction) => direction switch
    {
        SdpMediaDirection.SendOnly => SdpMediaDirection.RecvOnly,
        SdpMediaDirection.RecvOnly => SdpMediaDirection.SendOnly,
        _ => direction
    };

    private readonly record struct LocalFormats(byte[] PayloadTypes, SdpRtpMap[] RtpMaps, SdpFmtp[] Fmtps);

    private readonly record struct RemoteAddresses(IPEndPoint? Rtp, IPEndPoint? Rtcp, bool LegacyHold);

    private sealed record PendingOffer(
        SdpMediaSection Audio,
        IReadOnlyList<SdesCryptoAttribute> Crypto,
        bool OfferedMux,
        SdpMediaDirection Direction,
        bool ZeroAddress,
        Snapshot Before);

    /// <summary>The negotiator state a rollback returns to.</summary>
    private sealed record Snapshot(
        string? LocalDescription,
        ulong Version,
        PendingOffer? Pending,
        Negotiated? Current,
        StrongBox<SdpSessionDescription>? Remote,
        KeyValuePair<SdesCryptoSuite, SdesKeyParameter>[] Keys);

    private sealed record Accepted(SdpMediaSection Answer, SipNegotiatedMedia Media, string Signature);

    private sealed record Negotiated(
        SipNegotiatedMedia Media,
        int AudioIndex,
        SdpMediaSection LocalAudio,
        string CodecSignature,
        bool Removed);
}
