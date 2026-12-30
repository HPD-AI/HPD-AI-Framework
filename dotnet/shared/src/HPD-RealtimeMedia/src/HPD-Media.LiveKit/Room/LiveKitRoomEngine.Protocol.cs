using System.Text.Json;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Signal;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

internal sealed partial class LiveKitRoomEngine
{
    /// <summary>Processes the join response, then starts the loop (runs before the loop, on the joining caller).</summary>
    private async Task JoinAsync()
    {
        scope = LiveKitLog.RoomScope(logger, room.Name, room.Sid);
        JoinResponse join = JoinResponse;
        LiveKitLog.Joined(logger, room.Name, room.Sid, local.Identity, local.Sid, join.OtherParticipants.Count,
            join.ServerInfo?.Version ?? join.ServerVersion, join.ServerInfo?.Protocol ?? 0);
        identityBySid[local.Sid] = local.Identity;
        state = LiveKitRoomConnectionState.Connected;
        publishedState = state;
        Emit(new LiveKitConnectionStateChangedEvent(LiveKitRoomConnectionState.Connected, null));

        // Participants already in the room are reported as joins (Pipecat lesson), then subscribed as selected.
        foreach (ParticipantInfo other in join.OtherParticipants)
        {
            if (other.State == ParticipantInfo.Types.State.Disconnected || string.Equals(other.Identity, local.Identity, StringComparison.Ordinal))
            {
                continue;
            }

            AddParticipant(LiveKitModelMapping.ToParticipantInfo(other), alreadyPresent: true);
        }

        PublishParticipants();
        await ReconcileSubscriptionsAsync().ConfigureAwait(false);

        // The first offer: the data channel section when data is on (its channels open once SCTP is up); otherwise one
        // receive slot, because an offer needs an m-line and the server removes a participant whose transport does not
        // connect within a minute.
        if (options.Data)
        {
            int protocol = join.ServerInfo?.Protocol ?? 0;
            if (protocol is > 0 and < 18)
            {
                LiveKitLog.DataOldServer(logger, protocol);
            }

            OpenDataChannels(peer);
            peer.RequestNegotiation();
        }
        else
        {
            peer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.RecvOnly });
        }

        StartLoop();
    }

    // ---- signal responses ----

    private async ValueTask OnSignalAsync(SignalResponse message)
    {
        if (state == LiveKitRoomConnectionState.Disconnected)
        {
            return;
        }

        switch (message.MessageCase)
        {
            case SignalResponse.MessageOneofCase.Answer:
                await OnAnswerAsync(message.Answer!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.Offer:
                await OnRemoteOfferAsync(message.Offer!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.Trickle:
                await OnTrickleAsync(message.Trickle!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.Update:
                await OnParticipantUpdateAsync(message.Update!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.TrackPublished:
                await OnTrackPublishedAsync(message.TrackPublished!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.TrackUnpublished:
                await OnTrackUnpublishedAsync(message.TrackUnpublished!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.Leave:
                await OnServerLeaveAsync(message.Leave!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.Mute:
                OnServerMute(message.Mute!);
                break;
            case SignalResponse.MessageOneofCase.SpeakersChanged:
                OnSpeakersChanged(message.SpeakersChanged!);
                break;
            case SignalResponse.MessageOneofCase.RoomUpdate:
                room = LiveKitModelMapping.ToRoomInfo(message.RoomUpdate!.Room);
                publishedRoom = room;
                Emit(new LiveKitRoomUpdatedEvent(room));
                break;
            case SignalResponse.MessageOneofCase.ConnectionQuality:
                OnConnectionQuality(message.ConnectionQuality!);
                break;
            case SignalResponse.MessageOneofCase.SubscriptionPermissionUpdate:
                OnPermissionUpdate(message.SubscriptionPermissionUpdate!);
                break;
            case SignalResponse.MessageOneofCase.RefreshToken:
                refreshedToken = message.RefreshToken;
                LiveKitLog.TokenRefreshed(logger);
                Emit(new LiveKitTokenRefreshedEvent());
                break;
            case SignalResponse.MessageOneofCase.SubscriptionResponse:
                OnSubscriptionResponse(message.SubscriptionResponse!);
                break;
            case SignalResponse.MessageOneofCase.RequestResponse:
                await OnRequestResponseAsync(message.RequestResponse!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.MediaSectionsRequirement:
                OnMediaSectionsRequirement(message.MediaSectionsRequirement!);
                break;
            case SignalResponse.MessageOneofCase.RoomMoved:
                await OnRoomMovedAsync(message.RoomMoved!).ConfigureAwait(false);
                break;
            case SignalResponse.MessageOneofCase.StreamStateUpdate:
                OnStreamState(message.StreamStateUpdate!);
                break;
            case SignalResponse.MessageOneofCase.SubscribedQualityUpdate:
                OnSubscribedQualities(message.SubscribedQualityUpdate!);
                break;
            case SignalResponse.MessageOneofCase.TrackSubscribed:
                // The server bound the track to its m-line; the answer's mid_to_track_id already mapped it.
                break;
            default:
                LiveKitLog.UnexpectedSignal(logger, message.MessageCase.ToString());
                break;
        }
    }

    // ---- negotiation ----

    private async ValueTask OfferAsync()
    {
        if (!CanNegotiate || peer.NegotiationState != WebRtcNegotiationState.Stable)
        {
            return;
        }

        WebRtcLocalOffer offer;
        try
        {
            offer = await peer.CreateOfferAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException exception)
        {
            // Another negotiation is outstanding; the peer connection asks again when it ends.
            LiveKitLog.NegotiationFailed(logger, exception.Message);
            return;
        }

        lastOffer = new SessionDescription { Type = "offer", Sdp = offer.Description.Sdp, Id = (uint)offer.OfferId };
        await signal.SendAsync(new SignalRequest { Offer = lastOffer }).ConfigureAwait(false);
        LiveKitLog.OfferSent(logger, offer.OfferId, peer.Transceivers.Count);
    }

    /// <summary>
    /// Gets a value indicating whether offers may be sent: while joined, and while a recovery attempt's signal connection is
    /// current (its ICE restart, or the new peer connection's negotiation).
    /// </summary>
    private bool CanNegotiate => state == LiveKitRoomConnectionState.Connected || recovery?.Current?.Settling == true;

    private async ValueTask OnAnswerAsync(SessionDescription answer)
    {
        WebRtcSessionStatus status = await peer.SetRemoteAnswerAsync(answer.Sdp, answer.Id).ConfigureAwait(false);
        switch (status)
        {
            case WebRtcSessionStatus.Success:
                lastAnswer = answer;
                ApplyTrackMapping(answer.MidToTrackId);
                LiveKitLog.AnswerApplied(logger, answer.Id, answer.MidToTrackId.Count);
                foreach (LocalTrackState local in localTracks.Values)
                {
                    // A negotiation can change which encodings are sent (an answer without simulcast keeps the largest alone).
                    ApplyQualities(local);
                    CompletePublishWhenReady(local);
                }

                if (recovery?.Current is { Settling: true, Kind: LiveKitReconnectKind.Resume } resuming && answer.Id == resuming.RestartOfferId)
                {
                    resuming.RestartAnswered = true;
                }

                await CheckSettledAsync().ConfigureAwait(false);
                break;
            case WebRtcSessionStatus.StaleAnswer or WebRtcSessionStatus.DuplicateAnswer or WebRtcSessionStatus.InvalidState:
                LiveKitLog.AnswerIgnored(logger, answer.Id, status);
                break;
            default:
                await EndAsync(new LiveKitRoomDisconnect(LiveKitRoomDisconnectKind.ProtocolError, LiveKitDisconnectReason.Unknown, null,
                    $"The server's answer {answer.Id} could not be applied ({status}).")).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Answers an offer from the server (the single peer connection mode never sends one, but older paths may).</summary>
    private async ValueTask OnRemoteOfferAsync(SessionDescription offer)
    {
        WebRtcRemoteOfferResult result = await peer.SetRemoteOfferAsync(offer.Sdp).ConfigureAwait(false);
        if (result.Status != WebRtcSessionStatus.Success)
        {
            LiveKitLog.AnswerIgnored(logger, offer.Id, result.Status);
            return;
        }

        foreach (WebRtcTransceiver added in result.Added)
        {
            if (added.CanAccept)
            {
                added.Direction = SdpMediaDirection.RecvOnly;
            }
        }

        WebRtcSessionDescription answer = await peer.CreateAnswerAsync().ConfigureAwait(false);
        lastAnswer = new SessionDescription { Type = "answer", Sdp = answer.Sdp, Id = offer.Id };
        await signal.SendAsync(new SignalRequest { Answer = lastAnswer }).ConfigureAwait(false);
        ApplyTrackMapping(offer.MidToTrackId);
        LiveKitLog.RemoteOfferAnswered(logger, offer.Id);
    }

    private void OnMediaSectionsRequirement(MediaSectionsRequirement requirement)
    {
        LiveKitLog.MediaSectionsRequired(logger, requirement.NumAudios, requirement.NumVideos);
        // Each added transceiver asks for negotiation; requests made while an offer is outstanding are coalesced into one
        // offer when it is answered. A requirement of 0/0 asks for a re-offer as it is.
        for (uint i = 0; i < requirement.NumAudios; i++)
        {
            peer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio, Direction = SdpMediaDirection.RecvOnly });
        }

        for (uint i = 0; i < requirement.NumVideos; i++)
        {
            peer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Video, Direction = SdpMediaDirection.RecvOnly });
        }

        if (requirement is { NumAudios: 0, NumVideos: 0 })
        {
            peer.RequestNegotiation();
        }
    }

    private async ValueTask OnTrickleAsync(TrickleRequest trickle)
    {
        LiveKitCandidateInit? init;
        try
        {
            init = JsonSerializer.Deserialize(trickle.CandidateInit, LiveKitJsonContext.Default.LiveKitCandidateInit);
        }
        catch (JsonException exception)
        {
            LiveKitLog.RemoteCandidateRejected(logger, $"not valid candidate JSON ({exception.Message})");
            return;
        }

        if (init is not null && init.Candidate.Length > 0)
        {
            try
            {
                await peer.AddRemoteCandidateAsync(new WebRtcIceCandidate
                {
                    Candidate = init.Candidate,
                    SdpMid = init.SdpMid,
                    SdpMLineIndex = init.SdpMLineIndex,
                    UsernameFragment = init.UsernameFragment
                }).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                LiveKitLog.RemoteCandidateRejected(logger, exception.Message);
            }
        }

        if (trickle.Final)
        {
            await peer.EndRemoteCandidatesAsync().ConfigureAwait(false);
        }
    }

    // ---- peer connection events ----

    private async ValueTask OnPeerEventAsync(WebRtcPeerConnectionEvent next)
    {
        if (state == LiveKitRoomConnectionState.Disconnected)
        {
            return;
        }

        switch (next.Kind)
        {
            case WebRtcPeerConnectionEventKind.NegotiationNeeded:
                await OfferAsync().ConfigureAwait(false);
                break;
            case WebRtcPeerConnectionEventKind.LocalCandidate when !string.IsNullOrEmpty(next.Candidate.Candidate):
                string json = JsonSerializer.Serialize(new LiveKitCandidateInit
                {
                    Candidate = next.Candidate.Candidate,
                    SdpMid = next.Candidate.SdpMid,
                    SdpMLineIndex = next.Candidate.SdpMLineIndex ?? 0,
                    UsernameFragment = next.Candidate.UsernameFragment
                }, LiveKitJsonContext.Default.LiveKitCandidateInit);
                await signal.SendAsync(new SignalRequest
                {
                    Trickle = new TrickleRequest { CandidateInit = json, Target = SignalTarget.Publisher }
                }).ConfigureAwait(false);
                break;
            case WebRtcPeerConnectionEventKind.Connected or WebRtcPeerConnectionEventKind.Reconnected or WebRtcPeerConnectionEventKind.Disconnected
                or WebRtcPeerConnectionEventKind.Failed or WebRtcPeerConnectionEventKind.IceRestartCompleted or WebRtcPeerConnectionEventKind.IceRestartFailed
                or WebRtcPeerConnectionEventKind.RemoteClosed or WebRtcPeerConnectionEventKind.CircuitBreakerStopped:
                await OnMediaEventAsync(next).ConfigureAwait(false);
                break;
        }
    }

    // ---- participants ----

    private async ValueTask OnParticipantUpdateAsync(ParticipantUpdate update)
    {
        bool changed = false;
        foreach (ParticipantInfo raw in update.Participants)
        {
            changed |= MergeParticipant(raw);
        }

        if (changed)
        {
            PublishParticipants();
            await ReconcileSubscriptionsAsync().ConfigureAwait(false);
        }

        foreach (RemoteTrackState track in reshaped)
        {
            await SendSettingsAsync(track, paced: true).ConfigureAwait(false);
        }

        reshaped.Clear();
    }

    /// <summary>Video tracks whose shape the update in hand changed (loop state).</summary>
    private readonly List<RemoteTrackState> reshaped = [];

    /// <summary>
    /// Merges one participant update by identity: an older or equal version of the same participant id is dropped; a new
    /// participant id for a known identity is the same participant after its full rejoin; <c>DISCONNECTED</c> is a leave.
    /// </summary>
    /// <returns>Whether anything changed.</returns>
    private bool MergeParticipant(ParticipantInfo raw)
    {
        if (string.Equals(raw.Sid, local.Sid, StringComparison.Ordinal))
        {
            if (raw.Version > local.Version || local.Version == 0)
            {
                local = LiveKitModelMapping.ToParticipantInfo(raw);
                publishedLocal = local;
                Emit(new LiveKitLocalParticipantUpdatedEvent(local));
            }

            return false;
        }

        if (string.Equals(raw.Identity, local.Identity, StringComparison.Ordinal) || retiredSids.Contains(raw.Sid))
        {
            // Our own identity under another id is a replaced earlier session of ours; a retired id is a late update.
            return false;
        }

        bool leaving = raw.State == ParticipantInfo.Types.State.Disconnected;
        if (!participants.TryGetValue(raw.Identity, out RemoteParticipant? known))
        {
            if (leaving)
            {
                // The server batches the join of a participant that publishes nothing (livekit pkg/rtc/room.go
                // PushAndDequeueUpdates: only publishers and immediate changes are sent at once, the rest every 3 s), and a
                // departure inside that window replaces the queued join: this departure is the first the room hears of the
                // participant. It is reported as a leave (without a join), so a caller waiting for this identity, such as a
                // phone leg placed into the room, learns that and why it left. Its id is retired, so a repeat is dropped.
                retiredSids.Add(raw.Sid);
                if (raw.Identity.Length == 0)
                {
                    return false;
                }

                LiveKitParticipantInfo unseen = LiveKitModelMapping.ToParticipantInfo(raw);
                LiveKitLog.ParticipantLeft(logger, unseen.Identity, unseen.Sid, unseen.DisconnectReason);
                Emit(new LiveKitParticipantLeftEvent(unseen, unseen.DisconnectReason));
                return true;
            }

            AddParticipant(LiveKitModelMapping.ToParticipantInfo(raw), alreadyPresent: false);
            return true;
        }

        LiveKitParticipantInfo current = known.Info;
        if (!string.Equals(current.Sid, raw.Sid, StringComparison.Ordinal))
        {
            if (leaving)
            {
                // A leave of an id we never saw for this identity: the old one is retired by the rejoin below, or unknown.
                retiredSids.Add(raw.Sid);
                return false;
            }

            // The same identity with a new participant id: the participant rejoined.
            LiveKitParticipantInfo rejoined = LiveKitModelMapping.ToParticipantInfo(raw);
            retiredSids.Add(current.Sid);
            identityBySid.Remove(current.Sid);
            EndParticipantTracks(current.Identity, LiveKitTrackEndReason.ParticipantRejoined);
            known.Info = rejoined;
            identityBySid[rejoined.Sid] = rejoined.Identity;
            SyncRemoteTracks(rejoined);
            LiveKitLog.ParticipantRejoined(logger, rejoined.Identity, rejoined.Sid, current.Sid);
            Emit(new LiveKitParticipantRejoinedEvent(rejoined, current.Sid));
            return true;
        }

        // An older version is stale; an equal one is a repeat, except a leave (the server may report the departure at the
        // participant's last version).
        if (current.Version != 0 && (leaving ? raw.Version < current.Version : raw.Version <= current.Version))
        {
            LiveKitLog.ParticipantUpdateDropped(logger, raw.Identity, raw.Sid, raw.Version, current.Version);
            return false;
        }

        LiveKitParticipantInfo next = LiveKitModelMapping.ToParticipantInfo(raw);
        if (leaving)
        {
            participants.Remove(raw.Identity);
            identityBySid.Remove(raw.Sid);
            retiredSids.Add(raw.Sid);
            EndParticipantTracks(raw.Identity, LiveKitTrackEndReason.ParticipantLeft);
            LiveKitLog.ParticipantLeft(logger, next.Identity, next.Sid, next.DisconnectReason);
            Emit(new LiveKitParticipantLeftEvent(next, next.DisconnectReason));
            return true;
        }

        known.Info = next;
        SyncRemoteTracks(next);
        Emit(new LiveKitParticipantUpdatedEvent(next, current));
        return true;
    }

    /// <summary>The order remote tracks became known in (loop state).</summary>
    private long nextTrackOrder;

    private void AddParticipant(LiveKitParticipantInfo info, bool alreadyPresent)
    {
        participants[info.Identity] = new RemoteParticipant(info);
        identityBySid[info.Sid] = info.Identity;
        SyncRemoteTracks(info);
        LiveKitLog.ParticipantJoined(logger, info.Identity, info.Sid, info.Kind, alreadyPresent);
        Emit(new LiveKitParticipantJoinedEvent(info, alreadyPresent));
    }

    /// <summary>Brings the remote track table in line with a participant's track list.</summary>
    private void SyncRemoteTracks(LiveKitParticipantInfo info)
    {
        foreach (LiveKitTrackInfo track in info.Tracks)
        {
            if (track.Type is not (LiveKitTrackType.Audio or LiveKitTrackType.Video))
            {
                continue;
            }

            if (remoteTracks.TryGetValue(track.Sid, out RemoteTrackState? existing))
            {
                LiveKitTrackInfo before = existing.Info;
                existing.Info = track;
                existing.ParticipantSid = info.Sid;
                if (existing.Mapped is { } mapped)
                {
                    existing.Mapped = mapped with { Info = track };
                    PublishRemoteTracks();
                    if (before.Muted != track.Muted)
                    {
                        Emit(new LiveKitRemoteTrackMutedEvent(existing.Mapped));
                    }
                }

                // A limit of one side takes the other from the track's shape, which may have changed.
                if (existing is { IsVideo: true, Settings: not null } && (before.Width != track.Width || before.Height != track.Height))
                {
                    reshaped.Add(existing);
                }
            }
            else
            {
                remoteTracks[track.Sid] = new RemoteTrackState(info.Identity, info.Sid, track, ++nextTrackOrder);
            }
        }

        List<string>? gone = null;
        foreach ((string sid, RemoteTrackState track) in remoteTracks)
        {
            if (string.Equals(track.Identity, info.Identity, StringComparison.Ordinal) && info.FindTrack(sid) is null)
            {
                (gone ??= []).Add(sid);
            }
        }

        if (gone is not null)
        {
            foreach (string sid in gone)
            {
                EndRemoteTrack(sid, LiveKitTrackEndReason.Unpublished);
            }
        }
    }

    private void EndParticipantTracks(string identity, LiveKitTrackEndReason reason)
    {
        List<string>? ended = null;
        foreach ((string sid, RemoteTrackState track) in remoteTracks)
        {
            if (string.Equals(track.Identity, identity, StringComparison.Ordinal))
            {
                (ended ??= []).Add(sid);
            }
        }

        if (ended is not null)
        {
            foreach (string sid in ended)
            {
                EndRemoteTrack(sid, reason);
            }
        }
    }

    private void EndRemoteTrack(string trackSid, LiveKitTrackEndReason reason)
    {
        if (!remoteTracks.Remove(trackSid, out RemoteTrackState? track))
        {
            return;
        }

        ForgetSettings(track);

        if (track.Mapped is { } mapped)
        {
            LiveKitLog.RemoteTrackUnmapped(logger, trackSid, track.Identity, mapped.Mid, reason);
            Emit(new LiveKitRemoteTrackUnsubscribedEvent(mapped, reason));
            track.Mapped = null;
            PublishRemoteTracks();
        }
    }

    private void OnSpeakersChanged(SpeakersChanged changed)
    {
        var speakers = new LiveKitSpeaker[changed.Speakers.Count];
        for (int i = 0; i < speakers.Length; i++)
        {
            SpeakerInfo speaker = changed.Speakers[i];
            speakers[i] = new LiveKitSpeaker(speaker.Sid, IdentityOf(speaker.Sid), speaker.Level, speaker.Active);
        }

        Emit(new LiveKitActiveSpeakersChangedEvent(speakers));
    }

    private void OnConnectionQuality(ConnectionQualityUpdate update)
    {
        var qualities = new LiveKitParticipantQuality[update.Updates.Count];
        for (int i = 0; i < qualities.Length; i++)
        {
            ConnectionQualityInfo quality = update.Updates[i];
            qualities[i] = new LiveKitParticipantQuality(quality.ParticipantSid, IdentityOf(quality.ParticipantSid), (LiveKitConnectionQuality)quality.Quality, quality.Score);
        }

        Emit(new LiveKitConnectionQualityChangedEvent(qualities));
    }

    private string? IdentityOf(string participantSid) => identityBySid.GetValueOrDefault(participantSid);

    private void PublishParticipants()
    {
        var snapshot = new LiveKitParticipantInfo[participants.Count];
        int i = 0;
        foreach (RemoteParticipant participant in participants.Values)
        {
            snapshot[i++] = participant.Info;
        }

        publishedParticipants = snapshot;
    }
}
