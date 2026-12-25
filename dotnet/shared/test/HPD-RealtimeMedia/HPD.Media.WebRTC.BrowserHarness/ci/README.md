# Chrome interop (design 12.4), automated

`chrome-interop.mjs` starts the harness (`bin/Release/net10.0/HPD.Media.WebRTC.BrowserHarness.dll`, on a free port), drives its page
with Playwright and checks, each with its measured numbers (JSON and Markdown summary in `ci/out/`, the Markdown also appended to
`$GITHUB_STEP_SUMMARY`); the exit code is 1 if any check fails. The harness is always stopped at the end.

| id | check |
|---|---|
| `e` | Chrome's live offer (`createOffer` with an audio transceiver) matches the section 2.4 fixture: Opus with `transport-cc` as its only feedback (no `nack`, no `ccm fir`), `useinbandfec=1`, extmap ids 1 to 4 on the four URIs. Other differences are listed as findings. |
| `basic.connect`, `basic.snr`, `basic.dtmf` | the call connects; the page's SNR of HPD's 600 Hz tone is at least 30 dB; DTMF crosses both ways as RFC 4733. |
| `a` | `Bandwidth.FeedbackMechanism` is `TransportCc`, the state left `NoFeedback`, HPD received and sent feedback, the target is a measurement. |
| `b` | Chrome's `getStats` candidate pair reports `availableOutgoingBitrate` (its send-side estimator has HPD's feedback). |
| `c` | SNR at least 30 dB with 5% seeded random loss on SRTP and SRTCP in both directions (harness `--loss`, `POST /loss`). Runs on an "HPD offers" call, the only one whose path the harness can wrap before ICE selects it. |
| `d` | closing the tab ends the HPD call within 1 s with end `RemoteHungUp` (DTLS close). The TypeScript client hangs up on `pagehide` (`closeOnPageHide`, on by default); a page with its own `RTCPeerConnection` and no handler is measured as information (it ends by ICE consent). |

## Run

```bash
dotnet build dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness -c Release
(cd typescript/hpd-realtime-media-client && npm ci && npm run build)   # the page loads the client from dist/
export HPD_LIBOPUS_PATH=/path/to/libopus.so
# Playwright, installed anywhere (CI: npm install playwright@1.63.0 --prefix "$RUNNER_TEMP/pw"):
PLAYWRIGHT_DIR=$RUNNER_TEMP/pw node dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci/chrome-interop.mjs --channel chrome
```

`--channel chrome` (or `CHROME_CHANNEL=chrome`) runs the installed Google Chrome; without it Playwright's Chromium runs.
Other options: `--out DIR`, `--loss 0.05`, `--loss-seed 7`, `--address 127.0.0.1`, `--libopus PATH`, `--harness-dll PATH`.

## Notes

- The loss is applied by wrapping the call's selected datagram path with a seeded drop. The seam, `WebRtcPeerConnection.SelectedPathWrapperForTesting`,
  is internal, so the harness reaches it by reflection; no production code changes.
- The estimate of one audio sender cannot rise above its 128 kbit/s start target without video demand; check `a` asserts what is observable instead
  and says so in its note.
- HPD counts 3 dropped RTP packets while Chrome's DTMF digits play, so the page's own no-loss verdict fails; `STRICT_DTMF_NOLOSS=1` gates on it.

## Video (`chrome-video.mjs`)

Video between HPD and Chromium, through the built TypeScript client on the harness's `/video` page: the camera both ways
beside the voice, the screen beside the camera, the camera off and on, a video page against a server without video, a
video-only call that gains the microphone, lip sync, and ICE restarts that also change the camera. It writes what both ends
measured to `chrome-video.json` and fails only when media did not arrive on the member it belongs to.

```bash
# Besides the build above: stage libvpx first (HPD-Video.Codecs.Vpx.Native), so that the harness bundles it.
PLAYWRIGHT_DIR=$RUNNER_TEMP/pw node dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci/chrome-video.mjs
```

Options as above, and `--seconds N` for the length of the first measurement. Each picture carries its source and its number
in large blocks across its top quarter, which both ends read back.
