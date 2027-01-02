# The browser tests

Every script drives its pages over plain WebDriver (`webdriver.mjs`), with no package: it starts chromedriver, geckodriver or
safaridriver in a process group of its own and stops it with everything it started. chromedriver is told to leave out the three
switches it starts Chrome with that keep a page that is away as busy as one in front. The driver is `--driver`, else the one in
`CHROMEWEBDRIVER` or `GECKOWEBDRIVER` (GitHub's runners), else the one on the PATH; the browser is `--binary`
(`BROWSER_BINARY`), else the one the driver finds. Safari needs `sudo safaridriver --enable` once.

## Chrome interop (design 12.4)

`chrome-interop.mjs` starts the harness (`bin/Release/net10.0/HPD.Media.WebRTC.BrowserHarness.dll`, on a free port), drives its page
over WebDriver and checks, each with its measured numbers (JSON and Markdown summary in `ci/out/`, the Markdown also appended to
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
node dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci/chrome-interop.mjs
```

Options: `--driver PATH`, `--binary PATH`, `--out DIR`, `--loss 0.05`, `--loss-seed 7`, `--address 127.0.0.1`, `--libopus PATH`, `--harness-dll PATH`.

## Notes

- The loss is applied by wrapping the call's selected datagram path with a seeded drop. The seam, `WebRtcPeerConnection.SelectedPathWrapperForTesting`,
  is internal, so the harness reaches it by reflection; no production code changes.
- The estimate of one audio sender cannot rise above its 128 kbit/s start target without video demand; check `a` asserts what is observable instead
  and says so in its note.
- HPD counts 3 dropped RTP packets while Chrome's DTMF digits play, so the page's own no-loss verdict fails; `STRICT_DTMF_NOLOSS=1` gates on it.

## Browser video and recovery (`browser-video.mjs`): the acceptance run

Browser video between HPD and the browser, through the built TypeScript client on the harness's `/video` page, in the ten
paths of the V-S5 design, section 8, one call with the browser's own camera and microphone, and the recovery paths of the V-S8
design, rows 1 to 3 (the sound of a shared screen) and 11 to 15, each with its bar, in Chrome, Firefox or Safari. Every number is written, passed or not, to
`browser-video-<browser>.json` and `.md` (also appended to `$GITHUB_STEP_SUMMARY`), with the machine's load during each path;
a path that misses keeps a picture of its pages. The exit code is 1 when a bar is missed. A run takes about twenty minutes, ten
of them in rows 14 and 15: eight cuts of 25 or 60 s, each with a call to warm up and its recovery.

```bash
# Besides the build above: stage libvpx first (HPD-Video.Codecs.Vpx.Native), so that the harness bundles it.
node dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci/browser-video.mjs --browser chrome
```

Options: `--browser chrome|firefox|safari` (`BROWSER_NAME`, default Chrome); `--size WxH`; `--driver`, `--binary`, `--libopus PATH`,
`--out DIR`, `--harness-dll PATH` as above; `--send-queue MS` tries another `MaxSendQueue` than the default; `--address A` (default: the first LAN IPv4 address; HPD, the relay and the browser
must reach each other there); `--paths shaper,1,own,14` runs only those, `--without b5` all but that; `--reader elements` reads what arrives from elements
and Web Audio, as a browser without `MediaStreamTrackProcessor` does.

**Not run.** What cannot run in a browser is in one table at the top of the script, with the reason. A bar it names is written
as *not run*, counted apart, never as passed. What the browser can do is found out by the page (a connection of the page to
itself says what its statistics hold; path 13 sees whether another tab in front hides it) and written in the result. In Chrome
a missing statistic ends the run instead. A browser that plays sound only after a click is given one.

**The size** is 640x360 on a Mac and 1280x720 elsewhere (`--size`): a Mac runner has three processors and runs both ends of
the call, and at 1280x720 missed something in nearly every run. The bars are the same; the full size is tested on Linux. The
noise field and the flash square take the same share of the picture at both sizes.

**The source** is pictures of that size at 30 frames a second, made alike by `Source.cs` and `video-source.js`: the video it belongs to
and its number in 20 large blocks across the top quarter, a moving background of 16x16 tiles, a field of 8x8 blocks
(320x320 at 1280x720) that are new in every picture (at 1280x720 on a clean path Chrome sends about 2.5 Mbit/s for it, HPD 1.2 to 2.7), and a square that flashes
once a second. Each end computes the picture it should have received from the number, and compares it: HPD on every luma
sample, the page (in a worker, `video-watch.js`) on every third sample of every third row. The black and white of the number
blocks, as received, give the levels, so a capture that maps to limited range is not counted as error.

**The network** of paths 2 and 3 is a UDP relay in the harness (`UdpShaper.cs`). Calls on `/shaped/...` have the page's
candidates removed from the offer and HPD's candidate in the answer replaced by the relay's, so everything, the handshake
included, crosses it. Each direction has its own seeded random loss, then a bottleneck of so many bits of IP bytes a second
(IPv4 and UDP headers counted) with a 300 ms drop-tail queue, then a fixed delay. `--shaper-test` on the harness measures
rate, delay and loss with plain datagrams; the run starts with it.

| path | what runs | bars |
|---|---|---|
| 1 clean | camera both ways beside the voice, both ends keeping the size, about 20 s | in each direction: 95 % of the encoded frames decoded; no freeze (a gap that Chrome already captured is not counted); every picture of the full size and at least 30 dB. HPD's estimate over 1 Mbit/s |
| 2 loss | 5 % random loss, camera both ways, 25 s | every picture at least 27 dB (one whose noise field is wrong has 25.6 dB, one whose field is a picture old 20); frozen under 5 % of the time (`totalFreezesDuration` over first to last picture) |
| 3 narrow | 100 ms and 500 kbit/s each way; camera, screen and voice, 40 s | from 15 s the IP bytes offered to each link under 500 kbit/s on average, and its queue never full; the screen's rate at least the camera's; median tone SNR at least 30 dB |
| 4 off and on | the camera off and on five times, at both ends | a picture made after the camera came on within 2 s; no `concealedSamples` in the page; no gap in the call timeline and no packet lost in HPD |
| 5 camera and screen | both ways, camera first and screen first; then an audio section the client does not know of, with a 1500 Hz tone | each video on its own member or element; no 1500 Hz on `call.Audio` |
| 6 ICE restart | with the camera going off, then on | new ICE credentials; no gap over 2 s; no failed state or error |
| 7 lip sync | from 15 s, after `PauseAsync`, after a source underrun and after `ClearAsync` | median offset at most 80 ms: out by Chrome's `estimatedPlayoutTimestamp`, in by the `CaptureTime` of the page's flash and beep, less what Chrome said they were apart (the picture's time by Chrome's own sender reports, and the relay sees the beep in the size of the Opus packets). The same for an avatar (`call.PlayAsync(audio, video)`), before and after a pause, by its flash and beep as they leave the page's tracks |
| 8 no video | the client with a camera against `/offer` | video refused, audio both ways |
| 9 video only | `microphone: false, receiveAudio: false`, and `microphone: false`, then the microphone on | connects and shows the picture (its one audio section is the screen sound's); SNR at least 30 dB afterwards; no freeze |
| 10 receive requests | a server that does not read the page's camera, then reads it, then wants 320 wide at 10 a second (the page keeping its size: left to itself Chrome scales down from the smaller size it has adapted to); the page pauses the server's camera and asks for 320 wide; an audio call that calls `setReceiveVideo` | nothing encoded 2 s after connecting; a picture within 1 s of the read; a request followed within 1 s; the audio call's answer has one audio section and no data channel; a picture within 2 s of `setReceiveVideo`, the same ICE credentials and no more than 40 ms of sound concealed or missing. Then the server ends its picture and starts the next, twice: none at the page within 1 s and nothing more sent, the stream and a picture within 2 s; and what the page asks is `State.PeerRequest` within 1 s |

The harness's frame counts and the statistics on both sides are what "frames" and "freezes" are taken from; painted frames
are not counted. Path 1 reads the freeze counters while both sources run: HPD sends the last picture of a source that has
stopped again once a second (V-S4), which a receiver counts as frozen. Freezes and rates depend on the machine keeping up with software VP8 at 720p in both processes: read a
miss beside the load printed with its path.

| path | what runs | bars |
|---|---|---|
| own | `/browser`: the browser's own camera and microphone (the fake ones of a test run); camera off and on, a receive request from each side, `setReceiveVideo` during the call | each seen at the other end within its limit; the page hears HPD's tone; VP8 both ways; no error |
| 11 a device ends | camera, then microphone: unplugged with another there; then the last one unplugged, and one plugged in | back at HPD within 3 s with no new offer; with none, no offer before 3 s and then one that no longer sends it (by 4 s); back within 2 s of one appearing |
| 12 permission taken away | the camera's permission is denied; the devices change twice | one `media_denied`, `getUserMedia` not called again |
| 13 page hidden | another tab in front for 15 s | no picture sent to it from 6 s on; no gap in the voice either way; a picture within 1 s of its return |
| s1 screen sound to HPD | the page's own screen with a tone on each side (700 and 1100 Hz), passed to the client, with a microphone and without one | on `call.ScreenAudio`: each side's tone at least 25 dB SNR, and at least 25 dB above the other side's; flash and beep within 80 ms by `CaptureTime`. On `call.Audio`: the voice at least 30 dB, no tone of the screen, no gap |
| s2 screen sound from HPD | `call.PlayScreenAsync` of the server's numbered screen and a tone on each side (800 and 1300 Hz), with a microphone and without | the same at the page, sound and picture as they leave the page's tracks; no concealed sample of the voice |
| s3 a share ends | the page stops the share | picture and sound ended at both ends within 1 s; the voice goes on both ways without a gap |
| s4 a real tab | Chrome only: a tab with sound, shared through `getDisplayMedia` (a browser of its own, without the flags that answer for the user and mute), then closed | as s1, and as s3 when the tab is closed |
| 14 25 s without a network | media cut, and with signaling too; with the browser's `offline` and `online` events and without | the same call, media both ways within 5 s of the mend with the event and 10 s without; the camera at 90 % of its bitrate, each way, within 10 s more |
| 14b the same in a bridge | two pages joined, one through the relay; media cut 25 s, with the browser's `offline` and `online` events and without | row 14's bars, each way through the bridge |
| 15 60 s without a network | as row 14 | a new call, the same times, the page told with `restarted` |

The tones of a screen's sound are measured at their own frequency, to 0.05 Hz, as the voice's is. A level
change (the beep) is in a few windows of each second, so the figures are medians. Path s4 runs where the page finds that
`getDisplayMedia` gives a shared tab's sound; in Chrome, finding none is a miss. Sound and picture are measured under the
machine's load: a miss there is read beside it.

The devices of rows 11 and 12 are the page's own (`getUserMedia`, `enumerateDevices`, `queryPermission` and the device event,
which the client takes as options): they test HPD's client and server, not that a browser raises the events. The network of rows
14 and 15 is the harness's relay and its cut (`POST /net/cut?media=&signaling=`); cut signaling is answered by nothing at all.

**A bridge** (V-S8 design, section 7, rows 5 and 7 to 10; `bridge-paths.mjs` and `BridgeHarness.cs`): two pages of one
browser, each in a window of its own, call HPD, which joins them with `CallBridge`. In path b5 each page sends two pictures
and receives two, and HPD decodes four and encodes four: at 1280x720 that is too much for four processors, so read b5 there
with `--size 640x360`.

| path | what runs | bars |
|---|---|---|
| b5 | camera, screen and voice both ways; one page beeps and the other shows when the beep and its flash arrive | 95 % of the encoded pictures decoded and no freeze, each way; the voice; lip sync at the viewer at most 80 ms (the added delay is written); the screen's sound |
| b7 | a page with a camera and a SIP phone in the harness's process | the voice both ways; no picture decoded |
| b8 | the viewer asks for a smaller picture, for full size again, pauses and resumes | the sending page follows within 2 s and is back at full size; nothing decoded while paused; a picture within 2 s of the resume |
| b9 | a camera off and on, twice | gone at the viewer within 2 s, seen again within 2 s; no gap in the voice |
| b10 | the application plays a message to one side | that side hears it alone, then the other again; the other side hears no message and no gap |

## Waiting for a quiet machine, and stalls (`common.mjs`)

Every path prints the machine's load and how often HPD's process and the browser's page stood still (a thread that sleeps
5 ms and woke 20 ms late or more). A bar missed beside a stall of 40 ms or more says so, and is still missed. `--quiet-wait S`
(or `QUIET_WAIT`; 60 on a Mac, else off) makes each path wait up to that long until the processors are at most a quarter
busy, and prints what it found.

## LiveKit's client (`livekit-chrome.mjs`)

HPD in a LiveKit room against `livekit-client` in Chrome (only Chrome) (the harness's `/livekit` page): paths `1`, `3`, `6`, `both`,
`adaptive` and `7`, for rows 1, 3, 6 and 7 of the V-S6 design, section 9. The script starts its own server, from
`--livekit-server PATH` (or `LIVEKIT_SERVER`), else the `livekit/livekit-server:v1.14.1` image with host networking, and its
own STUN responder.

```bash
(cd dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci && npm ci)   # livekit-client, at the locked version
node dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci/livekit-chrome.mjs
```

`--paths 1,3` runs only those; `--out`, `--harness-dll`, `--address` as above.
