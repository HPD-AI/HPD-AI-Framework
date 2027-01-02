using HPD.Media.LiveKit.Protocol;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

internal sealed partial class LiveKitRoomEngine
{
    // ---- subscriptions ----

    /// <summary>Replaces the subscriptions and applies them (on the loop).</summary>
    public ValueTask<bool> SetSubscriptionsAsync(LiveKitSubscriptions? value)
    {
        value?.Validate(options.PeerConnection.Codecs, nameof(value));
        return Run(async () =>
        {
            subscriptions = value ?? new LiveKitSubscriptions();
            await ReconcileSubscriptionsAsync().ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>Applies the selector again to every participant, and asks again for tracks whose subscription failed (on the loop).</summary>
    public ValueTask<bool> RefreshSubscriptionsAsync() => Run(async () =>
    {
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            track.Failed = false;
        }

        await ReconcileSubscriptionsAsync().ConfigureAwait(false);
        return true;
    });

    /// <summary>
    /// Subscribes to the tracks <see cref="LiveKitSubscriptions"/> takes: of selected participants, of a subscribed source,
    /// not encrypted and whose subscription has not failed; all of them, or with
    /// <see cref="LiveKitTrackSelection.FirstPerSource"/> one per participant and source (the one already subscribed while it
    /// is published, else the first the participant published). Every other track is unsubscribed. One
    /// <c>UpdateSubscription</c> per direction; a new video subscription is followed by its track settings.
    /// </summary>
    private async ValueTask ReconcileSubscriptionsAsync()
    {
        var subscribe = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var unsubscribe = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var selected = new Dictionary<(string Identity, bool Video), bool>();
        var started = new List<RemoteTrackState>();

        // The one track per participant and source: the subscribed one, else the earliest eligible one.
        var chosen = new Dictionary<(string Identity, LiveKitTrackSource Source, bool Video), RemoteTrackState>();
        var eligible = new HashSet<RemoteTrackState>();
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (!participants.TryGetValue(track.Identity, out RemoteParticipant? participant))
            {
                continue;
            }

            bool video = track.IsVideo;
            LiveKitTrackSubscription? wants = video ? subscriptions.Video : subscriptions.Audio;
            if (wants is null)
            {
                continue;
            }

            if (!selected.TryGetValue((track.Identity, video), out bool isSelected))
            {
                isSelected = IsSelected(wants, participant.Info);
                selected[(track.Identity, video)] = isSelected;
            }

            if (!isSelected || !wants.Takes(track.Info.Source, video) || track.Failed)
            {
                continue;
            }

            if (track.Info.Encryption != LiveKitTrackEncryption.None)
            {
                if (!track.Refused)
                {
                    track.Refused = true;
                    LiveKitLog.EncryptedTrackRefused(logger, track.Info.Sid, track.Identity, track.Info.Encryption);
                    Emit(new LiveKitTrackRefusedEvent(track.Identity, track.Info, LiveKitTrackRefusal.Encrypted));
                }

                continue;
            }

            eligible.Add(track);
            var key = (track.Identity, track.Info.Source, video);
            if (!chosen.TryGetValue(key, out RemoteTrackState? best) ||
                (track.Subscribed && !best.Subscribed) ||
                (track.Subscribed == best.Subscribed && track.Order < best.Order))
            {
                chosen[key] = track;
            }
        }

        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            bool onePerSource = (track.IsVideo ? subscriptions.Video : subscriptions.Audio)?.Selection == LiveKitTrackSelection.FirstPerSource;
            bool wanted = onePerSource
                ? chosen.TryGetValue((track.Identity, track.Info.Source, track.IsVideo), out RemoteTrackState? pick) && ReferenceEquals(pick, track)
                : eligible.Contains(track);
            if (wanted == track.Subscribed)
            {
                continue;
            }

            track.Subscribed = wanted;
            if (track.IsVideo)
            {
                if (wanted)
                {
                    started.Add(track);
                }
                else
                {
                    // The next subscription starts disabled again.
                    ForgetSettings(track);
                }
            }

            Dictionary<string, List<string>> target = wanted ? subscribe : unsubscribe;
            if (!target.TryGetValue(track.ParticipantSid, out List<string>? sids))
            {
                target[track.ParticipantSid] = sids = [];
            }

            sids.Add(track.Info.Sid);
            if (!wanted && track.Mapped is { } mapped)
            {
                LiveKitLog.RemoteTrackUnmapped(logger, track.Info.Sid, track.Identity, mapped.Mid, LiveKitTrackEndReason.Unsubscribed);
                Hold(new LiveKitRemoteTrackUnsubscribedEvent(mapped, LiveKitTrackEndReason.Unsubscribed));
                track.Mapped = null;
            }
        }

        PublishRoom();
        await SendSubscriptionAsync(subscribe, true).ConfigureAwait(false);
        await SendSubscriptionAsync(unsubscribe, false).ConfigureAwait(false);
        foreach (RemoteTrackState track in started)
        {
            await SendSettingsAsync(track, paced: false).ConfigureAwait(false);
        }

        // Tracks the latest answer already carries (they may be known only now) start arriving.
        foreach ((string mid, string trackSid) in midToTrack)
        {
            if (remoteTracks.TryGetValue(trackSid, out RemoteTrackState? track) && track.Mapped is null && track.Subscribed)
            {
                MapTrack(track, mid);
            }
        }

        PublishRoom();
    }

