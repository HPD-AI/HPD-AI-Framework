# HPD-Calls.Bridging

Joins two HPD realtime media calls of any kind, such as a phone call and a browser call.
`CallBridge` passes each call's voice, camera, shared screen and screen sound to the other,
forwards DTMF digits when the other call can send them, and hangs up the other call when one ends.

## Install

```bash
dotnet add package HPD-Calls.Bridging
```

## Use When

Use this package to connect two callers to each other: `await CallBridge.RunAsync(first, second)`
waits for both calls to connect, bridges them, and returns when either ends.

```csharp
await CallBridge.RunAsync(browser, room, new CallBridgeOptions
{
    Media = CallBridgeMedia.All,   // the default; or any of Voice, Camera, Screen, ScreenAudio
});
```

## What Passes

- A medium passes when both calls carry it, at any time during the bridge. A browser bridged to a
  phone passes the voice only. A camera turned on later passes from then on. None is needed to
  begin.
- **The other page must ask for video.** HPD answers a page's offers and cannot add a section to
  them. A camera or a shared screen is seen on the other side only if that page asked to receive
  video (`receiveVideo` in HPD's client). Otherwise it is not passed, and not decoded.
- A picture that ends on one side ends on the other (`CallVideo.EndPicture`).
- No more is asked of a picture than the other side watches: its size, frame rate and pause go to
  the sending side. The application's own `ReceiveRequest` stays, and the smaller of the two
  counts, so an application can cap what a bridge costs.
- A picture waits until the sound of its moment has left, for 500 ms at most. The sound never waits.
- While a playback (`PlayAsync`) sends on a call, what the bridge would send to it in the same
  media is dropped, and goes on afterwards. A paused playback does not hold the bridge back.
- A call is bridged by one bridge at a time.
- **A page that loses its network comes back into the bridge.** Its call is `Disconnected`, and the
  other person stays connected and hears silence; the camera and screen of the one who is away end
  there, and come back with them. A call waits `ReconnectTimeout`, 30 s, and then `ReturnTimeout`,
  60 s, for the page. After that it ends, and the bridge hangs up the other call; a page that comes
  later, or was reloaded, has a new call, which is in no bridge. To join those, set `HangUpTogether`
  to false, keep the other call, and bridge it to the new one.
- A call whose sound goes to `InboundAudioSink` cannot be bridged in that sound.
- `CallBridgeOptions.Tap` (`ICallBridgeTap`) lends what passes, such as to a recorder.

## Cost

Each picture is decoded and encoded again, so a bridge costs processor time in proportion to the
pictures it passes. Measured on a 4-processor x64 server, with the test's own sending side included:

| bridged | of one processor |
|---|---|
| a browser's 1280 x 720 camera to a LiveKit room, in one size | 0.5 |
| the same, in three sizes | 0.6 |
| two browsers, camera, screen and sound both ways, at 640 x 360 | 0.7 |

The bridge adds about 0.2 s to a picture, which waits for its sound. Sound is dropped rather than let
the receiving call's queue grow past `CallBridgeOptions.MaxQueuedLatency`.

Each picture of each direction has a queue of its own, of 16 pictures or 500 ms, whichever is less.
It holds decoded pictures. A 1920 x 1080 picture takes about 3.1 MB, so a full queue takes about
50 MB; at 30 pictures a second, 500 ms is 15 pictures, about 47 MB. A 1280 x 720 queue takes about
21 MB at most. The queue is short while the sound is not delayed, which is the usual case.
