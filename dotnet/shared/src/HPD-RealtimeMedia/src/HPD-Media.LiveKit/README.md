# HPD-Media.LiveKit

A native LiveKit room client for HPD realtime media. It joins a LiveKit room over the bundled WebRTC peer connection of
`HPD-Media.WebRTC` (no LiveKit SDK, no native WebRTC library), publishes audio and video tracks, subscribes to the tracks of
selected participants, and reports what happens in the room. It carries no audio or video types: media pipelines run on the
senders and receivers it hands out, and codecs come from the layer above (the peer connection's capabilities).

- **Signal connection:** `/rtc/v1` (single peer connection), protocol 18, SDK `DOTNET`, binary protobuf only. The join
  request travels base64url-encoded in the query (gzip above 4 KiB), the token in `Authorization: Bearer`. A refused
  upgrade is explained by `/rtc/v1/validate` and becomes a `LiveKitJoinException` (`Unauthorized`, `RoomNotFound`,
  `ServerLimit`, `Refused`, `Unreachable`). Keepalive pings follow the server's interval and timeout.
- **Room engine:** one ordered event loop per room for the server's messages, the peer connection's events and the API.
  The client always offers; when the server asks for receive m-lines (`MediaSectionsRequirement`, also 0/0) it adds them
  and re-offers, coalescing requests while an offer is outstanding. Each answer's `mid_to_track_id` says which track
  arrives on which m-line.
- **Tokens:** `LiveKitAccessToken` mints HS256 access tokens (Native AOT safe, source-generated JSON).
- **Codec:** the LiveKit protobuf messages (livekit/protocol `74479d5d92ba`) are generated, reflection-free, and checked
  against golden vectors written by LiveKit's own JavaScript codec. Unknown fields are skipped and counted.

## Install

```bash
dotnet add package HPD-Media.LiveKit
```

## Join A Room

```csharp
using HPD.Media.LiveKit;
using HPD.Media.WebRTC;

string token = LiveKitAccessToken.Create(
    new LiveKitApiCredentials(apiKey, apiSecret),
    new LiveKitTokenOptions
    {
        Identity = LiveKitAccessToken.CreateIdentity("hpd-agent"),
        Kind = LiveKitParticipantKind.Agent,
        Video = new LiveKitVideoGrant { RoomJoin = true, Room = "support-1", CanPublish = true, CanSubscribe = true }
    });

await using LiveKitRoomConnection room = await LiveKitRoomConnection.ConnectAsync(new LiveKitRoomOptions
{
    Url = new Uri("wss://livekit.example.com"),
    Token = token,
    PeerConnection = peerConnectionOptions,             // DTLS and SRTP providers, Opus as the audio format
    Subscriptions = new LiveKitSubscriptions
    {
        Audio = new LiveKitTrackSubscription
        {
            Participants = participant => participant.Kind is LiveKitParticipantKind.Standard or LiveKitParticipantKind.Sip
        }
    }
});

await foreach (LiveKitRoomEvent next in room.ReadEventsAsync())
{
    switch (next)
    {
        case LiveKitParticipantJoinedEvent joined:              // also for participants present at join (AlreadyPresent)
            break;
        case LiveKitRemoteTrackSubscribedEvent subscribed:  // subscribed.Track.Receiver carries the participant's RTP
            break;
        case LiveKitParticipantLeftEvent left:                   // left.Reason: why they left
            break;
    }
}
```

`room.Participants`, `room.RemoteTracks`, `room.PublishedTracks`, `room.Room` and `room.State` are snapshots that
stay current as messages are processed. When the event queue is full (`EventCapacity`), further events are dropped and
counted in `DroppedEvents`; the snapshots stay current.

Remote tracks are `LiveKitRemoteTrack` and published ones `LiveKitLocalTrack`, each with a `Kind`. Nothing is subscribed
unless `Subscriptions` says so.

## Publish Audio

```csharp
LiveKitLocalTrack track = await room.PublishTrackAsync(new LiveKitTrackOptions
{
    Cid = "call-42",          // the a=msid track id; stable across reconnects
    Name = "hpd:bob",
    Dtx = true
});
// An audio pipeline sends Opus through track.Sender (track.Transceiver.Negotiation says what was agreed).
```

The track is announced with `AddTrackRequest` (RED off, encryption none, `TF_NO_DTX`/`TF_STEREO` as the options say) and a
send-only m-line whose `a=msid` track id is the cid. The call returns when the server published it and its m-line is
negotiated (the server answers the request before the offer, so either may come last), fails with
`LiveKitRequestException` when the server refuses it, and with `TimeoutException` after `PublishTimeout`.
`UnpublishTrackAsync` stops the m-line; `SetTrackMutedAsync` mutes it for every subscriber.

## Who Hears What

```csharp
await room.SetSubscriptionPermissionsAsync(new LiveKitSubscriptionPermissions(AllParticipants: false,
[
    new LiveKitTrackPermission("bob", AllTracks: false, ["call-42"]),     // bob hears his call's track only
    new LiveKitTrackPermission("recorder", AllTracks: true, [])           // a recorder hears everything
]));
```

Permissions name tracks by cid and are sent again after every publish and unpublish, so a track published later is
covered as soon as the server assigns its id. `null` lets everyone subscribe.

`Subscriptions` has one `LiveKitTrackSubscription` for audio and one for video: `Participants` (a predicate over
`LiveKitParticipantInfo`; fast, non-blocking, no calls back into the connection), `Sources` (by default the microphone, or
the camera and the screen share) and `Selection` (every such track, or with `FirstPerSource` one per participant and
source: the first one published; a later one is subscribed only once that one is unpublished). End-to-end encrypted tracks
are never subscribed; they are reported as `LiveKitTrackRefusedEvent`. `SetSubscriptionsAsync` replaces the subscriptions
and `RefreshSubscriptionsAsync` applies a selection that changed.

## Video

Video needs video codecs in `PeerConnection`. A camera or screen share is published with `LiveKitVideoTrackOptions`, once
its sizes are known: up to three, smallest first, with the first of the video codecs, and sent with that codec only. With
several, the track's sender has one encoding for each, with the rids `q`, `h` and `f` (two sizes are `q` and `h`), and
media is sent in each as simulcast; one size has no rid.

```csharp
LiveKitLocalTrack camera = await room.PublishTrackAsync(new LiveKitVideoTrackOptions
{
    Cid = "call-42-camera",
    StreamId = "call-42",     // the voice's stream, so that a browser may keep the two in step
    Sizes =
    [
        new LiveKitVideoSize { Width = 640, Height = 360, ScaleResolutionDownBy = 2 },
        new LiveKitVideoSize { Width = 1280, Height = 720 }
    ]
});
```

The server asks for the sizes somebody watches (`SubscribedQualityUpdate`). The room client turns the other encodings off
on the sender (`RtpSuspendReason.NotWatched`), and reports when nobody watches the track at all
(`LiveKitLocalTrack.IsWatched`, `LiveKitLocalTrackWatchedChangedEvent`). `LargestWatchedEncoding` is the index of the
largest one asked for, and the event also says when that changes. After a rejoin every size is on until the server
says otherwise.

A subscribed video track starts disabled: the server sends nothing until `SetTrackSettingsAsync` says what is wanted
(disabled, largest width and height, highest frame rate). Each message replaces the one before, so the settings are always
the whole wish. They are sent at most every 100 ms for a track and again after a resume or a rejoin.

With video codecs the join asks for `subscriber_allow_pause`, and `StreamStateUpdate` is reported as
`LiveKitTrackStreamStateChangedEvent`. A server joined over one peer connection, as this client joins, pauses without
sending it (livekit-server 1.14.1). `LiveKitRemoteTrackMutedEvent` reports a publisher's mute and unmute.

## Participants

Participants are keyed by identity. An update with an older (or the same) version is dropped; a new participant id for a
known identity is `LiveKitParticipantRejoinedEvent` (the same participant after its full reconnect); a `DISCONNECTED`
update is `LiveKitParticipantLeftEvent` with the server's reason. Active speakers, connection quality, room updates,
subscription failures and permission changes arrive as events too.

`UpdateLocalParticipantAsync` sets this side's attributes (merged; an empty value removes one), and its name or metadata,
and returns once the server accepted the update; the token needs `canUpdateOwnMetadata`.

## Reconnection

A lost session is recovered rather than ended (`LiveKitRoomConnectionState.Reconnecting`, then `Connected`):

| Trigger | Recovery |
| --- | --- |
| Signal connection closed or keepalive timed out; media disconnected longer than `ResumeAfter` (2 s); server `LeaveRequest{RESUME}` | **Resume**: `JoinRequest{reconnect, participant_sid, reconnect_reason}` with the latest token → `ReconnectResponse` (anything before it is dropped) → its ICE servers → `SyncState` (last offer and answer, subscriptions, published tracks) → ICE restart offer. Media keeps flowing on the old pair while it works. |
| Peer connection failed; resume refused or not settled within 15 s; server `LeaveRequest{RECONNECT}` (for example `STATE_MISMATCH`); `RoomMovedResponse` | **Full rejoin**: new signal and peer connections and a new participant id; participants matched by identity; every track published again with its cid on a new transceiver (`LiveKitLocalTrackRepublishedEvent`); subscriptions and permissions rebuilt. |
| A data channel closed by the server | **Full rejoin** after `ResumeAfter`, unless a `LeaveRequest` arrives first: a server ending the session (a deleted room) closes its transport and sends the request in either order. Reliable packets are queued meanwhile. |
| Server `LeaveRequest{DISCONNECT}` | The membership ends. |

Attempts back off 0, 0.3, 1.2, 2.7 and 4.8 s, then every 7 s, each with ±20 % jitter (`LiveKitReconnectingEvent` per
attempt, `LiveKitReconnectedEvent` on success); after `ReconnectTimeout` (1 minute) the membership ends with
`LiveKitRoomDisconnectKind.ReconnectFailed`. Requests that need the server (publish, mute, metadata) wait while the
session is recovered; permissions and unsubscribes made meanwhile are sent once it is back. Metric
`hpd.livekit.reconnects` (by `kind` and `outcome`), spans `livekit.resume` and `livekit.rejoin`, log events 5484-5495.

## Ending

`LeaveAsync` (or `DisposeAsync`) sends `LeaveRequest{CLIENT_INITIATED, DISCONNECT}` and closes both connections; it is
idempotent. The membership also ends when the server sends `LeaveRequest{DISCONNECT}` (`LiveKitServerLeaveEvent` first),
on a signal protocol error, or when a recovery does not succeed in time. `Disconnect` and the last
`LiveKitConnectionStateChangedEvent` say how (`LiveKitRoomDisconnect.Kind`, `.Reason`, `.Action`).

## The Seam For An Audio Layer

An audio layer builds calls on this package without touching the protocol:

| It needs | It uses |
| --- | --- |
| A participant appears, changes, rejoins or leaves | `LiveKitParticipantJoinedEvent`, `…UpdatedEvent`, `…RejoinedEvent`, `…LeftEvent` (`Reason` maps to how a call ends) |
| Which participants become calls | `Subscriptions`, `SetSubscriptionsAsync`, `RefreshSubscriptionsAsync` |
| A participant's audio | `LiveKitRemoteTrackSubscribedEvent.Track.Receiver` (and `…UnsubscribedEvent` with its reason) |
| Audio out, one track per call | `PublishTrackAsync` → `LiveKitLocalTrack.Sender`; `UnpublishTrackAsync`; `SetTrackMutedAsync` |
| Private tracks | `SetSubscriptionPermissionsAsync` with cids |
| The session recovering | `LiveKitConnectionStateChangedEvent` (`Reconnecting`, `Connected`), `LiveKitLocalTrackRepublishedEvent` (a new `Sender` after a rejoin) |
| The membership ending | `Completion`, `Disconnect`, the last `LiveKitConnectionStateChangedEvent` |
| This side's attributes | `UpdateLocalParticipantAsync` |
| Media health | `MediaState`, `LiveKitMediaStateChangedEvent`, `WaitForMediaConnectedAsync`, `SignalRoundTripTime` |

## Data Channels

With `Data` (on by default) the first offer carries the `m=application … webrtc-datachannel` section, and once media
connects the negotiated channels `_reliable` (stream 100, ordered) and `_lossy` (stream 101, unordered, no
retransmissions) open over SCTP, as LiveKit expects of protocol 18 clients.

- `SendDataAsync(payload, topic, destinationIdentities, reliable)` sends a user packet; `SendSipDtmfAsync(code, digit)`
  sends a key to phone participants. Reliable packets are numbered from 1; while the session is recovered they are
  queued, and a resume replays every packet above the server's `last_message_seq`. A full rejoin opens fresh channels.
- Received user packets, `sip_dtmf`, chat messages and transcriptions are `LiveKitDataReceivedEvent`,
  `LiveKitSipDtmfReceivedEvent`, `LiveKitChatMessageReceivedEvent` and `LiveKitTranscriptionReceivedEvent`; a packet from
  the server API has no sender. Repeats and packets addressed to others are dropped (`DroppedDataMessages`).
- At most `DataReceiveCapacity` data events wait for the reader; beyond that the channels are not read, so the reliable
  channel's receive window closes instead of messages being lost.

Off, the first offer carries one receive m-line instead (an offer needs an m-line, and the server removes a participant
whose transport does not connect within a minute).

## Observability

- Logs (`[LoggerMessage]`, events 5400-5499): `HPD.Media.LiveKit.LiveKitSignalClient` (connect, join failures, close,
  keepalive) and `HPD.Media.LiveKit.LiveKitRoomConnection` (join, negotiation, tracks, permissions, participants, leave)
  inside a `Room {Room} ({RoomSid})` scope. Tokens, secrets and TURN credentials are never written; identities and track
  ids are.
- Metrics on the `HPD.RealtimeMedia` meter: `hpd.livekit.rooms` (up-down, by `state`), `hpd.livekit.signal.rtt`
  (histogram, ms), `hpd.livekit.data.messages` (by `direction` and `channel`) and `hpd.livekit.data.dropped` (by
  `direction`, `channel` and `reason`). Data payloads are never logged.
- Tracing: `livekit.join` on the `HPD.RealtimeMedia` activity source.

## Use When

Use this package to connect realtime media to LiveKit. It is Native AOT and trim safe.