    private async ValueTask SendSubscriptionAsync(Dictionary<string, List<string>> byParticipant, bool subscribe)
    {
        if (byParticipant.Count == 0)
        {
            return;
        }

        var update = new UpdateSubscription { Subscribe = subscribe };
        foreach ((string participantSid, List<string> trackSids) in byParticipant)
        {
            update.TrackSids.AddRange(trackSids);
            var tracks = new ParticipantTracks { ParticipantSid = participantSid };
            tracks.TrackSids.AddRange(trackSids);
            update.ParticipantTracks.Add(tracks);
        }

        LiveKitLog.SubscriptionUpdated(logger, subscribe ? "subscribing to" : "unsubscribing from", update.TrackSids.Count);
        bool sent = await signal.SendAsync(new SignalRequest { Subscription = update }).ConfigureAwait(false);
        if (!sent && !subscribe && state == LiveKitRoomConnectionState.Reconnecting)
        {
            // A resume reports the subscribed tracks; the ones dropped meanwhile are unsubscribed once it is back.
            foreach ((string participantSid, List<string> trackSids) in byParticipant)
            {
                if (!unsentUnsubscribes.TryGetValue(participantSid, out HashSet<string>? pending))
                {
                    unsentUnsubscribes[participantSid] = pending = new HashSet<string>(StringComparer.Ordinal);
                }

                pending.UnionWith(trackSids);
            }
        }
    }

    private bool IsSelected(LiveKitTrackSubscription subscription, LiveKitParticipantInfo participant)
    {
        try
        {
            return subscription.Participants(participant);
        }
        catch (Exception exception)
        {
            LiveKitLog.SelectionFailed(logger, participant.Identity, exception);
            return false;
        }
    }

    /// <summary>
    /// Applies the <c>mid_to_track_id</c> of an answer: tracks whose m-line now carries something else (or nothing) stop
    /// arriving; tracks newly carried start, with the m-line's remote SSRCs routed to its stream.
    /// </summary>
    private void ApplyTrackMapping(Dictionary<string, string> mapping)
    {
        midToTrack = new Dictionary<string, string>(mapping, StringComparer.Ordinal);
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (track.Mapped is not { } mapped)
            {
                continue;
            }

            if (!mapping.TryGetValue(mapped.Mid, out string? carried) || !string.Equals(carried, track.Info.Sid, StringComparison.Ordinal))
            {
                LiveKitTrackEndReason reason = carried is null ? LiveKitTrackEndReason.Unsubscribed : LiveKitTrackEndReason.Replaced;
                LiveKitLog.RemoteTrackUnmapped(logger, track.Info.Sid, track.Identity, mapped.Mid, reason);
                Hold(new LiveKitRemoteTrackUnsubscribedEvent(mapped, reason));
                track.Mapped = null;
            }
        }

        foreach ((string mid, string trackSid) in mapping)
        {
            if (remoteTracks.TryGetValue(trackSid, out RemoteTrackState? track))
            {
                if (track.Mapped is null)
                {
                    MapTrack(track, mid);
                }
                else if (!SameSsrcs(track.Ssrcs, track.Mapped.Transceiver))
                {
                    // The server sends the track with a new SSRC on the same m-line (it restarts its forwarding after a
                    // resume): a receiver bound to the old SSRC would drop the new one, so the track is subscribed again.
                    LiveKitRemoteTrack restarted = track.Mapped;
                    LiveKitLog.RemoteTrackUnmapped(logger, track.Info.Sid, track.Identity, restarted.Mid, LiveKitTrackEndReason.Restarted);
                    Hold(new LiveKitRemoteTrackUnsubscribedEvent(restarted, LiveKitTrackEndReason.Restarted));
                    track.Mapped = null;
                    MapTrack(track, mid);
                }
            }
        }

