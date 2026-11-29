# Local PBX interop

Two interop suites run against a real Asterisk, FreeSWITCH, and Kamailio in Docker:

- **SIP media profile** (T-S5, `PbxInteropTests`): `SipSdpNegotiator` and `SipRtpMedia` driven by `ScriptedSipPeer`, a
  test-only SIP user agent over raw UDP. It lives in `test/HPD-RealtimeMedia/Shared/Sip`, is compiled into this project
  and `HPD.Media.Sip.Tests`, and never references `HPD.Media.Sip`, so tests compare the stack against an independent
  implementation (an architecture test enforces this).
- **SIP signaling core** (T-S6, `SipStack*Tests`): `SipStack` from `HPD-Media.Sip` drives registrations, calls, and
  requests over UDP, TCP, and TLS, with real RTP through `SipStackMediaHandler`, a test adapter that implements
  `ISipSessionDescriptionHandler` on top of `SipSdpNegotiator` and `SipRtpMedia`.

| File | What it is |
| --- | --- |
| `../../Shared/Sip/ScriptedSipPeer*.cs`, `../../Shared/Sip/SipWireMessage.cs` | The independent scripted peer and its message parser/writer |
| `PbxHarness.cs` | Environment variables, `[PbxFact]`/`[PbxTheory]` (skip when no peer is reachable), AMI, event socket, Kamailio JSON-RPC, Docker CLI control |
| `PbxInteropTests.cs` | The T-S5 media tests (`Category=Pbx`; Asterisk and FreeSWITCH) |
| `SipStackMediaHandler.cs` | The offer/answer adapter: SDP through `SipSdpNegotiator`, media through `SipRtpMedia` |
| `SipStackPbxHarness.cs` | Scenario runner (stacks with traces, dumped on failure), call and audio helpers |
| `SipStackRegistrationTests.cs` | REGISTER over UDP/TCP/TLS with refresh and unregister, 423, Contact rewrite through NAT, RFC 5626 outbound, qualify, OPTIONS pinger |
| `SipStackCallTests.cs` | Digest-challenged calls with echo SNR and BYE both ways, inbound calls over the registration flow (Kamailio: forked), TLS + SDES, CANCEL, 100rel, session timers, PBX hold, REFER both ways, large re-INVITE over TCP |
| `SipStackDigestTests.cs` | The peers' digest challenge formats and our answers, stale nonces, SHA-512-256 (Kamailio) |
| `SipStackDnsTests.cs` | NAPTR/SRV through CoreDNS and failover when Asterisk is stopped |
| `CapturedOfferVectorTests.cs` | Answers every `captured/*.sdp` with default options; runs without Docker |
| `ScriptedSipPeerLoopbackTests.cs`, `SipWireMessageTests.cs` | The peer against itself over loopback and a lossy relay, and parser edge cases; run without Docker |
| `pbx/` | `docker-compose.yml`, the peer configurations, `make-certs.sh` |
| `captured/` | Offers the PBXs sent (originate, and the 200 of an offer-less INVITE), kept as vectors |

## Run

```sh
cd Interop/pbx
./make-certs.sh                      # once: test CA and server certificates into pbx/certs (git-ignored)
docker compose up -d                 # every service; the Kamailio and DNS scenarios need Asterisk and FreeSWITCH too
cd ../..                             # the test project directory

HPD_PBX=asterisk   dotnet test --filter Category=Pbx
HPD_PBX=freeswitch dotnet test --filter Category=Pbx
HPD_PBX=kamailio   dotnet test --filter Category=Pbx

cd Interop/pbx && docker compose stop
```

Without `HPD_PBX`, or when the peer does not answer SIP OPTIONS within 4 s or its control port refuses connections,
every PBX test is skipped with the reason (`HPD_PBX=kamailio` also probes Asterisk, which hosts the dialplan behind it).
Run one `HPD_PBX` value at a time; tests share ports and some pause, stop, or restart containers (the OPTIONS pinger
pauses the peer under test; the DNS scenario stops and restarts Asterisk). `HPD_PBX_TRACE=1` writes every SIP trace
(credentials and SDES keys redacted) even for passing scenarios.

### Images

| Service | Image | Notes |
| --- | --- | --- |
| `asterisk` | `andrius/asterisk:22.11.0_debian-trixie` | Asterisk 22.11.0 LTS, pjsip, res_srtp (libsrtp 2.7.0); amd64 and arm64 |
| `freeswitch` | `safarov/freeswitch:1.11.3` | FreeSWITCH 1.11.3; amd64 only, runs emulated on Apple silicon |
| `kamailio`, `kamailio-sha512` | `ghcr.io/kamailio/kamailio-ci:6.1.6-alpine` | Kamailio 6.1.6; native amd64 and arm64. Docker Hub's `kamailio/kamailio-ci` stops at 5.5 (2021) and is amd64 only; the project publishes on ghcr.io |
| `coredns` | `coredns/coredns:1.12.2` | CoreDNS 1.12.2, zone `hpd.test`; amd64 and arm64 |

