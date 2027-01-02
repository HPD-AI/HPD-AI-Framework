# HPD-Calls.Sip

SIP media for HPD realtime media: the SIP SDP offer/answer profile for one audio stream and the
RTP media binding a SIP call runs on. SIP signaling (transactions, dialogs, registration,
authentication) is not part of this package; it hands this package the SDP bodies of INVITE,
re-INVITE, UPDATE, 183, 200, and ACK, and sends the SDP this package writes.

Native AOT and trim safe.

## Install

```bash
dotnet add package HPD-Calls.Sip
```

## What It Provides

- `SipMediaOptions`: codecs (G.711 µ-law and A-law by default), RFC 4733 telephone events on
  payload type 101, optional RFC 3389 comfort noise, packet time, how the audio is encoded (`Encoding`), single-codec answers, rtcp-mux
  policy, SDES mode and suites, hold style, latching, media timeout, idle fill, DTMF, jitter
  buffer, pacing, and the host resolver for FQDN connection addresses.
- `SipSdpNegotiator`, one per dialog:
  - `CreateOffer(direction)` writes the initial INVITE offer, the 200 OK offer to an INVITE
    without SDP, and hold (`sendonly`, or `sendonly` with `c=0.0.0.0` for
    `SipHoldStyle.LegacyZeroAddress`) and resume re-offers.
  - `ApplyAnswerAsync(answer, provisional)` applies a 183 answer for early media, then a 200
    answer that keeps or replaces it, or the ACK answer to an offer-less INVITE.
  - `AnswerAsync(offer, preferred)` answers initial offers and re-offers. It keeps the offer's
    m-lines, accepts the first usable audio line with the offer's profile (`RTP/AVP`, `RTP/SAVP`,
    `RTP/AVPF`, `RTP/SAVPF`), and rejects video, T.38 (`m=image`), `m=text`, further audio lines,
    multicast, and DTLS-SRTP lines with port 0, keeping each line's media token, transport, and
    formats. It answers with one codec plus the matching telephone-event and comfort-noise formats.
  - Descriptions are parsed by the tolerant `SdpParser` and written by `SdpWriter` from
    `HPD-Media.Sdp`.
  - Every exchange returns `SipNegotiatedMedia`: the media map, remote RTP and RTCP addresses
    (RFC 3605 `a=rtcp`, else RTP port + 1), rtcp-mux, the remote hold form, SRTP material and
    suite, the send packet time (the peer's `a=ptime` clamped to its `a=maxptime` and to what the
    codec carries), and `SipMediaChange` flags saying what changed.
  - The `o=` version increases only when the local description changes, and local SDES keys stay
    the same until the suite changes or `RenewKeys()` is called, so an unchanged re-offer gets a
    byte-identical answer.
- `SipRtpMedia`: binds the RTP/RTCP port pair (even/odd, from a `UdpPortRange` or any free pair),
  starts an `RtpTransport` and its `AudioPipeline` for the negotiated media with symmetric RTP latching, separate RTCP
  or rtcp-mux (closing the RTCP socket once mux is in use), SDES keying or plain RTP, and applies
  later exchanges in place (new remote, hold and resume, new codecs, new keys) or with a
  replacement pipeline when the change needs one.
- `SipSdpException` with `SipSdpFailure` (`Malformed`, `NoAudio`, `NoCommonCodec`,
  `CryptoRequired`, `CryptoUnusable`, `AnswerMismatch`, `UnsupportedTransport`) for descriptions
  that cannot be used, so the signaling can answer 488.

Hold is detected in every form peers send: `sendonly`, `recvonly`, and `inactive` at the media or
session level, `c=0.0.0.0` (sending is suspended whatever the attribute), and port 0 on the
accepted stream (`SipMediaChange.Removed`).

## SDES

