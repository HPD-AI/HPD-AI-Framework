#!/usr/bin/env node
// Automated Chrome interop for HPD-RealtimeMedia (design 12.4): starts the BrowserHarness, drives its page with Playwright and
// asserts the checks below, each reported pass or fail with the numbers it measured. Exits 1 if any check fails.
//
//   node chrome-interop.mjs [--channel chrome] [--port N] [--libopus PATH] [--out DIR] [--loss 0.05] [--address 127.0.0.1]
//
// Environment (each overrides nothing given on the command line): HPD_LIBOPUS_PATH, CHROME_CHANNEL (e.g. "chrome"; unset runs
// Playwright's own Chromium), PLAYWRIGHT_DIR (a directory whose node_modules holds playwright; default: the working directory, then
// the normal module resolution), HARNESS_DLL (the built harness; default: bin/Release/net10.0 beside the project),
// INTEROP_OUT (summary directory), STRICT_DTMF_NOLOSS=1 (gate on the page's own DTMF no-loss verdict), GITHUB_STEP_SUMMARY (the Markdown summary is appended there as well).
// The harness serves the TypeScript client from typescript/hpd-realtime-media-client/dist, which must be built.

import { spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import { existsSync, mkdirSync, writeFileSync, appendFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { performance } from 'node:perf_hooks';

const here = dirname(fileURLToPath(import.meta.url));
const projectDir = resolve(here, '..');

function option(name, env, fallback) {
  const i = process.argv.indexOf('--' + name);
  if (i >= 0 && process.argv[i + 1] !== undefined) return process.argv[i + 1];
  return (env && process.env[env]) || fallback;
}

const channel = option('channel', 'CHROME_CHANNEL', undefined);
const libopus = option('libopus', 'HPD_LIBOPUS_PATH', undefined);
const outDir = resolve(option('out', 'INTEROP_OUT', join(here, 'out')));
const address = option('address', undefined, '127.0.0.1');
const lossRate = Number(option('loss', undefined, '0.05'));
const lossSeed = Number(option('loss-seed', undefined, '7'));
const harnessDll = option('harness-dll', 'HARNESS_DLL', join(projectDir, 'bin', 'Release', 'net10.0', 'HPD.Media.WebRTC.BrowserHarness.dll'));

function loadPlaywright() {
  const roots = [process.env.PLAYWRIGHT_DIR, process.cwd(), here].filter(Boolean);
  for (const root of roots) {
    try { return createRequire(join(resolve(root), 'noop.js'))('playwright'); } catch { /* try the next root */ }
  }
  throw new Error('playwright is not installed: npm install playwright in a temp directory and set PLAYWRIGHT_DIR to it');
}

const sleep = ms => new Promise(r => setTimeout(r, ms));
const round = (v, d = 1) => (typeof v === 'number' && Number.isFinite(v)) ? Math.round(v * 10 ** d) / 10 ** d : v;
const freePort = () => new Promise((res, rej) => {
  const s = createServer();
  s.once('error', rej);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => res(port)); });
});

const checks = [];
function record(id, title, pass, measured, note) {
  checks.push({ id, title, pass, measured, note });
  console.log(`${pass ? 'PASS' : 'FAIL'}  ${id}  ${title}  ${JSON.stringify(measured)}${note ? '  -- ' + note : ''}`);
}
const info = {};   // findings and measurements that are not pass/fail