The services share the network 172.29.250.0/24 (Asterisk .10, FreeSWITCH .11, Kamailio .12, CoreDNS .13, Kamailio
SHA-512-256 .14): Asterisk trusts Kamailio by address and Kamailio sends calls from Asterisk to the registered contacts.

### Ports (published on `HPD_PBX_BIND`, default 127.0.0.1)

| Port | Asterisk | FreeSWITCH | Kamailio | CoreDNS |
| --- | --- | --- | --- | --- |
| SIP UDP and TCP | 5060 (advertises the published address), UDP 5062 (advertises the container address, for latching) | 5080 (profile `hpd`), 5090 (profile `hpd-auth`: auth-calls, timers, 100rel) | 5066 (5067: SHA-512-256 registrar) | |
| SIP TLS | 5061 | 5081 | 5069 | |
| Control (TCP) | 5038 AMI (`hpd` / `hpd-interop`) | 8022 → 8021 event socket (`ClueCon`); macOS launchd holds host port 8021 | 8090 JSON-RPC over HTTP (`/RPC`) | |
| DNS | | | | 15353 UDP and TCP (macOS mDNSResponder holds 5353) |
| RTP/RTCP (UDP) | 10000-10039 | 10100-10139 | | |

### Test credentials (local values in the configurations; environment variables override them in the tests)

| Peer | User | Used for |
| --- | --- | --- |
| Asterisk | `hpd-reg`, `hpd-reg-tcp`, `hpd-reg-tls`, `hpd-reg-nat` | Registration per transport (AOR minimum 120 s, max 2 contacts, qualify 15 s) |
| Asterisk | `hpd-auth` | Calls challenged with 401 |
| FreeSWITCH | `1000@hpd.test` | Registration (profile `hpd`) and calls challenged with 407 (profile `hpd-auth`) |
| Kamailio | `hpd-fork`, `hpd-kam` (db_text `subscriber`) | Registration (forking AOR) and calls challenged with 407 |

### Environment variables

| Variable | Default | Meaning |
| --- | --- | --- |
| `HPD_PBX` | (unset: skip) | `asterisk`, `freeswitch`, or `kamailio` |
| `HPD_PBX_HOST` | `127.0.0.1` | Where the published ports are |
| `HPD_PBX_SIP_PORT` | 5060 / 5080 / 5066 | SIP port of the peer under test |
| `HPD_PBX_LATCH_SIP_PORT` | 5062 / 5080 | SIP port of calls whose SDP advertises the container address |
| `HPD_PBX_CONTROL_PORT` | 5038 / 8022 / 8090 | AMI, event socket, or Kamailio JSON-RPC |
| `HPD_PBX_ASTERISK_SIP_PORT`, `HPD_PBX_ASTERISK_TLS_PORT`, `HPD_PBX_AMI_PORT`, `HPD_PBX_FREESWITCH_SIP_PORT`, `HPD_PBX_FREESWITCH_TLS_PORT`, `HPD_PBX_FREESWITCH_AUTH_PORT`, `HPD_PBX_ESL_PORT`, `HPD_PBX_KAMAILIO_SIP_PORT`, `HPD_PBX_KAMAILIO_TLS_PORT`, `HPD_PBX_KAMAILIO_SHA512_PORT`, `HPD_PBX_KAMAILIO_RPC_PORT`, `HPD_PBX_DNS_PORT` | the table above | Individual ports |
| `HPD_PBX_CERTS` | `Interop/pbx/certs` | The directory with `ca.crt` (the TLS tests trust it) |
| `HPD_PBX_DOCKER` | `~/.docker/bin/docker`, else `docker` | The Docker CLI the pause/stop scenarios run |
| `HPD_PBX_TRACE` | (unset) | `1` writes the SIP traces of passing scenarios too |
| `HPD_PBX_LOCAL_SIP_PORT` | 5070 | The test's UAS port, which the PBX dials when it originates |
| `HPD_PBX_MEDIA_ADDRESS` | the address of the interface that routes outward | Advertised in Via, Contact, and SDP; containers must reach it |
| `HPD_PBX_EXPECT_NAT` | `1` | `0` drops the latching test's NAT assertions (Linux bridge networks have no NAT) |
| `HPD_PBX_RECAPTURE` | (unset) | `1` overwrites existing `captured/*.sdp` |
| `HPD_PBX_AMI_USER`, `HPD_PBX_AMI_SECRET`, `HPD_PBX_ESL_PASSWORD` | the compose values | Control credentials (local test values) |
| `HPD_PBX_REG_PASSWORD`, `HPD_PBX_AUTH_PASSWORD`, `HPD_PBX_FS_PASSWORD`, `HPD_PBX_KAM_FORK_PASSWORD`, `HPD_PBX_KAM_PASSWORD` | the configuration values | SIP credentials (local test values) |
| `HPD_PBX_EXTERNAL_IP` (compose) | `127.0.0.1` | The address the PBX advertises for its published ports |
| `HPD_PBX_BIND` (compose) | `127.0.0.1` | Host interface the ports are published on |

## What the T-S5 media tests prove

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

