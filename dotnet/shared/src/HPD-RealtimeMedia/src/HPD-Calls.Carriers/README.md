# HPD-Calls.Carriers

Carrier-neutral phone calls for HPD realtime media. `CarrierCall` runs a call over a carrier's
media WebSocket, such as Twilio Media Streams: G.711 decode and encode, resampling to the call's
rate, timestamp-gap concealment, optional paced inbound playout, outbound pacing with mark-based
drift correction, clear for barge-in, and DTMF both ways: the carrier's digit events in, optional
in-band detection on the inbound audio (`Audio.DetectInBandDtmf`, deduplicated against the carrier's
events), and `Dtmf.SendAsync` out as dual tones queued whole behind the outbound audio
(`SendDtmfAsTones`, on by default). `CarrierCallEndpoint` turns carrier
webhooks and media sockets into calls run by a `CallHost`, with signed single-use stream
tokens, independent of any web framework; `CarrierCallsBuilder` collects its settings.

Provider packages, such as `HPD-Calls.Carriers.Twilio`, derive from `Carrier` and implement
`ICarrierProtocol`; they add themselves through extension methods on `CarrierCallsBuilder`.

## Install

```bash
dotnet add package HPD-Calls.Carriers
```

## Use When

Use this package to answer phone calls through a carrier's media streams, or to write a provider
package for a carrier. Web frameworks map `CarrierCallEndpoint` onto their routes.
