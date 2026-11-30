# HPD-Media.WebRTC

WebRTC signaling, provider registration, and ICE composition contracts for HPD realtime media infrastructure.

`FullIceDatagramPathFactory` hands out host candidates at once and queries every STUN and TURN server at once,
each within what is left of `IceDatagramPathOptions.GatheringTimeout` (5 s by default), so gathering ends by that
time however many servers there are. It then completes with every candidate found so far; a server that did not
answer costs its share of the time, not the call. With relay-only gathering and no TURN server answering, no
candidate is gathered. `IceDatagramPathOptions.LoggerFactory` reports gathering under
`HPD.Media.WebRTC.FullIceDatagramPathFactory` (event ids 5150-5199): one warning naming the servers that did not
answer, and warnings for servers that do not resolve, refuse a TURN allocation, or lack TURN credentials.

## Install

```bash
dotnet add package HPD-Media.WebRTC
```

## Use When

Use this package when you need realtime media or audio building blocks for HPD applications.
