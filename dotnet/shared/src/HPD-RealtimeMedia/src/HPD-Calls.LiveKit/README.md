# HPD-Calls.LiveKit

LiveKit rooms as calls with audio and, when configured, video. The application joins LiveKit rooms as a participant over HPD's own WebRTC stack (no LiveKit
SDK, no native WebRTC library), and every participant it cares about becomes a `Call` that runs through the
application's one handler, like a browser, phone or SIP call.

## Install

```bash
dotnet add package HPD-Calls.LiveKit
```

With the generic host, `HPD-RealtimeMedia.Hosting` adds `AddLiveKit`, which reads this package's options from
configuration.

## Use

```csharp
using HPD.Calls;
using HPD.Calls.LiveKit;
using HPD.RealtimeMedia;

await using var host = new CallHost(new Agent());
await using var rooms = new LiveKitRooms(host, new LiveKitOptions
{
    Url = new Uri("wss://livekit.example.com"),
    ApiKey = apiKey,
    ApiSecret = apiSecret,
    Rooms = ["support"],                       // joined at start, kept joined
    Calls = RealtimeMediaDefaults.LiveKit      // Opus (bundled libopus) and BouncyCastle DTLS
});
await rooms.StartAsync();

LiveKitRoom room = await rooms.JoinAsync("support-42");   // on demand; left when its last call ends

sealed class Agent : ICallHandler
{
    public async Task HandleAsync(Call call, CancellationToken ct)
    {
        // call.Route == "livekit"; From.UserId is the participant's identity, From.Number a phone caller's number.
        await foreach (AudioFrame frame in call.Audio.ReadAsync(ct))
        {
            call.Audio.Outbound.TryWrite(frame);
        }
    }
}
```

## Which Participants Become Calls

- **Selection.** Standard and SIP participants by default (`LiveKitOptions.Participants`: kinds and an optional
  predicate). Agents, recorders (egress) and ingress are not calls, so two agents in a room do not answer each other.
- **Admission.** A selected participant becomes an inbound call with id `lk:{room}:{identity}` when it appears. When the
  host already runs `MaxCalls` calls, the participant is refused (logged, counted as `host_full`), nothing is published for
  them, and they stay refused until they leave and rejoin.
- **Connected** once the call's own track is published and permitted. The participant's first microphone track is the
  call's inbound audio; before it arrives, and while they are muted, `Audio.ReadAsync` yields nothing (no made-up silence).
  Screen-share audio is not received.
- **Identity.** `From` is `{ UserId = identity, DisplayName = name, Number = sip.phoneNumber }` (the number for SIP
  participants only, in E.164); `To` is `{ UserId = this side's identity, Uri = "livekit:{room}", Number = sip.trunkPhoneNumber }`.

## Who Hears What

