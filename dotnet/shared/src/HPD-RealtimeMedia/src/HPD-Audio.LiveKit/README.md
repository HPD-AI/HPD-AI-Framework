# HPD-Audio.LiveKit

LiveKit rooms as audio calls. The application joins LiveKit rooms as a participant over HPD's own WebRTC stack (no LiveKit
SDK, no native WebRTC library), and every participant it cares about becomes an `AudioCall` that runs through the
application's one handler, like a browser, phone or SIP call.

## Install

```bash
dotnet add package HPD-Audio.LiveKit
```

With the generic host, `HPD-RealtimeMedia.Hosting` adds `AddLiveKit`, which reads this package's options from
configuration.

## Use

```csharp
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.RealtimeMedia;

await using var host = new AudioCallHost(new Agent());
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

sealed class Agent : IAudioCallHandler
{
    public async Task HandleAsync(AudioCall call, CancellationToken ct)
    {
        // call.Route == "livekit"; From.UserId is the participant's identity, From.Number a phone caller's number.
        await foreach (AudioFrame frame in call.ReadAudioAsync(ct))
        {
            call.OutboundAudio.TryWrite(frame);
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
  call's inbound audio; before it arrives, and while they are muted, `ReadAudioAsync` yields nothing (no made-up silence).
  Screen-share audio is not received.
- **Identity.** `From` is `{ UserId = identity, DisplayName = name, Number = sip.phoneNumber }` (the number for SIP
  participants only, in E.164); `To` is `{ UserId = this side's identity, Uri = "livekit:{room}", Number = sip.trunkPhoneNumber }`.

## Who Hears What

Each call publishes its own Opus track (48 kHz, 20 ms, in-band FEC, DTX as the server's answer allows) named
`hpd:{identity}`, with its own RTP session: `ClearOutboundAudioAsync` clears only that call, `Playback` reports what was
sent, and every packet carries its RFC 6464 audio level for the server's active speaker detection.

| `TrackVisibility` | Who may subscribe to a call's track |
| --- | --- |
| `Private` (default) | the call's participant, and every egress participant (so room recordings contain this side) |
| `Room` | everyone |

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
`LiveKitAudioCall.SendDataAsync` sends to the call's participant and `ReadDataAsync` reads their messages (256 per reader,
oldest dropped beyond that); `LiveKitRoom.SendDataAsync` sends to the room or named participants. Messages from anyone
else, messages without a sender (the server API), chat messages and transcriptions are room events. A phone participant's
keys (LiveKit SIP `sip_dtmf` packets) are read with `ReadDtmfAsync` (`DtmfSource.DataChannel`), and `SendDtmfAsync` on a
phone participant's call sends one `sip_dtmf` per digit, spaced by the tone plus 50 ms; `CanSendDtmf` is true for phone
participants when data is on.

## Configured Rooms And Retries

`LiveKitRooms.StartAsync` joins the configured rooms concurrently and returns once each was tried. A room that fails to
join, or whose membership ends (other than by leaving it), is joined again with a back-off: 0 s, 0.3 s, 1.2 s, 2.7 s,
4.8 s, then every 7 s, with ±20 % jitter. A room taken over by another client with the same identity is not joined again.
`ConfiguredRooms` reports each room's status. Each membership has its own identity (`hpd-agent-` and 8 random hex
digits) unless `Identity` is set, so two instances of the application never evict each other.

## Observability

- Logs (`[LoggerMessage]`, events 5500-5599, category `HPD.Audio.LiveKit.LiveKitRoom`): rooms joined and left, join
  failures and retries, participants selected and refused, calls bound to participants, tracks published and received,
  endings, startup warnings. Call lines carry the call's scope (`CallId`, `Route`, `Direction`), room lines `Room` and
  `RoomSid`. Tokens and the API secret are never logged; identities are.
- Metrics: the call metrics of `AudioCallHost` with `route = livekit` (refusals as `host_full`); the room client's
  `hpd.livekit.rooms`, `hpd.livekit.signal.rtt`, `hpd.livekit.data.messages` and `hpd.livekit.data.dropped`. DTMF digits
  and data payloads are never logged.
- Tracing: `livekit.publish` per call track, linked to the call's `call.setup` span.

## Use When

Use this package to run voice agents and other call handlers in LiveKit rooms. It is Native AOT and trim safe.
