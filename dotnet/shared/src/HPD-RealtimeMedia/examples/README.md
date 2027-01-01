# HPD-RealtimeMedia examples

Each example is a .NET file-based app: one `.cs` file you run with `dotnet run`. Its header
comment says what it demonstrates, how to run it, the settings it reads, and what you should see
or hear.

Run them from the repository root with the .NET 10 SDK or later, for example:

```bash
dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/echo-call.cs
```

Browser examples serve a page on their own port; open it in Chrome on the same machine and click
**Call**. Wear headphones for the examples that play your voice back. On macOS, allow incoming
connections if the firewall asks, or the call cannot connect.

Settings are .NET configuration, shown as environment variables in the `Section__Key` form, such
as `Twilio__AuthToken` or `Sip__Trunks__0__Name`. Each example runs on one machine with no settings,
except the ones that need a provider account.

## Audio

| File | Demonstrates | Port |
| --- | --- | --- |
| [`echo-call.cs`](echo-call.cs) | Answer a call from Chrome and echo the caller's voice. | 5201 |
| [`tone-call.cs`](tone-call.cs) | Play a 440 Hz tone with `Audio.PlayAsync` and measure the caller's level. | 5202 |
| [`record-call.cs`](record-call.cs) | Record each caller to a WAV file. | 5203 |
| [`play-file.cs`](play-file.cs) | Play a WAV file into each call with `WavAudioSource`, converted to the call's format. | 5204 |

## Calls

| File | Demonstrates | Port |
| --- | --- | --- |
| [`two-calls.cs`](two-calls.cs) | HPD places a call to itself over loopback; no browser. | none |
| [`bridge-call.cs`](bridge-call.cs) | Pair two browser callers and connect them with `CallBridge`: voice, camera, and shared screen. | 5206 |
| [`listen-to-tab.cs`](listen-to-tab.cs) | An agent that hears what a shared browser tab plays, in stereo and apart from the person's voice. Needs libvpx. | 5228 |
| [`own-signaling.cs`](own-signaling.cs) | Serve signaling from `HttpListener` instead of ASP.NET Core. | 5207 |
| [`dtmf-ivr.cs`](dtmf-ivr.cs) | Read the keys a browser caller presses (RFC 4733) and answer with DTMF of your own. | 5212 |

## Phone Calls

| File | Demonstrates | Port |
| --- | --- | --- |
| [`answer-phone-call.cs`](answer-phone-call.cs) | Answer a Twilio number: print who called, echo, hang up on #; needs a Twilio account and a public HTTPS tunnel. | 5211 |
| [`phone-agent.cs`](phone-agent.cs) | A phone service on the generic host: a handler class with injected services, a WAV greeting, a SIP trunk from configuration. | 5218 (SIP) |
| [`sip-answer.cs`](sip-answer.cs) | Answer SIP calls from a PBX, a trunk, or a softphone: echo plus a DTMF menu; no trunk needed on localhost. | 5213 (SIP) |
| [`sip-dial.cs`](sip-dial.cs) | Place a call with `ICallDialer` and print its progress and outcome; `--check` tests audio and DTMF against `sip-answer.cs`. | 5214 (SIP) |
| [`dial-and-bridge.cs`](dial-and-bridge.cs) | A browser call places a phone call (SIP or Twilio) and is bridged to it with `CallBridge`. | 5215, 5216 (SIP) |
| [`sip-transfer.cs`](sip-transfer.cs) | Answer a SIP call, then blind-transfer the caller with REFER when they press 1. | 5217 (SIP) |

## LiveKit Rooms

These need a LiveKit server; `livekit-agent.cs`'s header shows how to run one in Docker, and every
LiveKit example defaults to it (`ws://127.0.0.1:7880`, key `devkey`, secret `secret`).

| File | Demonstrates | Port |
| --- | --- | --- |
| [`livekit-agent.cs`](livekit-agent.cs) | Join a configured room as an agent: greet each person with a tone and echo them; the page joins with `livekit-client` on a token minted by the server. | 5221 |
| [`livekit-join-on-demand.cs`](livekit-join-on-demand.cs) | Join a room on demand with `ILiveKitRooms.JoinAsync`, answer each data message, and leave when the last call ends. | 5222 |
| [`livekit-dial.cs`](livekit-dial.cs) | Place a phone call through LiveKit SIP and print its progress and end; `--check` tests the setup without calling. Needs LiveKit SIP and an outbound trunk. | 5223 (no listener) |
| [`livekit-data.cs`](livekit-data.cs) | Data to one participant and to the room, reliable and lossy; DTMF from phone participants; chat and other room events. | 5224 |
| [`livekit-broadcast.cs`](livekit-broadcast.cs) | One voice and one picture for everyone in a room, in several sizes; the page takes the tracks by their name. Needs libvpx. | 5225 |
| [`livekit-avatar.cs`](livekit-avatar.cs) | An avatar for a room: a face drawn in code and a voice in step, broadcast once to everyone. Needs libvpx. | 5226 |
| [`livekit-watch-screen.cs`](livekit-watch-screen.cs) | An agent that watches a shared screen, a picture a second, and says when the server holds it back. Needs libvpx. | 5227 |

## Clients And Networks

| File | Demonstrates | Port |
| --- | --- | --- |
| [`browser-client.cs`](browser-client.cs) | Call with `@hpd/realtime-media-client`, restart ICE, and compare client and server stats. | 5208 |
| [`relay-only.cs`](relay-only.cs) | Send every call through a TURN server, keeping the server's address out of the SDP. | 5209 |

## Deployment

| File | Demonstrates | Port |
| --- | --- | --- |
| [`native-aot.cs`](native-aot.cs) | Publish the echo server as one Native AOT executable with its bundled libopus. | 5210 |
| [`observability.cs`](observability.cs) | Print the logs, metrics, call setup traces, and health checks every call produces. | 5219, 5220 (SIP) |

## In Your Own App

The examples reference the projects in this repository with `#:project`. In your own app,
reference the packages instead:

```bash
dotnet add package HPD-RealtimeMedia.AspNetCore  # browser and Twilio calls in ASP.NET Core, with SIP
dotnet add package HPD-RealtimeMedia.Hosting     # SIP and LiveKit calls on the generic host, no web server
npm install @hpd/realtime-media-client
```

Both hosting packages bring in `HPD-RealtimeMedia`, which holds every call kind and route.
`browser-client.cs`, `bridge-call.cs` and `listen-to-tab.cs` load the client's built ES modules from `typescript/hpd-realtime-media-client`;
build them once with `npm install && npm run build` in that folder.

## Tests

`HPD.RealtimeMedia.Examples.Tests` builds every example and fails on any warning, runs
`sip-answer.cs` with `sip-dial.cs --check`, and calls `phone-agent.cs` from a SIP endpoint:

```bash
HPD_EXAMPLES_TESTS=1 dotnet test dotnet/shared/test/HPD-RealtimeMedia/HPD.RealtimeMedia.Examples.Tests
```