Each call publishes its own Opus track (48 kHz, 20 ms, in-band FEC, DTX as the server's answer allows) named
`hpd:{identity}`, with its own audio pipeline: `Audio.ClearAsync` clears only that call, `Audio.Playback` reports what was
sent, and every packet carries its RFC 6464 audio level for the server's active speaker detection.

| `TrackVisibility` | Who may subscribe to a call's track |
| --- | --- |
| `Private` (default) | the call's participant, and every egress participant (so room recordings contain this side) |
| `Room` | everyone |

## Video

`LiveKitCallOptions.Video` (`RtpVideoOptions`; null by default) gives calls video. Without it nothing of video is
subscribed, published or granted.

```csharp
var options = new LiveKitOptions
{
    Url = new Uri("wss://livekit.example.com"),
    ApiKey = apiKey,
    ApiSecret = apiSecret,
    Calls = RealtimeMediaDefaults.LiveKit with { Video = RealtimeMediaDefaults.Video }
};
```

An agent that looks at a screen asks for what it needs and reads it, as
[`livekit-watch-screen.cs`](../../examples/livekit-watch-screen.cs) does. A video it never reads is not asked for.

- `call.Video` receives the participant's camera and `call.Screen` their screen share, the first track of each.
  `CanReceive` is false while the participant has it muted. `ReceiveRequest` and whether anyone reads go to the server as
  the track's settings. Pictures under 16×16 are dropped.
- What the call writes is published with its first frame, with one codec, and never before. The camera has the voice's
  stream name; a browser keeps the two in step only when the room was created with `sync_streams`
  (`LiveKitCreateRoom.SyncStreams`), which is off by default.
- The picture is published in the sizes of that first frame: three when its long side is 960 pixels or more, two from 480,
  else one; a screen at most two, and never more than `RtpVideoOptions.Send.MaxEncodings`. The server gives each viewer
  the size that fits, and asks this side to stop the sizes nobody watches. When nobody watches at all,
  `CallVideoState.SendPause` is `NotWatched`, and frames written meanwhile cost nothing to encode. The server takes a
  few seconds to say so.
- A stopped size is not forwarded again at once. After a size sent nothing for 500 ms, the server waits 2 s. A larger
  size that this side turned off and on is used only after the server has watched it for 10 s; one the server asked for
  is used at once.
- **A picture that changes its size a lot is published again.** When the number of sizes would change, or the long side is
  under half or over twice the published one, for 2 s, the call publishes a new track and then unpublishes the old one.
  Viewers see one track end and another start, so what they had asked of the old one (size, frame rate, the element it was
  attached to) has to be applied to the new one.
- **What the room asks** is `CallVideoState.PeerRequest`. The server names sizes by rank, not in pixels: while the
  largest published size is watched there is no limit, and otherwise the limit is the published size of the largest one
  watched. A bridge that asks its source for less keeps the publication at its size, so nothing is published again for
  it.
- `CallVideo.EndPicture()` mutes the track, and the next frame written unmutes it. The track is added muted after a
  rejoin, and muted once it is published if the picture ended before that. While it is muted, the server asking for
  nothing is not reported as `NotWatched`.
- Received voice and picture have `CaptureTime` on one line only in a room with `sync_streams`, for a publisher that gives
  both the same stream name; the screen and its sound are on one line the same way, by their own stream name, apart from
  voice and camera. A LiveKit server otherwise names each track's RTCP source (CNAME) by track, and then only one track of
  each pair has a `CaptureTime`.
- The call's permissions cover its microphone, camera, screen and screen-sound tracks, and the minted token may publish
  all four.
- `ReceivePause = Bandwidth` says that the server holds a picture back because the link is too small. A LiveKit server
  joined over one peer connection does not say so. The call finds it out: the picture is wanted and not muted, the room's
  receive bandwidth is limited (`LiveKitRoomConnection.IsReceiveBandwidthLimited`), and no media has come for 1.5 s.

### The sound of a shared screen

With `Video` set, `call.ScreenAudio` carries the sound of a shared screen (`SCREEN_SHARE_AUDIO`), unless
`Video.ScreenAudio` is null.

```csharp
await foreach (AudioFrame frame in call.ScreenAudio.ReadAsync(cancellationToken)) { }   // the participant's
await call.PlayScreenAsync(filmSound, film);                                             // the call's, in step
```

- The participant's screen sound is received in stereo (48 kHz), apart from their voice.
- The call's is published with the first write, stereo, without DTX, with the screen's stream name. Up to 1 s of what is
  written before the server has the track is kept and sent then; more is refused.
- `CanSend` is true once the room lets this side send. A publication that fails, a track the server unpublishes and a
  token that does not allow the source end only the screen's sound: `CanSend` becomes false and the call goes on.
- A browser keeps the sound and the picture in step only in a room created with `sync_streams`
  (`LiveKitCreateRoom.SyncStreams`), and Firefox does not.

## Broadcast

`LiveKitRoom.OpenBroadcastAsync` publishes one voice and one picture for everyone, encoded once for any number of
viewers. A `LiveKitRoomBroadcast` is a `Call` that only sends:

```csharp
await using LiveKitRoomBroadcast everyone = await room.OpenBroadcastAsync();
await everyone.PlayAsync(voice, picture);
everyone.Screen.Outbound.TryWrite(slide);
```

A browser plays the voice and the picture in step only when the room was created with `sync_streams`, before anyone
joins it (not in Firefox). See [`livekit-avatar.cs`](../../examples/livekit-avatar.cs).

A room joined on demand is left when its last call ends, and its broadcast with it. For a broadcast that stays while
nobody watches, join with `LiveKitJoinOptions.LeaveWhenEmpty = false`, or list the room in `LiveKitOptions.Rooms`.

- Opening publishes the sound; the camera and screen are published with their first frames, in sizes as above, and
  `ScreenAudio` with its first write.
- Every selected participant and every recorder may subscribe to it. It is not a participant's call: no handler runs for
  it, it is in no limit, and `LiveKitRoom.Calls` does not list it. The calls' own tracks go on beside it.
- One is open at a time in a room. Hanging it up unpublishes its tracks, and another may then be opened; it ends with the
  room.
- A page tells its tracks from the calls' by their name, `LiveKitRoomBroadcast.TrackName` (`hpd-broadcast`); the voice and
  camera are in the stream `StreamName`, the screen in `ScreenStreamName`. See
  [`livekit-broadcast.cs`](../../examples/livekit-broadcast.cs).

## Ending

| Event | Call result |
| --- | --- |
| The handler returns, or `HangUpAsync` | `HungUp`: the call's track is unpublished and the participant's unsubscribed; they stay in the room and are not called again until they rejoin |
| The participant leaves (client initiated, removed, other) | `RemoteHungUp` |
| A SIP participant leaves: no answer, busy, trunk failure | `Failed`: `NoAnswer`, `RemoteBusy`, `Unreachable` |
| The participant's connection or media failed | `Failed`, `MediaTimeout` |
| The room is deleted or closed | every call `RemoteHungUp` |
| Another client takes this side's identity, the server disconnects it, or the connection is lost | every call `Failed`, `ConnectionLost` |
| `LiveKitRoom.LeaveAsync` | every call `HungUp` |
| `LiveKitRooms.StopAsync` (host stop) | every call `HostStopped`, every room left |

A room joined on demand is left when its last call ends (`LiveKitJoinOptions.LeaveWhenEmpty`, true by default); configured
rooms stay (`LiveKitOptions.LeaveWhenEmpty`, false by default). While a room recovers a lost session (`Reconnecting`),
its calls are `Disconnected`, and `Connected` again once it recovers.

## Room Events

`LiveKitRoom.ReadEventsAsync` reports participants joining, changing and leaving, active speakers, connection quality,
data that is not a call's, chat messages, transcriptions and state changes, to any number of readers. Each call also has `Participant` (live, with the `ParticipantChanged` event),
`Speaking` and `Quality`. `LiveKitRoom.SetAttributesAsync` sets this side's attributes.

## Data And DTMF

With `LiveKitOptions.Data` (on by default; `LiveKitJoinOptions.Data` per room) rooms carry LiveKit data over SCTP.
`LiveKitCall.SendDataAsync` sends to the call's participant and `ReadDataAsync` reads their messages (256 per reader,
oldest dropped beyond that); `LiveKitRoom.SendDataAsync` sends to the room or named participants. Messages from anyone
else, messages without a sender (the server API), chat messages and transcriptions are room events. A phone participant's
keys (LiveKit SIP `sip_dtmf` packets) are read with `Dtmf.ReadAsync` (`DtmfSource.DataChannel`), and `Dtmf.SendAsync` on a
phone participant's call sends one `sip_dtmf` per digit, spaced by the tone plus 50 ms; `Dtmf.CanSend` is true for phone
participants when data is on.

