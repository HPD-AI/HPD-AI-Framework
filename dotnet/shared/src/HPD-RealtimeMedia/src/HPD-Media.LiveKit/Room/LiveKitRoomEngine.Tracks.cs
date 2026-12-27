using HPD.Media.LiveKit.Protocol;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit;

internal sealed partial class LiveKitRoomEngine
{
    // ---- subscriptions ----

    /// <summary>Sets the selector and applies it (on the loop).</summary>
    public ValueTask<bool> SetSelectorAsync(Func<LiveKitParticipantInfo, bool>? value) => Run(async () =>
    {
        selector = value;
        await ReconcileSubscriptionsAsync().ConfigureAwait(false);
        return true;
    });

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
    /// Subscribes to the audio tracks of selected participants whose source is subscribed, that are not encrypted and whose
    /// subscription has not failed: all of them, or with <see cref="LiveKitAudioTrackSelection.FirstPerSource"/> one per
    /// participant and source (the one already subscribed while it is published, else the first the participant
    /// published). Every other track is unsubscribed. One <c>UpdateSubscription</c> per direction.
    /// </summary>
    private async ValueTask ReconcileSubscriptionsAsync()
    {
        var subscribe = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var unsubscribe = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var selected = new Dictionary<string, bool>(StringComparer.Ordinal);

        // The one track per participant and source: the subscribed one, else the earliest eligible one.
        bool onePerSource = options.AudioTrackSelection == LiveKitAudioTrackSelection.FirstPerSource;
        var chosen = new Dictionary<(string Identity, LiveKitTrackSource Source), RemoteTrackState>();
        var eligible = new HashSet<RemoteTrackState>();
        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            if (!participants.TryGetValue(track.Identity, out RemoteParticipant? participant))
            {
                continue;
            }

            if (!selected.TryGetValue(track.Identity, out bool isSelected))
            {
                isSelected = IsSelected(participant.Info);
                selected[track.Identity] = isSelected;
            }

            if (!isSelected || !IsSubscribedSource(track.Info.Source) || track.Failed)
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
            var key = (track.Identity, track.Info.Source);
            if (!chosen.TryGetValue(key, out RemoteTrackState? best) ||
                (track.Subscribed && !best.Subscribed) ||
                (track.Subscribed == best.Subscribed && track.Order < best.Order))
            {
                chosen[key] = track;
            }
        }

        foreach (RemoteTrackState track in remoteTracks.Values)
        {
            bool wanted = onePerSource
                ? chosen.TryGetValue((track.Identity, track.Info.Source), out RemoteTrackState? pick) && ReferenceEquals(pick, track)
                : eligible.Contains(track);
            if (wanted == track.Subscribed)
            {
                continue;
            }

            track.Subscribed = wanted;
            Dictionary<string, List<string>> target = wanted ? subscribe : unsubscribe;
            if (!target.TryGetValue(track.ParticipantSid, out List<string>? sids))
            {
                target[track.ParticipantSid] = sids = [];
            }

            sids.Add(track.Info.Sid);
            if (!wanted && track.Mapped is { } mapped)
            {
                LiveKitLog.RemoteTrackUnmapped(logger, track.Info.Sid, track.Identity, mapped.Mid, LiveKitTrackEndReason.Unsubscribed);
                Emit(new LiveKitRemoteTrackUnsubscribedEvent(mapped, LiveKitTrackEndReason.Unsubscribed));
                track.Mapped = null;
            }
        }

        await SendSubscriptionAsync(subscribe, true).ConfigureAwait(false);
        await SendSubscriptionAsync(unsubscribe, false).ConfigureAwait(false);

        // Tracks the latest answer already carries (they may be known only now) start arriving.
        foreach ((string mid, string trackSid) in midToTrack)
        {
            if (remoteTracks.TryGetValue(trackSid, out RemoteTrackState? track) && track.Mapped is null && track.Subscribed)
            {
                MapTrack(track, mid);
            }
        }

        PublishRemoteTracks();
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

    private bool IsSelected(LiveKitParticipantInfo participant)
    {
        if (selector is null)
        {
            return false;
        }

        try
        {
            return selector(participant);
        }
        catch (Exception exception)
        {
            LiveKitLog.SelectionFailed(logger, participant.Identity, exception);
            return false;
        }
    }

    private bool IsSubscribedSource(LiveKitTrackSource source)
    {
        foreach (LiveKitTrackSource subscribed in options.SubscribedAudioSources)
        {
            if (subscribed == source)
            {
                return true;
            }
        }

        return false;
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
                Emit(new LiveKitRemoteTrackUnsubscribedEvent(mapped, reason));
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
                    Emit(new LiveKitRemoteTrackUnsubscribedEvent(restarted, LiveKitTrackEndReason.Restarted));
                    track.Mapped = null;
                    MapTrack(track, mid);
                }
            }
        }

        PublishRemoteTracks();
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
        Emit(new LiveKitRemoteTrackSubscribedEvent(track.Mapped));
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
    /// Publishes an audio track: <c>AddTrackRequest</c> and a send-only transceiver whose <c>a=msid</c> track id is the
    /// cid, then a re-offer; completes on the server's <c>TrackPublishedResponse</c>.
    /// </summary>
    public async Task<LiveKitLocalTrack> PublishAsync(LiveKitAudioTrackOptions trackOptions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trackOptions);
        trackOptions.Validate();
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
                Type = TrackType.Audio,
                Source = LiveKitModelMapping.ToProto(trackOptions.Source),
                Muted = trackOptions.Muted,
                DisableDtx = !trackOptions.Dtx,
                Stereo = trackOptions.Stereo,
                DisableRed = true,
                Encryption = Encryption.Types.Type.None
            };
            if (!trackOptions.Dtx)
            {
                request.AudioFeatures.Add(AudioTrackFeature.TfNoDtx);
            }

            if (trackOptions.Stereo)
            {
                request.AudioFeatures.Add(AudioTrackFeature.TfStereo);
            }

            var init = new WebRtcTransceiverInit
            {
                Kind = RtpMediaKind.Audio,
                Direction = SdpMediaDirection.SendOnly,
                TrackId = cid,
                StreamIds = [trackOptions.StreamId ?? cid]
            };
            WebRtcTransceiver transceiver = peer.AddTransceiver(init);
            if (trackOptions.Codecs is { } codecs)
            {
                transceiver.SetCodecPreferences(codecs);
            }

            var track = new LiveKitLocalTrack(cid, trackOptions.Name, LiveKitTrackType.Audio, trackOptions.Source, transceiver) { Muted = trackOptions.Muted };
            var pending = new LocalTrackState(track, request, init, trackOptions.Codecs) { Pending = new TaskCompletionSource<LiveKitLocalTrack>(TaskCreationOptions.RunContinuationsAsynchronously) };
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
    /// Completes a pending publish once the server published the track and an answer covering its m-line was applied, so an
    /// audio pipeline can start on its sender at once. The server answers <c>AddTrackRequest</c> before it answers the offer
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

    // ---- helpers ----

    private ValueTask<bool> Run(Func<ValueTask<bool>> action) => new(InvokeAsync(action, CancellationToken.None));
}