## What the T-S6 signaling tests prove

`SipStack` against each peer (Asterisk 22.11.0, FreeSWITCH 1.11.3, Kamailio 6.1.6 with Asterisk behind it):

| Scenario | Asterisk | FreeSWITCH | Kamailio |
| --- | --- | --- | --- |
| Digest REGISTER over UDP, TCP, TLS; refresh; unregister removes the binding (AMI `PJSIPShowContacts`, ESL `sofia status`, JSON-RPC `ul.lookup`) | yes | yes | yes |
| Below the minimum: 423 and a retry with Min-Expires | no 423: Asterisk clamps to `minimum_expiration` (see below) | no 423: `sip-force-expires-min` grants 120 s | 423, retried with 120 |
| Contact rewritten to `received`/`rport` through Docker's NAT, old binding removed | yes (`hpd-reg`, `rewrite_contact=no`) | yes | yes |
| RFC 5626 outbound: Require: outbound, Flow-Timer, binding tied to the connection, CRLF keep-alive | | | yes |
| Outbound call challenged (401 / 407 / 407), echo SNR ≥ 30 dB, BYE from us and from the peer | 39.5 dB | 39.5 dB | 39.5 dB, through Kamailio's double Record-Route |
| Inbound call to the registered contact over UDP and TCP, on the registration flow, echo | yes | yes (`tcp-always-nat`) | forked to two registrations; the first answers, Kamailio CANCELs the other |
| SIP over TLS with SDES required, echo | 39.5 dB | 39.5 dB | |
| CANCEL while ringing → 487; CANCEL racing the answer (487, or the crossing 2xx ACKed and BYEd) | yes | yes | yes |
| 100rel: reliable 183 with early media, PRACK, 200 | yes | yes (`hpd-auth`) | |
| Session timers (90 s): the peer refreshes; we refresh | UPDATE at 45 s both ways | re-INVITE / UPDATE at 45 s | |
| PBX-initiated hold (`uuid_hold`, sendonly → recvonly) and resume | | yes | |
| REFER from the peer (blind) accepted, referred call placed, NOTIFY sipfrag 100 → 200 | `Transfer()` | `uuid_deflect` | |
| REFER from us (blind), NOTIFY 100 / 200 received | yes (`xfer-target`) | yes | |
| OPTIONS: the registrar's qualify answered; our pinger Up, Down while paused, Up again | yes | yes | yes |
| Re-INVITE over 1,300 bytes (eight SDES suites) moves to TCP | yes | yes | |
| Digest challenge formats recorded and answered in kind; stale nonce on a refresh; SHA-512-256 | MD5, opaque, stale=true | MD5, no opaque | MD5; SHA-512-256 on 5067 |
| NAPTR → SRV → A through CoreDNS; failover to FreeSWITCH while Asterisk is stopped (shared) | yes | yes | yes |

### Peer behavior the T-S6 tests account for

- **Asterisk never answers 423**: `res_pjsip_registrar` clamps an Expires below the AOR's `minimum_expiration` up to it
  (and lists the remaining lifetime, so a 120 s binding shows `expires=119`). The scenario checks the granted lifetime.
- **Asterisk `rewrite_contact=yes` on REGISTER** stores the source address (`;x-ast-orig-host=` keeps the original) and
  every 2xx lists the Contact of the first REGISTER, even after the client registered its public address and removed
  that one. `hpd-reg` therefore keeps the client's Contact (`rewrite_contact=no`); `hpd-reg-nat` keeps the rewrite and
  `Register_AutoRewrite_AgainstRegistrarThatRewritesContacts` documents how the stack handles it.
- **Asterisk REFER progress**: `res_pjsip_refer` reports a blind transfer when the transferee joins a bridge. A target
  that only runs `Echo()` on an answered channel never produces NOTIFY, so our REFER targets `xfer-target` (a `Dial`).
  Asterisk then leaves the transferor's call up; the transferor hangs up (RFC 5589 section 6.1).
- **Session timer refresher**: Asterisk as UAS of our refresher-less INVITE names itself (`refresher=uas`) and as UAC
  sends no refresher; FreeSWITCH always names the UAC. Each scenario picks the call direction that gives the role.
- **FreeSWITCH TCP registrations**: without `tcp-always-nat` FreeSWITCH opens a new connection to the registered Contact
  instead of using the registration connection (Docker Desktop lets it through, a real NAT would not).
- **FreeSWITCH ACK after a hold re-INVITE**: the call's media thread sends it, and with no RTP arriving while we are
  held it wakes only on its read timeout; the ACK and the resume re-INVITE can take 10-20 s while our 2xx is
  retransmitted.
- **FreeSWITCH stale nonces**: a nonce reused 72 s later (nc=3) is still accepted. Kamailio answers an expired nonce
  with a fresh challenge without `stale=true`; Asterisk sends `stale=true` (nonce lifetime 32 s).
- **Kamailio Path**: Kamailio is edge proxy and registrar in one box, so no Path is inserted; the outbound flow is the
  binding's connection (`Tcpconn-Id`).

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