`SdesMode.Off` (the default) offers plain `RTP/AVP`, which every PBX and trunk accepts.
`SdesMode.BestEffort` offers `RTP/AVP` with `a=crypto` lines for
`AES_CM_128_HMAC_SHA1_80`, `AES_256_CM_HMAC_SHA1_80`, and `AES_CM_128_HMAC_SHA1_32`, and falls back
to plain RTP when the peer answers without a key. Answers accept those suites plus AES-192 and
AEAD AES-128/256-GCM; lines with several keys, `KDR`, `UNENCRYPTED_*`, `UNAUTHENTICATED_SRTP`, or
`FEC_*` are skipped, and MKIs are accepted. A re-offer with a new key rekeys the running transport. Some peers refuse
`a=crypto` in an `RTP/AVP` offer: stock FreeSWITCH answers 488.

SDES keys travel in the SDP body, so they protect media only as well as the signaling protects
the SDP: `SdesMode.Required` is meaningful only when SIP runs over TLS.

## Example

```csharp
var options = new SipMediaOptions();
await using SipRtpMedia media = SipRtpMedia.Bind(options, IPAddress.Any, advertised: null, new UdpPortRange(40000, 40099));
var negotiator = new SipSdpNegotiator(options, media.LocalAddresses);

// Incoming INVITE with SDP
(string answer, SipNegotiatedMedia negotiated) = await negotiator.AnswerAsync(inviteSdp);
AudioPipeline pipeline = await media.StartAsync(negotiated, inbound: null);
// send `answer` in the 200 OK; read pipeline.InboundAudio, write pipeline.OutboundAudio

// Later re-INVITE (hold, resume, new address, new keys)
(string reAnswer, SipNegotiatedMedia updated) = await negotiator.AnswerAsync(reInviteSdp);
pipeline = await media.ApplyAsync(updated);
```

## SIP Endpoint

`SipEndpoint` answers and places calls through trunks and runs each call through a `CallHost`.

- **One public address.** `SipEndpointOptions.PublicAddress` fills every listener's public host
  and, when it is an IP address, the advertised media address; values that contradict it throw.
  `SipListenerOptions.Many(endPoint, Udp, Tcp)` builds one listener per transport.
- **Presets.** `SipTrunkPresets.TwilioElasticSipTrunking(...)` and `SipTrunkPresets.Telnyx(...)`
  set the provider's documented addresses, transports, source ranges, number format, and limits.
  Override any value with `with`.
- **One way to dial.** The endpoint is an `ICallDialer` for the routes `sip:<trunk>` and
  `sip`. Dial parameters travel as `X-` headers.
- **Startup checks.** `StartAsync` logs a configuration summary, then warns about setups that
  connect calls without audio or let anyone call. The checks read configuration only.

## Logging And Metrics

Set `SipEndpointOptions.LoggerFactory`. The endpoint logs under `HPD.Calls.Sip.SipEndpoint`, its
calls under `HPD.Calls.Sip.SipCall`, and the SIP stack under `HPD.Media.Sip.*`, unless
`Stack.LoggerFactory` sets another factory.

- **Event ids** are stable and lie in 3000-3299.
- **Information:** endpoint started (with the summary) and stopped, trunk registered and
  unregistered.
- **Warning:** the startup checks, lost registrations, and faults; **Error:** a `Ring` decision on
  a host whose handler starts on connect.
- **Personal data and secrets:** numbers and URIs appear only at Debug unless
  `LogCallerIdentity` is set. Passwords and digest responses never appear.

Metrics go to the `HPD.RealtimeMedia` meter (`MeterFactory`, or the process-wide meter):
`hpd.sip.trunk.registered` (tags `endpoint`, `trunk`), `hpd.sip.authentication.refused` (tags
`endpoint`, `limited`), and `hpd.calls.refused` (tags `route`, `reason`) for the calls the endpoint
refuses. `Name` sets the `endpoint` tag.

## Use When

Use this package to run the media of a SIP call: to create and answer SDP for a PBX, a carrier
trunk, or a SIP phone, and to send and receive the call's RTP audio and DTMF.
