# HPD-RealtimeMedia examples

Each example is a .NET file-based app: one `.cs` file you run with `dotnet run`. Its header
comment says what it demonstrates, how to run it, and what you should see or hear.

Run them from the repository root with the .NET 10 SDK or later, for example:

```bash
dotnet run dotnet/shared/src/HPD-RealtimeMedia/examples/echo-call.cs
```

Browser examples serve a page on their own port; open it in Chrome on the same machine and click
**Call**. Wear headphones for the examples that play your voice back. On macOS, allow incoming
connections if the firewall asks, or the call cannot connect.

## Audio

| File | Demonstrates | Port |
| --- | --- | --- |
| [`echo-call.cs`](echo-call.cs) | Answer a call from Chrome and echo the caller's voice. | 5201 |
| [`tone-call.cs`](tone-call.cs) | Send your own audio (a 440 Hz tone) and measure the caller's level. | 5202 |
| [`record-call.cs`](record-call.cs) | Record each caller to a WAV file. | 5203 |
| [`play-file.cs`](play-file.cs) | Play a WAV file into each call, converted to the call's format. | 5204 |

## Calls

| File | Demonstrates | Port |
| --- | --- | --- |
| [`two-calls.cs`](two-calls.cs) | HPD places a call to itself over loopback; no browser. | none |
| [`bridge-call.cs`](bridge-call.cs) | Pair two browser callers and connect them with `AudioBridge`. | 5206 |
| [`own-signaling.cs`](own-signaling.cs) | Serve signaling from `HttpListener` instead of ASP.NET Core. | 5207 |
| [`dtmf-ivr.cs`](dtmf-ivr.cs) | Read the keys a browser caller presses (RFC 4733) and answer with DTMF of your own. | 5212 |
| [`phone-bridge.cs`](phone-bridge.cs) | Answer a phone call through Twilio and bridge it to a browser call with `AudioBridge`; needs a Twilio account and a public HTTPS tunnel. | 5211 |
| [`sip-answer.cs`](sip-answer.cs) | Answer SIP calls from a PBX, a trunk, or a softphone: echo plus a DTMF menu; no trunk needed on localhost. | 5213 (SIP) |
| [`sip-dial.cs`](sip-dial.cs) | Place a SIP call and print its progress and outcome; `--check` tests audio and DTMF against `sip-answer.cs`. | 5214 (SIP) |
| [`sip-browser-bridge.cs`](sip-browser-bridge.cs) | Bridge a browser call to a SIP call it places; one handler runs both kinds. | 5215, 5216 (SIP) |
| [`sip-transfer.cs`](sip-transfer.cs) | Answer a SIP call, then blind-transfer the caller with REFER when they press 1. | 5217 (SIP) |

## Clients And Networks

| File | Demonstrates | Port |
| --- | --- | --- |
| [`browser-client.cs`](browser-client.cs) | Call with `@hpd/realtime-media-client`, restart ICE, and compare client and server stats. | 5208 |
| [`relay-only.cs`](relay-only.cs) | Send every call through a TURN server, keeping the server's address out of the SDP. | 5209 |

## Deployment

| File | Demonstrates | Port |
| --- | --- | --- |
| [`native-aot.cs`](native-aot.cs) | Publish the echo server as one Native AOT executable with its bundled libopus. | 5210 |

## In Your Own App

The examples reference the projects in this repository with `#:project`. In your own app,
reference the packages instead:

```bash
dotnet add package HPD-RealtimeMedia
dotnet add package HPD-RealtimeMedia.AspNetCore
dotnet add package HPD-Audio.Carriers.Twilio # phone calls through Twilio
npm install @hpd/realtime-media-client
```

`browser-client.cs` loads the client's built ES modules from `typescript/hpd-realtime-media-client`;
build them once with `npm install && npm run build` in that folder.