## Configured Rooms And Retries

`LiveKitRooms.StartAsync` joins the configured rooms concurrently and returns once each was tried. A room that fails to
join, or whose membership ends (other than by leaving it), is joined again with a back-off: 0 s, 0.3 s, 1.2 s, 2.7 s,
4.8 s, then every 7 s, with ±20 % jitter. A room taken over by another client with the same identity is not joined again.
`ConfiguredRooms` reports each room's status. Each membership has its own identity (`hpd-agent-` and 8 random hex
digits) unless `Identity` is set, so two instances of the application never evict each other.

## Observability

- Logs (`[LoggerMessage]`, events 5500-5599, category `HPD.Calls.LiveKit.LiveKitRoom`): rooms joined and left, join
  failures and retries, participants selected and refused, calls bound to participants, tracks published and received,
  endings, startup warnings. Call lines carry the call's scope (`CallId`, `Route`, `Direction`), room lines `Room` and
  `RoomSid`. Tokens and the API secret are never logged; identities are.
- Metrics: the call metrics of `CallHost` with `route = livekit` (refusals as `host_full`); the room client's
  `hpd.livekit.rooms`, `hpd.livekit.signal.rtt`, `hpd.livekit.data.messages` and `hpd.livekit.data.dropped`. DTMF digits
  and data payloads are never logged.
- Tracing: `livekit.publish` per call track, linked to the call's `call.setup` span.

## Use When

Use this package to run voice agents and other call handlers in LiveKit rooms. It is Native AOT and trim safe.
