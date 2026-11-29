# Local PBX interop

Interop tests of the SIP media profile (`SipSdpNegotiator`, `SipRtpMedia`) against a real Asterisk and FreeSWITCH
in Docker. Calls are driven by `ScriptedSipPeer`, a test-only SIP user agent over raw UDP (no authentication, no
REGISTER, no TCP/TLS). It is not the library's SIP stack.

| File | What it is |
| --- | --- |
| `ScriptedSipPeer.cs` | UAC and UAS with the RFC 3261 transaction behavior PBXs need: INVITE retransmitted at T1 doubling until 1xx, Timer B, ACK for 2xx (and retransmitted 2xx) and for errors, re-INVITE, BYE, CANCEL, OPTIONS, 2xx retransmitted until ACK, offer-less INVITE (offer in 200, answer in ACK), early media from 183, rport (RFC 3581) |
| `SipWireMessage.cs` | SIP message parser and writer: compact headers, folding, multiple Via, quoted display names, Content-Length in bytes |
| `PbxHarness.cs` | Environment variables, `[PbxFact]`/`[PbxTheory]` (skip when no PBX is reachable), AMI and event-socket originate |
| `PbxInteropTests.cs` | The PBX tests (`Category=Pbx`) |
| `CapturedOfferVectorTests.cs` | Answers every `captured/*.sdp` with default options; runs without Docker |
| `ScriptedSipPeerLoopbackTests.cs`, `SipWireMessageTests.cs` | The peer against itself over loopback and a lossy relay, and parser edge cases; run without Docker |
| `pbx/` | `docker-compose.yml` and the PBX configurations |
| `captured/` | Offers the PBXs sent (originate, and the 200 of an offer-less INVITE), kept as vectors |

## Run

```sh
cd Interop/pbx
docker compose up -d                 # or: docker compose up -d asterisk
cd ../..                             # the test project directory

HPD_PBX=asterisk   dotnet test --filter Category=Pbx
HPD_PBX=freeswitch dotnet test --filter Category=Pbx

cd Interop/pbx && docker compose down
```

Without `HPD_PBX`, or when the PBX does not answer SIP OPTIONS within 4 s or its control port refuses connections,
every PBX test is skipped with the reason. Run the PBX tests one PBX at a time; they share the UAS port.

### Images

| Service | Image | Notes |
| --- | --- | --- |
| `asterisk` | `andrius/asterisk:22.11.0_debian-trixie` | Asterisk 22.11.0 LTS, pjsip, res_srtp (libsrtp 2.7.0); amd64 and arm64 |
| `freeswitch` | `safarov/freeswitch:1.11.3` | FreeSWITCH 1.11.3; amd64 only, runs emulated on Apple silicon |

### Ports (published on `HPD_PBX_BIND`, default 127.0.0.1)

| Port | Asterisk | FreeSWITCH |
| --- | --- | --- |
| SIP (UDP) | 5060 (advertises the published address), 5062 (advertises the container address, for latching) | 5080 |
| Control (TCP) | 5038 AMI (`hpd` / `hpd-interop`) | 8022 → 8021 event socket (`ClueCon`); macOS launchd holds host port 8021 |
| RTP/RTCP (UDP) | 10000-10019 | 10100-10119 |

### Environment variables

| Variable | Default | Meaning |
| --- | --- | --- |
| `HPD_PBX` | (unset: skip) | `asterisk` or `freeswitch` |
| `HPD_PBX_HOST` | `127.0.0.1` | Where the published ports are |
| `HPD_PBX_SIP_PORT` | 5060 / 5080 | SIP port |
| `HPD_PBX_LATCH_SIP_PORT` | 5062 / 5080 | SIP port of calls whose SDP advertises the container address |
| `HPD_PBX_CONTROL_PORT` | 5038 / 8022 | AMI or event socket |
| `HPD_PBX_LOCAL_SIP_PORT` | 5070 | The test's UAS port, which the PBX dials when it originates |
| `HPD_PBX_MEDIA_ADDRESS` | the address of the interface that routes outward | Advertised in Via, Contact, and SDP; containers must reach it |
| `HPD_PBX_EXPECT_NAT` | `1` | `0` drops the latching test's NAT assertions (Linux bridge networks have no NAT) |
| `HPD_PBX_RECAPTURE` | (unset) | `1` overwrites existing `captured/*.sdp` |
| `HPD_PBX_AMI_USER`, `HPD_PBX_AMI_SECRET`, `HPD_PBX_ESL_PASSWORD` | the compose values | Control credentials (local test values) |
| `HPD_PBX_EXTERNAL_IP` (compose) | `127.0.0.1` | The address the PBX advertises for its published ports |
| `HPD_PBX_BIND` (compose) | `127.0.0.1` | Host interface the ports are published on |

## What the tests prove