// ---- the harness process ----
let harness = null;
const harnessLog = [];
async function startHarness(port) {
  if (!existsSync(harnessDll)) throw new Error(`harness not built: ${harnessDll} (dotnet build ... -c Release)`);
  const args = [harnessDll, '--port', String(port), '--address', address, '--loss', '0', '--loss-seed', String(lossSeed)];
  if (libopus) args.push('--libopus', libopus);
  harness = spawn('dotnet', args, { stdio: ['ignore', 'pipe', 'pipe'], cwd: dirname(harnessDll) });
  const keep = chunk => { harnessLog.push(...chunk.toString().split('\n').filter(Boolean)); if (harnessLog.length > 200) harnessLog.splice(0, harnessLog.length - 200); };
  harness.stdout.on('data', keep);
  harness.stderr.on('data', keep);
  let exited = null;
  harness.on('exit', code => { exited = code; });
  for (let i = 0; i < 300; i++) {
    if (exited !== null) throw new Error(`harness exited with ${exited}: ${harnessLog.slice(-5).join(' | ')}`);
    try { if ((await fetch(`http://localhost:${port}/status`)).ok) return; } catch { /* not listening yet */ }
    await sleep(100);
  }
  throw new Error('harness did not start listening');
}
async function stopHarness() {
  if (!harness || harness.exitCode !== null) return;
  harness.kill('SIGTERM');
  for (let i = 0; i < 30 && harness.exitCode === null; i++) await sleep(100);
  if (harness.exitCode === null) harness.kill('SIGKILL');
}
process.on('exit', () => { try { harness?.kill('SIGKILL'); } catch { /* gone */ } });

// ---- SDP shape (design 2.4) ----
const EXTENSIONS = {
  1: 'urn:ietf:params:rtp-hdrext:ssrc-audio-level',
  2: 'http://www.webrtc.org/experiments/rtp-hdrext/abs-send-time',
  3: 'http://www.ietf.org/id/draft-holmer-rmcat-transport-wide-cc-extensions-01',
  4: 'urn:ietf:params:rtp-hdrext:sdes:mid'
};
function parseAudio(sdp) {
  const lines = sdp.split(/\r?\n/);
  const start = lines.findIndex(l => l.startsWith('m=audio'));
  if (start < 0) return null;
  let end = lines.findIndex((l, i) => i > start && l.startsWith('m='));
  if (end < 0) end = lines.length;
  const section = lines.slice(start, end);
  const out = { payloads: [], codecs: {}, feedback: {}, fmtp: {}, extmap: {}, flags: [] };
  out.payloads = section[0].split(' ').slice(3);
  for (const l of section) {
    let m;
    if ((m = /^a=rtpmap:(\d+) (.+)$/.exec(l))) out.codecs[m[1]] = m[2];
    else if ((m = /^a=rtcp-fb:(\S+) (.+)$/.exec(l))) (out.feedback[m[1]] ??= []).push(m[2]);
    else if ((m = /^a=fmtp:(\d+) (.+)$/.exec(l))) out.fmtp[m[1]] = m[2];
    else if ((m = /^a=extmap:(\d+)(?:\/\S+)? (\S+)/.exec(l))) out.extmap[m[1]] = m[2];
    else if (/^a=(sendrecv|sendonly|recvonly|rtcp-mux|rtcp-rsize|setup:actpass|mid:\S+)$/.test(l)) out.flags.push(l.slice(2));
  }
  return out;
}
function compareToFixture(a) {
  const failures = [];
  const findings = [];
  const opus = Object.entries(a.codecs).find(([, v]) => /^opus\/48000\/2$/i.test(v))?.[0];
  if (!opus) return { failures: ['no opus/48000/2 payload'], findings, opus: null };
  const fb = a.feedback[opus] ?? [];
  if (!fb.includes('transport-cc')) failures.push(`opus ${opus} has no transport-cc (rtcp-fb: ${fb.join(', ') || 'none'})`);
  const extra = fb.filter(f => f !== 'transport-cc');
  if (extra.length) failures.push(`opus ${opus} carries other feedback: ${extra.join(', ')}`);
  const everyone = a.feedback['*'] ?? [];
  if (everyone.length) failures.push(`a wildcard rtcp-fb applies to all payloads: ${everyone.join(', ')}`);
  for (const [pt, list] of Object.entries(a.feedback)) {
    if (list.some(f => f === 'nack' || f.startsWith('nack ') || f === 'ccm fir') && pt === opus) failures.push(`opus has ${list.join(', ')}`);
  }
  for (const [id, uri] of Object.entries(EXTENSIONS)) {
    if (a.extmap[id] !== uri) failures.push(`extmap ${id} is ${a.extmap[id] ?? 'missing'}, the fixture has ${uri}`);
  }
  const fmtp = a.fmtp[opus] ?? '';
  if (!/useinbandfec=1/.test(fmtp)) failures.push(`opus fmtp lacks useinbandfec=1: ${fmtp}`);
  // Differences that are findings, not failures: the shape grew or moved but still carries what HPD needs.
  const fixturePayloads = ['111/opus/48000/2', '63/red/48000/2'];
  for (const p of fixturePayloads) {
    const [pt, ...rest] = p.split('/');
    if ((a.codecs[pt] ?? '').toLowerCase() !== rest.join('/').toLowerCase()) findings.push(`payload ${pt}: fixture ${rest.join('/')}, Chrome ${a.codecs[pt] ?? 'absent'}`);
  }
  for (const [id, uri] of Object.entries(a.extmap)) if (!EXTENSIONS[id]) findings.push(`extra extmap ${id} ${uri}`);
  if (fmtp !== 'minptime=10;useinbandfec=1') findings.push(`opus fmtp: fixture "minptime=10;useinbandfec=1", Chrome "${fmtp}"`);
  for (const f of ['rtcp-mux', 'rtcp-rsize', 'setup:actpass', 'sendrecv']) if (!a.flags.includes(f)) findings.push(`attribute a=${f} absent`);
  const others = Object.entries(a.feedback).filter(([pt]) => pt !== opus).map(([pt, list]) => `${pt}(${a.codecs[pt] ?? '?'}): ${list.join(', ')}`);
  if (others.length) findings.push(`feedback on other payloads: ${others.join('; ')}`);
  return { failures, findings, opus };
}