        PublishRoom();
    }

    private void MapTrack(RemoteTrackState track, string mid)
    {
        WebRtcTransceiver? transceiver = null;
        foreach (WebRtcTransceiver candidate in peer.Transceivers)
        {
            if (string.Equals(candidate.Mid, mid, StringComparison.Ordinal))
            {
                transceiver = candidate;
                break;
            }
        }

        if (transceiver is null || transceiver.IsStopped)
        {
            return;
        }

        RouteSsrcs(transceiver);
        track.Ssrcs = MediaSsrcs(transceiver.Negotiation);
        track.Mapped = new LiveKitRemoteTrack(track.Identity, track.ParticipantSid, track.Info, transceiver);
        LiveKitLog.RemoteTrackMapped(logger, track.Info.Sid, track.Identity, mid);
        Hold(new LiveKitRemoteTrackSubscribedEvent(track.Mapped));
    }

    /// <summary>Whether the m-line's latest negotiation names the SSRCs the track was mapped with (an empty list names none to compare).</summary>
    private static bool SameSsrcs(uint[] mapped, WebRtcTransceiver transceiver)
    {
        uint[] current = MediaSsrcs(transceiver.Negotiation);
        return current.Length == 0 || current.AsSpan().SequenceEqual(mapped);
    }

    /// <summary>The media SSRCs a negotiation names: an RTX SSRC is no media source and is never routed to a track (RFC 4588).</summary>
    private static uint[] MediaSsrcs(WebRtcTransceiverNegotiation? negotiation)
    {
        if (negotiation is null)
        {
            return [];
        }

        ReadOnlySpan<RtpRemoteSource> sources = negotiation.RemoteSources.Span;
        uint[] ssrcs = new uint[sources.Length];
        for (int i = 0; i < sources.Length; i++)
        {
            ssrcs[i] = sources[i].Ssrc;
        }

        return ssrcs;
    }

    /// <summary>Routes the SSRCs the answer names on the m-line to its stream, so a reused m-line never keeps an old SSRC.</summary>
    private void RouteSsrcs(WebRtcTransceiver transceiver)
    {
        if (transceiver.Negotiation is not { } negotiation)
        {
            return;
        }

        foreach (RtpRemoteSource source in negotiation.RemoteSources.Span)
        {
            peer.MapRemoteSsrc(source.Ssrc, transceiver.Mid);
        }
    }

    private void OnSubscriptionResponse(SubscriptionResponse response)
    {
        var error = (LiveKitSubscriptionError)response.Err;
        string? identity = remoteTracks.TryGetValue(response.TrackSid, out RemoteTrackState? track) ? track.Identity : null;
        if (track is not null)
        {
            // The server dropped the request; it is asked again only by a refresh, so a failing track is not retried with
            // every participant update.
            track.Subscribed = false;
            track.Failed = true;

            // Asked again, it is a new subscription, which starts disabled.
            ForgetSettings(track);
        }

        LiveKitLog.SubscriptionFailed(logger, response.TrackSid, error);
        Emit(new LiveKitSubscriptionFailedEvent(identity, response.TrackSid, error));
    }

    private void OnPermissionUpdate(SubscriptionPermissionUpdate update)
    {
        LiveKitLog.PermissionChanged(logger, update.TrackSid, update.Allowed);
        Emit(new LiveKitSubscriptionPermissionChangedEvent(update.ParticipantSid, IdentityOf(update.ParticipantSid), update.TrackSid, update.Allowed));
    }

    private void PublishRemoteTracks()
    {
        var snapshot = new List<LiveKitRemoteTrack>();
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (track.Mapped is { } mapped)
            {
                snapshot.Add(mapped);
            }
        }

        publishedRemoteTracks = snapshot.ToArray();
    }

    // ---- publishing ----

    /// <summary>
    /// Publishes a track: <c>AddTrackRequest</c> and a send-only transceiver whose <c>a=msid</c> track id is the cid, then a
    /// re-offer; completes on the server's <c>TrackPublishedResponse</c>. A video track is declared with one size and the one
    /// codec it is then sent with: the server releases a track whose media has a codec it was not told of.
    /// </summary>
    public async Task<LiveKitLocalTrack> PublishAsync(LiveKitTrackOptions trackOptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trackOptions);
        trackOptions.Validate();
        var video = trackOptions as LiveKitVideoTrackOptions;
        IReadOnlyList<RtpCodecCapability>? preferred = trackOptions.Codecs;
        RtpCodecCapability[]? backup = null;
        if (video is not null)
        {
            (preferred, backup) = ChooseVideoCodecs(video);
        }

        Task<LiveKitLocalTrack> published = await InvokeAsync(async () =>
        {
            string cid = trackOptions.Cid ?? "hpd-" + Guid.NewGuid().ToString("N");
            if (localTracks.ContainsKey(cid))
            {
                throw new ArgumentException($"A track with cid '{cid}' is already published.", nameof(trackOptions));
            }

            var request = new AddTrackRequest
            {
                Cid = cid,
                Name = trackOptions.Name,
                Type = video is null ? TrackType.Audio : TrackType.Video,
                Source = LiveKitModelMapping.ToProto(trackOptions.Source),
                Muted = trackOptions.Muted,
                Stream = trackOptions.StreamId ?? "",
                Encryption = Encryption.Types.Type.None
            };
            if (video is null)
            {
                request.DisableDtx = !trackOptions.Dtx;
                request.Stereo = trackOptions.Stereo;
                request.DisableRed = true;
                if (!trackOptions.Dtx)
                {
                    request.AudioFeatures.Add(AudioTrackFeature.TfNoDtx);
                }

                if (trackOptions.Stereo)
                {
                    request.AudioFeatures.Add(AudioTrackFeature.TfStereo);
                }
            }
            else
            {
                request.Width = (uint)video.Sizes[^1].Width;
                request.Height = (uint)video.Sizes[^1].Height;
                for (int i = 0; i < video.Sizes.Count; i++)
                {
                    LiveKitVideoSize size = video.Sizes[i];
                    request.Layers.Add(new VideoLayer
                    {
                        Quality = LayerQuality(i, video.Sizes.Count),
                        Width = (uint)size.Width,
                        Height = (uint)size.Height,
                        Bitrate = (uint)(size.Bitrate ?? 0)
                    });
                }

                var codec = new SimulcastCodec { Codec = CodecName(preferred![0]), Cid = cid };
                if (HasLayeredDefault(preferred[0]))
                {
                    // The server takes these codecs to hold every size in one stream unless it is told that each size has its own.
                    codec.VideoLayerMode = VideoLayer.Types.Mode.OneSpatialLayerPerStream;
                }

                request.SimulcastCodecs.Add(codec);
                if (backup is not null)
                {
                    // Named without an id: it is published only when the server asks for it. The policy of the request stays the default:
                    // the server moves every viewer to it where it can, and else asks for both.
                    request.SimulcastCodecs.Add(new SimulcastCodec { Codec = CodecName(backup[0]) });
                }
            }

            var init = new WebRtcTransceiverInit
            {
                Kind = video is null ? RtpMediaKind.Audio : RtpMediaKind.Video,
                Direction = SdpMediaDirection.SendOnly,
                TrackId = cid,
                StreamIds = [trackOptions.StreamId ?? cid],
                SendEncodings = video is null ? null : SendEncodings(video.Sizes)
            };
            WebRtcTransceiver transceiver = peer.AddTransceiver(init);
            if (preferred is not null)
            {
                transceiver.SetCodecPreferences(preferred);
            }

            LiveKitTrackType kind = video is null ? LiveKitTrackType.Audio : LiveKitTrackType.Video;
            var track = new LiveKitLocalTrack(cid, trackOptions.Name, kind, trackOptions.Source, transceiver) { Muted = trackOptions.Muted };
            var pending = new LocalTrackState(track, request, init, preferred, backup) { Pending = new TaskCompletionSource<LiveKitLocalTrack>(TaskCreationOptions.RunContinuationsAsynchronously) };
            localTracks[cid] = pending;
            pending.Timer = options.TimeProvider.CreateTimer(static state =>
            {
                var (engine, timedOut) = ((LiveKitRoomEngine, LocalTrackState))state!;
                engine.Post(new PublishTimeoutInput(timedOut));
            }, (this, pending), options.PublishTimeout, Timeout.InfiniteTimeSpan);
            LiveKitLog.PublishRequested(logger, cid, trackOptions.Name);
            PublishTracks();

            // The request goes out before the offer that carries the m-line (the transceiver's negotiation request is
            // processed after this command), so the server knows the cid when it matches the m-line.
            await signal.SendAsync(new SignalRequest { AddTrack = request }).ConfigureAwait(false);
            return pending.Pending.Task;
        }, cancellationToken, whenConnected: true).ConfigureAwait(false);
        return await published.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // The formats of the first codec the track may use and the room takes: the one it is declared with and sent with. When the room
    // takes none of them the server is asked all the same, and says so. Beside one that not every viewer reads, VP8 as the backup.
    private (RtpCodecCapability[] First, RtpCodecCapability[]? Backup) ChooseVideoCodecs(LiveKitVideoTrackOptions video)
    {
        IReadOnlyList<RtpCodecCapability> codecs = video.Codecs ?? options.PeerConnection.Codecs.Video ?? [];
        string? first = (codecs.FirstOrDefault(codec => IsSendable(codec) && IsTaken(codec)) ?? codecs.FirstOrDefault(IsSendable))?.MimeType;
        if (first is null)
        {
            throw new ArgumentException("Publishing video needs video codecs in the peer connection's options.", nameof(video));
        }

        RtpCodecCapability[] chosen = Only(first);
        RtpCodecCapability? vp8 = video.HasBackup && HasLayeredDefault(chosen[0]) ? codecs.FirstOrDefault(codec => IsVp8(codec) && IsSendable(codec) && IsTaken(codec)) : null;
        return (chosen, vp8 is null ? null : Only(vp8.MimeType));

        // The codec first, then the retransmissions, whatever the order they were given in.
        RtpCodecCapability[] Only(string mime) =>
        [
            .. codecs.Where(codec => string.Equals(codec.MimeType, mime, StringComparison.OrdinalIgnoreCase)),
            .. codecs.Where(IsRetransmission)
        ];

        static bool IsVp8(RtpCodecCapability codec) => codec.MimeType.Equals("video/VP8", StringComparison.OrdinalIgnoreCase);

        static bool IsRetransmission(RtpCodecCapability codec) => codec.MimeType.EndsWith("/rtx", StringComparison.OrdinalIgnoreCase);

        static bool IsSendable(RtpCodecCapability codec) => codec.CanEncode && !IsRetransmission(codec);

        bool IsTaken(RtpCodecCapability codec)
        {
            List<Codec> enabled = JoinResponse.EnabledPublishCodecs;
            return (enabled.Count == 0 || enabled.Exists(one => string.Equals(one.Mime, codec.MimeType, StringComparison.OrdinalIgnoreCase))) &&
                (!HasLayeredDefault(codec) || TakesSizesApart(JoinResponse.ServerInfo?.Version ?? JoinResponse.ServerVersion));
        }
    }

    // VP9 and AV1, which can hold several sizes in one stream.
    private static bool HasLayeredDefault(RtpCodecCapability codec) =>
        codec.MimeType.Equals("video/VP9", StringComparison.OrdinalIgnoreCase) || codec.MimeType.Equals("video/AV1", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a server takes VP9 and AV1 in one stream for each size: one after 1.13.6 does. One that does not say its version is taken for
    /// an older one.
    /// </summary>
    internal static bool TakesSizesApart(string? version)
    {
        int end = version?.IndexOfAny(['-', '+']) ?? -1;
        return Version.TryParse(end < 0 ? version : version![..end], out Version? parsed) && parsed > new Version(1, 13, 6);
    }

    // A track of one size says it is high; of two, low and medium; of three, all of them: the server takes the qualities
    // it is told of, in this order, as the sizes of the rids in the offer.
    private static VideoQuality LayerQuality(int index, int count) => count == 1 ? VideoQuality.High : (VideoQuality)index;

    // The encodings of the sizes, in the order of the layers; one size is sent without a rid. No maximum is set: the
    // allocator takes each size's from the pipeline.
    private static RtpEncodingParameters[]? SendEncodings(IReadOnlyList<LiveKitVideoSize> sizes)
    {
        if (sizes.Count == 1)
        {
            return sizes[0].ScaleResolutionDownBy > 1 ? [new RtpEncodingParameters { ScaleResolutionDownBy = sizes[0].ScaleResolutionDownBy }] : null;
        }

        string[] rids = ["q", "h", "f"];
        var encodings = new RtpEncodingParameters[sizes.Count];
        for (int i = 0; i < encodings.Length; i++)
        {
            encodings[i] = new RtpEncodingParameters { Rid = rids[i], ScaleResolutionDownBy = sizes[i].ScaleResolutionDownBy };
        }

        return encodings;
    }

    private async ValueTask OnSubscribedQualitiesAsync(SubscribedQualityUpdate update)
    {
        LocalTrackState? state = null;
        foreach (LocalTrackState candidate in localTracks.Values)
        {
            if (string.Equals(candidate.Track.Info?.Sid, update.TrackSid, StringComparison.Ordinal))
            {
                state = candidate;
                break;
            }
        }

        // The server names a track only after it told this side the track's id, on this same connection: an id that is not
        // there belongs to a track that is gone.
        if (state is null || state.Track.Kind != LiveKitTrackType.Video)
        {
            LiveKitLog.SubscribedQualitiesIgnored(logger, update.TrackSid);
            return;
        }

        // The server names the codec it takes the track in; any other than the backup is that one.
        int qualities = 0;
        int backup = 0;
        foreach (SubscribedCodec codec in update.SubscribedCodecs)
        {
            if (state.BackupCodecs is { } codecs && codec.Codec[(codec.Codec.IndexOf('/') + 1)..].Equals(CodecName(codecs[0]), StringComparison.OrdinalIgnoreCase))
            {
                backup |= Enabled(codec.Qualities);
            }
            else
            {
                qualities |= Enabled(codec.Qualities);
            }
        }

        if (update.SubscribedCodecs.Count == 0)
        {
            qualities = Enabled(update.SubscribedQualities);
        }

        state.Qualities = qualities;
        state.BackupQualities = backup;
        LiveKitLog.SubscribedQualities(logger, update.TrackSid, qualities, backup);
        ApplyQualities(state);
        if (backup != 0 && state.Backup is null)
        {
            await PublishBackupAsync(state).ConfigureAwait(false);
        }

        static int Enabled(IEnumerable<SubscribedQuality> qualities)
        {
            int mask = 0;
            foreach (SubscribedQuality quality in qualities)
            {
                if (quality.Enabled && quality.Quality is >= VideoQuality.Low and <= VideoQuality.High)
                {
                    mask |= 1 << (int)quality.Quality;
                }
            }

            return mask;
        }
    }

    // Publishes the track's backup codec: a second m-line of the same track, in the same sizes, which the server knows by its id.
    private async ValueTask PublishBackupAsync(LocalTrackState state)
    {
        AddTrackRequest first = state.Request;
        string cid = first.Cid + "-backup";
        WebRtcTransceiver transceiver = peer.AddTransceiver(state.Init with { TrackId = cid });
        transceiver.SetCodecPreferences(state.BackupCodecs!);
        state.Backup = transceiver;
        var request = new AddTrackRequest
        {
            Cid = cid,
            Sid = state.Track.Sid,
            Name = first.Name,
            Type = first.Type,
            Source = first.Source,
            Width = first.Width,
            Height = first.Height,
            Muted = state.Track.Muted,
            Stream = first.Stream,
            Encryption = first.Encryption
        };
        request.Layers.AddRange(first.Layers);
        request.SimulcastCodecs.Add(new SimulcastCodec { Codec = CodecName(state.BackupCodecs![0]), Cid = cid });
        LiveKitLog.BackupPublished(logger, state.Track.Sid, request.SimulcastCodecs[0].Codec);
        await signal.SendAsync(new SignalRequest { AddTrack = request }).ConfigureAwait(false);
    }

    // Once an answer covers the backup's m-line, a media pipeline can start on its sender.
    private void CompleteBackupWhenReady(LocalTrackState state)
    {
        if (state.Backup is { Negotiation: not null } backup && state.Track.Backup is null)
        {
            state.Track.Backup = backup;
            Emit(new LiveKitLocalTrackBackupStartedEvent(state.Track));
        }
    }

    /// <summary>
    /// Whether the size of an encoding is asked for: it is when any quality the server maps to it is. The server takes the
    /// qualities of a track of <paramref name="count"/> sizes to mean the sizes in order, and a quality above the last size the last.
    /// </summary>
    internal static bool IsSizeWanted(int qualities, int encoding, int count)
    {
        for (int quality = 0; quality <= (int)VideoQuality.High; quality++)
        {
            if ((qualities & (1 << quality)) != 0 && Math.Min(quality, count - 1) == encoding)
            {
                return true;
            }
        }

        return false;
    }

    // Turns off the encodings nobody watches. A suspension stays through a negotiation, but which encodings are sent may
    // change with one, so this runs after each.
    private void ApplyQualities(LocalTrackState state)
    {
        if (state.Qualities is not { } qualities)
        {
            return;
        }

        int count = Turn(state.Track.Transceiver, qualities);
        if (state.Backup is { } backup)
        {
            Turn(backup, state.BackupQualities);
        }

        // Of the two together: what the source has to give.
        int either = qualities | state.BackupQualities;
        int largest = -1;
        for (int i = 0; i < count; i++)
        {
            largest = IsSizeWanted(either, i, count) ? i : largest;
        }

        SetWatched(state.Track, either != 0, largest);
    }

    // Turns each encoding of a transceiver on or off, and returns how many there are.
    private static int Turn(WebRtcTransceiver transceiver, int qualities)
    {
        RtpSender sender = transceiver.Sender;
        int count = sender.EncodingCount;

        // A peer that took no simulcast gets one stream, the largest size: it is sent while anything is asked for.
        bool lone = count > 1 && transceiver.Negotiation is { } negotiation &&
            SdpMediaNegotiator.SimulcastReceiveRids(negotiation.RemoteSection.Attributes.Span).Count == 0;
        for (int i = 0; i < count; i++)
        {
            sender.SetSuspended(new(i), RtpSuspendReason.NotWatched, !(lone ? qualities != 0 : IsSizeWanted(qualities, i, count)));
        }

        return count;
    }

    private void SetWatched(LiveKitLocalTrack track, bool watched, int largest = LiveKitLocalTrack.AllWatched)
    {
        // Every size and no word yet read the same: nothing changes between them.
        bool same = track.LargestWatched == largest || (largest != -1 && largest == track.LargestWatchedEncoding);
        if (track.IsWatched != watched || !same)
        {
            track.LargestWatched = largest;
            track.IsWatched = watched;
            Emit(new LiveKitLocalTrackWatchedChangedEvent(track, watched));
        }
    }

    private static string CodecName(RtpCodecCapability codec) => codec.MimeType[(codec.MimeType.IndexOf('/') + 1)..].ToLowerInvariant();

    /// <summary>Unpublishes a track: its transceiver stops and the next offer rejects its m-line.</summary>
    public Task UnpublishAsync(LiveKitLocalTrack track, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);
        return InvokeAsync(async () =>
        {
            if (!localTracks.TryGetValue(track.Cid, out LocalTrackState? state) || !ReferenceEquals(state.Track, track))
            {
                return false;
            }

            await RemoveLocalTrackAsync(state, byServer: false).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    /// <summary>Mutes or unmutes a published track (<c>MuteTrackRequest</c>).</summary>
    public Task SetMutedAsync(LiveKitLocalTrack track, bool muted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(track);
        return InvokeAsync(async () =>
        {
            if (!localTracks.TryGetValue(track.Cid, out LocalTrackState? state) || !ReferenceEquals(state.Track, track) || track.Info is null)
            {
                throw new InvalidOperationException("The track is not published.");
            }

            track.Muted = muted;
            LiveKitLog.TrackMuted(logger, track.Sid, muted, false);
            await signal.SendAsync(new SignalRequest { Mute = new MuteTrackRequest { Sid = track.Sid, Muted = muted } }).ConfigureAwait(false);
            return true;
        }, cancellationToken, whenConnected: true);
    }

    /// <summary>
    /// Sets who may subscribe to this side's tracks and sends it; it is sent again after every publish and unpublish, and
    /// when a lost session is recovered (so a change made meanwhile takes effect then).
    /// </summary>
    public Task SetPermissionsAsync(LiveKitSubscriptionPermissions? value, CancellationToken cancellationToken) => InvokeAsync(async () =>
    {
        permissions = value ?? LiveKitSubscriptionPermissions.Everyone;
        await SendPermissionsAsync().ConfigureAwait(false);
        return true;
    }, cancellationToken);

    private async ValueTask SendPermissionsAsync()
    {
        if (permissions is not { } current)
        {
            return;
        }

        var message = new SubscriptionPermission { AllParticipants = current.AllParticipants };
        if (!current.AllParticipants)
        {
            foreach (LiveKitTrackPermission grant in current.Grants)
            {
                var entry = new TrackPermission { ParticipantIdentity = grant.ParticipantIdentity, AllTracks = grant.AllTracks };
                if (!grant.AllTracks)
                {
                    foreach (string cid in grant.TrackCids)
                    {
                        if (localTracks.TryGetValue(cid, out LocalTrackState? track) && track.Track.Info is { } info)
                        {
                            entry.TrackSids.Add(info.Sid);
                        }
                    }
                }

                message.TrackPermissions.Add(entry);
            }
        }

        LiveKitLog.PermissionsSent(logger, message.AllParticipants, message.TrackPermissions.Count);
        await signal.SendAsync(new SignalRequest { SubscriptionPermission = message }).ConfigureAwait(false);
    }

    private async ValueTask OnTrackPublishedAsync(TrackPublishedResponse response)
    {
        if (!localTracks.TryGetValue(response.Cid, out LocalTrackState? state) || response.Track is null)
        {
            return;
        }

        LiveKitLocalTrack track = state.Track;
        track.Info = LiveKitModelMapping.ToTrackInfo(response.Track);
        state.Published = response.Track;
        LiveKitLog.Published(logger, track.Cid, track.Sid, track.Mid);
        PublishTracks();
        await SendPermissionsAsync().ConfigureAwait(false);
        CompletePublishWhenReady(state);
        await CheckSettledAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Completes a pending publish once the server published the track and an answer covering its m-line was applied, so a
    /// media pipeline can start on its sender at once. The server answers <c>AddTrackRequest</c> before it answers the offer
    /// that carries the m-line, so either can come last.
    /// </summary>
    private void CompletePublishWhenReady(LocalTrackState state)
    {
        if (state.Track.Info is null || state.Track.Transceiver.Negotiation is null)
        {
            return;
        }

        if (state.RepublishingFrom is { } previousSid)
        {
            // Published again by a full rejoin: reported when the rejoin completes.
            state.RepublishingFrom = null;
            LiveKitLog.TrackRepublished(logger, state.Track.Cid, state.Track.Sid, previousSid, state.Track.Mid);
            if (previousSid.Length > 0 && recovery?.Current is { } attempt)
            {
                attempt.Republished.Add((state.Track, previousSid));
            }
        }

        if (state.Pending is not { } pending)
        {
            return;
        }

        state.Timer?.Dispose();
        state.Timer = null;
        state.Pending = null;
        pending.TrySetResult(state.Track);
    }

    private async ValueTask OnTrackUnpublishedAsync(TrackUnpublishedResponse response)
    {
        foreach (LocalTrackState state in localTracks.Values)
        {
            if (string.Equals(state.Track.Info?.Sid, response.TrackSid, StringComparison.Ordinal))
            {
                await RemoveLocalTrackAsync(state, byServer: true).ConfigureAwait(false);
                Emit(new LiveKitLocalTrackUnpublishedEvent(state.Track));
                return;
            }
        }
    }

    private void OnServerMute(MuteTrackRequest mute)
    {
        foreach (LocalTrackState state in localTracks.Values)
        {
            if (string.Equals(state.Track.Info?.Sid, mute.Sid, StringComparison.Ordinal))
            {
                state.Track.Muted = mute.Muted;
                LiveKitLog.TrackMuted(logger, mute.Sid, mute.Muted, true);
                Emit(new LiveKitLocalTrackMutedEvent(state.Track, mute.Muted));
                return;
            }
        }
    }

    private async ValueTask OnRequestResponseAsync(RequestResponse response)
    {
        if (TryCompleteMetadataUpdate(response))
        {
            return;
        }

        if (response.Reason == RequestResponse.Types.Reason.Ok)
        {
            return;
        }

        var error = (LiveKitRequestError)response.Reason;
        string request = response.RequestCase.ToString();
        LiveKitLog.RequestFailed(logger, request, error, response.Message);
        if (response.AddTrack is { } addTrack && localTracks.TryGetValue(addTrack.Cid, out LocalTrackState? state) && state.Pending is { } pending)
        {
            state.Pending = null;
            await RemoveLocalTrackAsync(state, byServer: true).ConfigureAwait(false);
            LiveKitLog.PublishFailed(logger, addTrack.Cid, $"{error}: {response.Message}");
            pending.TrySetException(new LiveKitRequestException(error, $"The server refused to publish track '{addTrack.Cid}' ({error}): {response.Message}"));
            return;
        }

        if (response.AddTrack is { } again && localTracks.TryGetValue(again.Cid, out LocalTrackState? republishing) && republishing.RepublishingFrom is not null)
        {
            // The server refused the track a rejoin published again: it is gone, as if the server unpublished it.
            await RemoveLocalTrackAsync(republishing, byServer: true).ConfigureAwait(false);
            LiveKitLog.PublishFailed(logger, again.Cid, $"{error}: {response.Message}");
            Emit(new LiveKitLocalTrackUnpublishedEvent(republishing.Track));
            await CheckSettledAsync().ConfigureAwait(false);
            return;
        }

        Emit(new LiveKitRequestFailedEvent(request, error, response.Message));
    }

    private async ValueTask OnPublishTimeoutAsync(LocalTrackState state)
    {
        if (state.Pending is not { } pending || !localTracks.TryGetValue(state.Track.Cid, out LocalTrackState? current) || !ReferenceEquals(current, state))
        {
            return;
        }

        state.Pending = null;
        await RemoveLocalTrackAsync(state, byServer: false).ConfigureAwait(false);
        LiveKitLog.PublishFailed(logger, state.Track.Cid, state.Track.Info is null
            ? $"no track published response within {options.PublishTimeout.TotalSeconds:0.#} s"
            : $"the track's m-line was not negotiated within {options.PublishTimeout.TotalSeconds:0.#} s");
        pending.TrySetException(new TimeoutException($"Track '{state.Track.Cid}' was not published and negotiated within {options.PublishTimeout.TotalSeconds:0.#} s."));
    }

    private async ValueTask RemoveLocalTrackAsync(LocalTrackState state, bool byServer)
    {
        localTracks.Remove(state.Track.Cid);
        state.RepublishingFrom = null;
        state.Timer?.Dispose();
        state.Timer = null;
        state.Track.IsUnpublished = true;
        if (!state.Track.Transceiver.IsStopped)
        {
            state.Track.Transceiver.Stop();
        }

        if (state.Backup is { IsStopped: false } backup)
        {
            backup.Stop();
        }

        LiveKitLog.Unpublished(logger, state.Track.Sid, state.Track.Cid, byServer);
        PublishTracks();
        if (state.Track.Info is not null)
        {
            await SendPermissionsAsync().ConfigureAwait(false);
        }
    }

    private void PublishTracks()
    {
        var snapshot = new LiveKitLocalTrack[localTracks.Count];
        int i = 0;
        foreach (LocalTrackState state in localTracks.Values)
        {
            snapshot[i++] = state.Track;
        }

        publishedTracks = snapshot;
    }

    // ---- track settings ----

    /// <summary>The least time between two <c>UpdateTrackSettings</c> of one track: the server debounces them as much.</summary>
    internal static readonly TimeSpan SettingsSpacing = TimeSpan.FromMilliseconds(100);

    /// <summary>Stores what is wanted of a video track and sends it, at once or when the spacing allows.</summary>
    public Task SetTrackSettingsAsync(string trackSid, LiveKitTrackSettings settings, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(trackSid);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return InvokeAsync(async () =>
        {
            if (!remoteTracks.TryGetValue(trackSid, out RemoteTrackState? track))
            {
                return false;
            }

            if (!track.IsVideo)
            {
                throw new ArgumentException($"The track '{trackSid}' is an audio track; track settings are a video's.", nameof(trackSid));
            }

            if (track.Settings != settings)
            {
                track.Settings = settings;
                await SendSettingsAsync(track, paced: true).ConfigureAwait(false);
            }

            return true;
        }, cancellationToken);
    }

    // Sends the newest settings of a subscribed video track: always the whole state, since each message replaces the last.
    private async ValueTask SendSettingsAsync(RemoteTrackState track, bool paced)
    {
        if (!track.Subscribed || state == LiveKitRoomConnectionState.Disconnected)
        {
            return;
        }

        if (paced && track.SettingsSentAt is { } sent)
        {
            TimeSpan left = SettingsSpacing - options.TimeProvider.GetElapsedTime(sent);
            if (left > TimeSpan.Zero)
            {
                // The one that waits sends what is newest then.
                track.SettingsTimer ??= options.TimeProvider.CreateTimer(static boxed =>
                {
                    var (engine, due) = ((LiveKitRoomEngine, RemoteTrackState))boxed!;
                    engine.Post(new SettingsDueInput(due));
                }, (this, track), left, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        track.SettingsTimer?.Dispose();
        track.SettingsTimer = null;
        track.SettingsSentAt = options.TimeProvider.GetTimestamp();
        UpdateTrackSettings message = SettingsMessage(track.Info, track.Settings ?? LiveKitTrackSettings.Off);
        LiveKitLog.TrackSettingsSent(logger, track.Info.Sid, message.Disabled, message.Width, message.Height, message.Fps);
        await signal.SendAsync(new SignalRequest { TrackSetting = message }).ConfigureAwait(false);
    }

    // Without a limit the quality is HIGH, since an unset quality is the lowest; with one, both sides are given, since the
    // server picks by the width when there is one and by nothing else (livekit pkg/rtc/subscribedtrack.go).
    private static UpdateTrackSettings SettingsMessage(LiveKitTrackInfo track, LiveKitTrackSettings settings)
    {
        var message = new UpdateTrackSettings { Disabled = settings.Disabled };
        message.TrackSids.Add(track.Sid);
        if (settings.MaxFrameRate is { } frameRate)
        {
            message.Fps = (uint)Math.Clamp(Math.Ceiling(frameRate), 1, 120);
        }

        if (settings.MaxWidth is null && settings.MaxHeight is null)
        {
            message.Quality = VideoQuality.High;
            return message;
        }

        // A track whose shape the server does not say is taken for 16:9.
        double aspect = track is { Width: > 0, Height: > 0 } ? (double)track.Width / track.Height : 16.0 / 9;
        int width = settings.MaxWidth ?? (int)Math.Clamp(Math.Round(settings.MaxHeight!.Value * aspect), 1, 8192);
        int height = settings.MaxHeight ?? (int)Math.Clamp(Math.Round(width / aspect), 1, 8192);
        message.Width = (uint)width;
        message.Height = (uint)height;
        return message;
    }

    private ValueTask OnSettingsDueAsync(RemoteTrackState track)
    {
        track.SettingsTimer?.Dispose();
        track.SettingsTimer = null;
        return remoteTracks.TryGetValue(track.Info.Sid, out RemoteTrackState? current) && ReferenceEquals(current, track)
            ? SendSettingsAsync(track, paced: false)
            : ValueTask.CompletedTask;
    }

    /// <summary>A resume keeps only which tracks are disabled, so every subscribed video's settings are sent again.</summary>
    private async ValueTask ResendSettingsAsync()
    {
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (track.IsVideo && track.Subscribed)
            {
                await SendSettingsAsync(track, paced: false).ConfigureAwait(false);
            }
        }
    }

    private static void ForgetSettings(RemoteTrackState track)
    {
        track.SettingsTimer?.Dispose();
        track.SettingsTimer = null;
        track.SettingsSentAt = null;
        track.Settings = null;
    }

    private void OnStreamState(StreamStateUpdate update)
    {
        foreach (StreamStateInfo stream in update.StreamStates)
        {
            bool paused = stream.State == StreamState.Paused;
            LiveKitLog.StreamStateChanged(logger, stream.TrackSid, paused);
            Emit(new LiveKitTrackStreamStateChangedEvent(IdentityOf(stream.ParticipantSid), stream.TrackSid, paused));
        }
    }

    // ---- helpers ----

    private ValueTask<bool> Run(Func<ValueTask<bool>> action) => new(InvokeAsync(action, CancellationToken.None));
}