| Test | Asterisk | FreeSWITCH |
| --- | --- | --- |
| PCMU through `Echo()` / `echo`, median SNR ≥ 30 dB | 39.5 dB | 39.5 dB |
| RFC 4733 both ways: we send `1234#`; `Read()` → `SendDTMF(${DIGITS}#)` / `read` → `send_dtmf`; the PBX's BYE gets 200 | `1234#` | `1234#` |
| SDES required (`RTP/SAVP`): AES_CM_128_HMAC_SHA1_80 and _32, echo SNR | both, 39.5 dB | both, 39.5 dB |
| SDES optional suites | all rejected with 488 (see below) | AES_256 80/32, AEAD_AES_128/256_GCM; AES_192 not attempted (see below) |
| SDES best effort (`RTP/AVP` + `a=crypto`, the library default) | SRTP with `media_encryption_optimistic`; plain RTP from a plain endpoint | 488 (see below) |
| Latching: the PBX advertises its 172.x address; media flows only through the latched NAT source | latched | latched (after ~10 s, see below) |
| Separate RTCP with RTT | RTT measured | our reports reach it; no RTT (see below) |
| rtcp-mux with RTT | RTT measured | RTT measured |
| Hold (`sendonly` re-INVITE → `recvonly`) and resume | yes | yes |
| SDES rekey through a re-INVITE | yes | yes |
| Offer-less INVITE (offer in 200, answer in ACK) | yes | yes (`enable-3pcc`) |
| Early media: 183 with SDP and a tone, then 200 | yes | yes |
| Comfort noise offered | answered on PT 13 | answered on PT 13 |
| PBX-originated calls (plain, SRTP, SRTP _32, all suites, mux): offer captured, answered, echo | yes | yes |

### Peer behavior the tests account for

- **Asterisk AES-192/256/GCM**: res_srtp builds those suites only with the menuselect options `ENABLE_SRTP_AES_192`,
  `ENABLE_SRTP_AES_256`, and `ENABLE_SRTP_AES_GCM` (`res/res_srtp.c:40-59`). They are off in this image, so Asterisk
  answers 488.
- **FreeSWITCH AES-192**: its bundled libsrtp, built without `OPENSSL_KDF`, sets `kdf_keylen = 46` for every key
  longer than 30 bytes (`libs/srtp/srtp/srtp.c`, `srtp_stream_init_keys`). AES-192 keys then go through the AES-256 PRF,
  zero-padded, which is not RFC 6188. FreeSWITCH answers the suite, then cannot decrypt (it logs `RTCP UNPROTECT ERR`).
  This library matches the RFC 6188 section 7.3/7.4 known answers.
- **FreeSWITCH best-effort SDES**: stock FreeSWITCH rejects `a=crypto` on `RTP/AVP` with 488 (`a=crypto in RTP/AVP,
  refer to rfc3711`, `switch_core_media.c`). With `NDLB-allow-crypto-in-avp` it answers the stream with port 0. A
  best-effort caller has to re-offer without crypto after the 488.
- **FreeSWITCH speaks only after it hears the peer**: its media loop is driven by reads. Until RTP arrives it sends one
  frame per read timeout (about every 5 s). The latching test therefore sends from the start and waits for its own echo.
- **FreeSWITCH separate RTCP**: RTCP auto-adjust latches onto FreeSWITCH's own wake-up datagrams on its RTCP socket
  (`Auto Changing audio RTCP port from <peer> to <its own address>`). Every report then goes to itself.

## Troubleshooting

- **Tests skip "no SIP response to OPTIONS"**: run `docker compose ps` (both services should be `healthy`) and
  `docker compose logs asterisk`. Check that nothing else holds UDP 5060/5080 on the host.
- **Calls connect but there is no audio**: the PBX must reach `HPD_PBX_MEDIA_ADDRESS`. If the host has no outward
  route, the default falls back to 127.0.0.1, which a container cannot reach. Set it to the host's LAN address, or to
  the address `getent hosts host.docker.internal` prints inside the container.
- **PBX-originated tests time out**: the PBX dials `sip:hpd@<HPD_PBX_MEDIA_ADDRESS>:5070`. Make sure 5070 is free and
  the host firewall allows inbound UDP from Docker.
- **Port 8021 already in use**: on macOS launchd owns it, which is why the event socket is published on 8022.
- **FreeSWITCH is slow to start on Apple silicon**: the image is amd64 only and runs emulated. Wait for `healthy`.
- **Logs**: `docker exec hpd-interop-asterisk asterisk -rx "pjsip set logger on"` or
  `docker exec hpd-interop-freeswitch fs_cli -x "sofia global siptrace on"`, then `docker compose logs -f`.
- **Linux hosts**: bridge networking has no NAT between host and container, so the latch is a no-op. Set
  `HPD_PBX_EXPECT_NAT=0`.