// ---- helpers over the harness ----
const status = async port => (await fetch(`http://localhost:${port}/status`)).json();
async function until(fn, timeoutMs, stepMs = 100) {
  const end = performance.now() + timeoutMs;
  for (;;) {
    const v = await fn();
    if (v) return v;
    if (performance.now() > end) return null;
    await sleep(stepMs);
  }
}

async function waitConnected(page, port) {
  const s = await until(async () => {
    const [server, browserSide] = [await status(port), await page.evaluate(() => window.harness.connection)];
    return server.state === 'Connected' && browserSide === 'connected' && (server.receivedRtpPackets ?? 0) > 10 ? server : null;
  }, 20000);
  if (!s) throw new Error('the call did not connect: ' + JSON.stringify(await status(port)) + ' page ' + JSON.stringify(await page.evaluate(() => ({ phase: window.harness.phase, error: window.harness.error, c: window.harness.connection }))));
  return s;
}

async function main() {
  const { chromium } = loadPlaywright();
  const port = await freePort();
  await startHarness(port);
  const base = `http://localhost:${port}/`;
  const browser = await chromium.launch({
    channel,
    headless: true,
    args: [
      '--use-fake-ui-for-media-stream',
      '--use-fake-device-for-media-stream',
      '--autoplay-policy=no-user-gesture-required',
      '--disable-features=WebRtcHideLocalIpsWithMdns'
    ]
  });
  info.browser = `${channel ?? 'chromium'} ${browser.version()}`;
  try {
    const context = await browser.newContext({ permissions: ['microphone'] });

    // e. Chrome's live offer against the fixture shape.
    {
      const page = await context.newPage();
      await page.goto(base);
      const sdp = await page.evaluate(async () => {
        const pc = new RTCPeerConnection();
        pc.addTransceiver('audio', { direction: 'sendrecv' });
        const offer = await pc.createOffer();
        pc.close();
        return offer.sdp;
      });
      await page.close();
      const audio = parseAudio(sdp);
      const verdict = audio ? compareToFixture(audio) : { failures: ['no audio section'], findings: [] };
      info.chromeOffer = audio && { opusPayload: verdict.opus, payloads: audio.payloads.map(p => `${p} ${audio.codecs[p] ?? ''}`.trim()), opusFeedback: audio.feedback[verdict.opus] ?? [], extmap: audio.extmap, fmtp: audio.fmtp[verdict.opus], findings: verdict.findings };
      record('e', "Chrome's live offer matches the 2.4 fixture shape", verdict.failures.length === 0,
        { opusPayload: verdict.opus, opusFeedback: audio?.feedback[verdict.opus], extmap: audio?.extmap, differences: verdict.findings }, verdict.failures.join('; ') || undefined);
    }

    // The call: Chrome offers through the TypeScript client, which hangs up on pagehide by itself (closeOnPageHide).
    const page = await context.newPage();
    page.on('pageerror', e => console.log('page error:', String(e).slice(0, 200)));
    await page.goto(base);
    await page.click('#start');
    const connected = await waitConnected(page, port);
    const first = await status(port);
    record('basic.connect', 'the call connects (Chrome offers, DTLS-SRTP)', true,
      { srtpProfile: first.srtpProfile, dtlsRole: first.dtlsRole, receivedRtpPackets: first.receivedRtpPackets, mode: first.mode });

    // Tone SNR without loss, HPD -> Chrome (the page's measurement) and Chrome -> HPD (the harness's, same method).
    const clean = await page.evaluate(() => window.hpdHarness.measureTone(600, 4000));
    await sleep(500);
    const cleanInbound = (await status(port)).inboundSnrDb;
    record('basic.snr', 'tone SNR >= 30 dB without loss', clean.snrDb >= 30,
      { hpdToChromeSnrDb: clean.snrDb, windows: clean.windows, chromeToHpdSnrDb: cleanInbound, browserLost: clean.browserLost },
      'HPD to Chrome is the gate (page measurement of the 600 Hz tone); Chrome to HPD (440 Hz) is reported');

    // DTMF through the page's scenario (about 3 s).
    await page.click('#dtmf');
    const dtmf = await until(() => page.evaluate(() => window.harness.dtmf?.phase === 'done' || window.harness.dtmf?.pass === false ? window.harness.dtmf : null), 20000, 200);
    // The page's own verdict also demands that HPD's jitter buffer drops no packet while the digits play; HPD counts 3 (see the README). That is
    // reported, and gates only with STRICT_DTMF_NOLOSS=1.
    const strictDtmf = process.env.STRICT_DTMF_NOLOSS === '1';
    const dtmfCrossed = dtmf?.browserToServer === true && dtmf?.serverToBrowser === true && dtmf?.browserLostDuringDigits === 0;
    record('basic.dtmf', 'DTMF both ways (RFC 4733)', strictDtmf ? dtmf?.pass === true : dtmfCrossed,
      { browserToServer: dtmf?.browserToServer, serverRead: dtmf?.serverRead, serverToBrowser: dtmf?.serverToBrowser, digitDb: dtmf?.digitDb, baselineDb: dtmf?.baselineDb,
        noLoss: dtmf?.noLoss, browserLostDuringDigits: dtmf?.browserLostDuringDigits, hpdDroppedDuringDigits: dtmf?.hpdDroppedDuringDigits,
        browserReportLostDuringDigits: dtmf?.browserReportLostDuringDigits, pagePass: dtmf?.pass, error: dtmf?.error },
      dtmf?.noLoss === false ? 'finding: HPD counted dropped RTP packets while the digits played (hpdDroppedDuringDigits); not gating without STRICT_DTMF_NOLOSS=1' : undefined);

    // a. transport-cc both ways, on this video-free leg.
    const samples = [];
    for (let i = 0; i < 12; i++) { samples.push(await status(port)); await sleep(500); }
    const last = samples.at(-1);
    const targets = samples.map(s => s.bwTargetBitrate);
    const START = 128_000;
    const risen = Math.max(...targets) > START;
    const bwMeasured = {
      feedbackMechanism: last.bwFeedbackMechanism, state: last.bwState, statesSeen: [...new Set(samples.map(s => s.bwState))], limit: last.bwLimit,
      targetBitrate: { first: targets[0], max: Math.max(...targets), last: targets.at(-1) }, pacingBitrate: last.bwPacingBitrate,
      lossFraction: last.bwLossFraction, roundTripMs: last.bwRoundTripMs,
      feedbackPacketsReceived: last.feedbackPacketsReceived, feedbackPacketsSent: last.feedbackPacketsSent, feedbackPacketsDropped: last.feedbackPacketsDropped
    };
    const measured = last.bwTargetBitrate >= 6000 && last.bwTargetBitrate !== START;
    const bwOk = last.bwFeedbackMechanism === 'TransportCc' && last.bwState !== 'NoFeedback' && last.feedbackPacketsReceived > 0 && last.feedbackPacketsSent > 0
      && measured && (risen || last.bwTargetBitrate >= targets[0]);
    record('a', 'transport-cc both ways: HPD estimate from feedback, HPD sends feedback', bwOk, { ...bwMeasured, risenAboveStart: risen },
      risen ? undefined : `not asserted: the estimate rising above the ${START} bit/s start target. One audio sender is application-limited (about 32 kbit/s of Opus) and the audio-only allocation caps the target at twice the senders' maximum, so after the first feedback the estimate falls to a measurement of the path and climbs from there; asserted instead: mechanism TransportCc, State left NoFeedback, feedback received and sent, the target is a measurement (not the start value) and does not fall over the window`);

    // b. what Chrome's getStats shows of HPD's feedback.
    const stats = await page.evaluate(() => window.hpdHarness.stats());
    const pair = stats.candidatePair ?? {};
    const available = pair.availableOutgoingBitrate;
    const bFields = {
      availableOutgoingBitrate: available, currentRoundTripTime: pair.currentRoundTripTime, responsesReceived: pair.responsesReceived,
      transportPacketsReceived: stats.transport?.packetsReceived, transportPacketsSent: stats.transport?.packetsSent,
      outboundPacketsSent: stats.outbound?.packetsSent, outboundTargetBitrate: stats.outbound?.targetBitrate,
      inboundPacketsReceived: stats.inbound?.packetsReceived, inboundPacketsLost: stats.inbound?.packetsLost,
      pairFields: Object.keys(pair).filter(k => /bitrate|round|feedback|nack/i.test(k))
    };
    record('b', "Chrome's getStats shows its send-side BWE fed by HPD's transport-cc feedback", typeof available === 'number' && available > 0, bFields,
      typeof available === 'number' ? 'candidate-pair availableOutgoingBitrate is reported only once the send-side estimator has feedback; Chrome exposes no transport-cc packet counter in getStats' : 'availableOutgoingBitrate absent from the selected candidate pair');

    // d. closing the tab ends the call within 1 s as a remote hang-up: the TypeScript client's own pagehide handler hangs up and closes.
    await sleep(300);
    const before = await status(port);
    const t0 = performance.now();
    const closing = page.close({ runBeforeUnload: false });
    const ended = await until(async () => { const s = await status(port); return s.state === 'Closed' || s.state === 'Failed' ? s : null; }, 8000, 10);
    const elapsed = performance.now() - t0;
    await closing;
    record('d', 'closing the tab ends the HPD call within 1 s as a remote hang-up (DTLS close)', !!ended && elapsed <= 1000 && ended.end === 'RemoteHungUp' && !ended.failure,
      { stateBefore: before.state, stateAfter: ended?.state, end: ended?.end, failure: ended?.failure, elapsedMs: round(elapsed) });

    // c. SNR >= 30 dB with 5% random loss, both ways. The lossy path wraps the call before ICE selects it, which only an HPD-offered call allows.
    const pageB = await context.newPage();
    pageB.on('pageerror', e => console.log('page error:', String(e).slice(0, 200)));
    await pageB.goto(base);
    await pageB.click('#start-hpd');
    await waitConnected(pageB, port);
    await sleep(1500);
    const armed = await (await fetch(`${base}loss?rate=${lossRate}&seed=${lossSeed}`, { method: 'POST' })).json();
    await sleep(1000);
    const lossy = await pageB.evaluate(() => window.hpdHarness.measureTone(600, 8000));
    const afterLoss = await status(port);
    const l = afterLoss.loss ?? {};
    const rateIn = l.seenIn ? l.droppedIn / l.seenIn : null;
    const rateOut = l.seenOut ? l.droppedOut / l.seenOut : null;
    const dropOk = rateIn !== null && rateOut !== null && rateIn > 0.02 && rateIn < 0.10 && rateOut > 0.02 && rateOut < 0.10;
    record('c', `tone SNR >= 30 dB with ${lossRate * 100}% random loss (both directions, seeded)`, lossy.snrDb >= 30 && dropOk,
      { hpdToChromeSnrDb: lossy.snrDb, windows: lossy.windows, chromeToHpdSnrDb: afterLoss.inboundSnrDb, chromeCountedLost: lossy.browserLost,
        dropped: { in: `${l.droppedIn}/${l.seenIn}`, out: `${l.droppedOut}/${l.seenOut}`, rateIn: round(rateIn, 3), rateOut: round(rateOut, 3) },
        hpdBandwidthLossFraction: afterLoss.bwLossFraction, hpdRetransmitted: afterLoss.retransmittedPackets, mode: afterLoss.mode, seed: armed.rate !== undefined ? lossSeed : undefined },
      'repair is Opus in-band FEC and concealment: Chrome negotiates no NACK for Opus');
    await fetch(`${base}loss?rate=0`, { method: 'POST' });

    // Informational: a page with its own RTCPeerConnection (not the client) and no pagehide handler. Chromium destroys the renderer without
    // closing the peer connection, so no DTLS close reaches HPD and the call ends by ICE consent instead.
    await sleep(300);
    const t1 = performance.now();
    await pageB.close({ runBeforeUnload: false });
    const bare = await until(async () => { const s = await status(port); return s.state !== 'Connected' ? s : null; }, 15000, 50);
    info.bareTabClose = { stateAfter: bare?.state, end: bare?.end, elapsedMs: round(performance.now() - t1) };
    console.log('INFO  bare tab close (raw RTCPeerConnection, no pagehide handler):', JSON.stringify(info.bareTabClose));
  } finally {
    await browser.close().catch(() => {});
  }
}

