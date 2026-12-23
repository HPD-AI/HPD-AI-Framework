# HPD-Media.Rtp.Video.Sdp

SDP rules of the VP8 and H.264 payload formats for HPD realtime media: the formats HPD offers, how fmtp is matched and
answered, and what a peer's fmtp limits. The package is not published yet: it ships with `VideoPipeline` (V-S4).

## Use

```csharp
SdpMediaFormat[] formats = VideoSdpCapabilities.CreateFormats(VideoSdpCapabilities.H264, firstPayloadType: 96);
```

- `VideoSdpCapabilities`: the H.264 capability list and the SDP formats of video codec capabilities, with `nack`,
  `nack pli`, `ccm fir` and `transport-cc` feedback. `CreateFormats` leaves the payload type after each format free for
  retransmission; it creates no RTX format.
- `VideoSdpFormatRules.Default`: the `ISdpFormatRules` of VP8 and H.264, for `SdpMediaNegotiator`. With audio and RTX,
  compose `AudioSdpFormatRules.WithRtx.With(VideoSdpFormatRules.Default)`.
- `VideoSdpParameters`: reads `H264Parameters` and `VideoEncoderLimits` from fmtp, and with `TryReadParameterSets`
  the peer's `sprop-parameter-sets`. It takes both sides' fmtp and returns only the sets of the negotiated profile and
  level (RFC 6184 section 8.2.2), so none of the others can be used by mistake. It returns false for a broken list: more
  than 32 sets or 4,096 bytes, a part that is not a parameter set, or a PPS without its SPS.

## Rules

- **VP8** matches by name and clock rate. `max-fs` and `max-fr` say what their side receives and are never combined.
- **H.264** matches by name, clock rate, profile class and an equal `packetization-mode`. The answer copies the offer's
  profile bytes and writes `level-asymmetry-allowed=1` and `packetization-mode`. An absent `profile-level-id` is Baseline
  level 1, an absent `packetization-mode` is 0, and `sprop-parameter-sets` is never written.
- `red`, `ulpfec` and `flexfec-03`, and RTX for them, are left unanswered.