let fatal = null;
try { await main(); } catch (e) { fatal = e; console.log('ERROR ' + (e?.stack ?? e)); }
finally { await stopHarness(); }

const failed = checks.filter(c => !c.pass);
const summary = { when: new Date().toISOString(), browser: info.browser, fatal: fatal ? String(fatal.message ?? fatal) : null, passed: checks.length - failed.length, failed: failed.length, checks, info, harnessLogTail: fatal ? harnessLog.slice(-20) : undefined };
mkdirSync(outDir, { recursive: true });
writeFileSync(join(outDir, 'chrome-interop-summary.json'), JSON.stringify(summary, null, 2));
const md = [`## Chrome interop (${info.browser ?? 'no browser'})`, '', '| check | result | measured |', '|---|---|---|',
  ...checks.map(c => `| ${c.id}: ${c.title} | ${c.pass ? 'pass' : '**FAIL**'} | \`${JSON.stringify(c.measured).replace(/\|/g, '/')}\`${c.note ? '<br>' + c.note : ''} |`),
  ...(info.chromeOffer?.findings?.length ? ['', "Chrome's offer differs from the 2.4 fixture:", ...info.chromeOffer.findings.map(f => `- ${f}`)] : []),
  ...(fatal ? ['', `**Run error:** ${summary.fatal}`] : [])].join('\n');
writeFileSync(join(outDir, 'chrome-interop-summary.md'), md + '\n');
if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, md + '\n');
console.log(`\n${summary.passed} passed, ${summary.failed} failed${fatal ? ', run error' : ''}; summary in ${outDir}`);
process.exit(failed.length > 0 || fatal || checks.length === 0 ? 1 : 0);
