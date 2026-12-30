#!/usr/bin/env node
// The acceptance run of browser video (V-S5 design 8): starts the BrowserHarness, drives /video (the built TypeScript client)
// in the browser through the ten paths, each with its bar, and writes every number, passed or not, to chrome-video.json and
// chrome-video.md in the output directory. Exits 1 when a bar is missed. See README.md beside this file for the paths.
//
//   node chrome-video.mjs [--channel chrome] [--libopus PATH] [--out DIR] [--address A] [--paths shaper,1,2,...]
//
// Environment: HPD_LIBOPUS_PATH, CHROME_CHANNEL, PLAYWRIGHT_DIR, HARNESS_DLL, INTEROP_OUT, as chrome-interop.mjs reads them;
// GITHUB_STEP_SUMMARY. The harness must be built with libvpx staged (HPD-Video.Codecs.Vpx.Native) and the client built (dist/).
// The address is this machine's first LAN IPv4 address unless given: HPD, the relay and the browser must reach each other.

import { execFile, spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import { appendFileSync, existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { cpus, loadavg, networkInterfaces } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const option = (name, env, fallback) => {
  const i = process.argv.indexOf('--' + name);
  return i >= 0 && process.argv[i + 1] !== undefined ? process.argv[i + 1] : (env && process.env[env]) || fallback;
};
const channel = option('channel', 'CHROME_CHANNEL', undefined);
const libopus = option('libopus', 'HPD_LIBOPUS_PATH', undefined);
const outDir = resolve(option('out', 'INTEROP_OUT', join(here, 'out')));
const lan = Object.values(networkInterfaces()).flat().find(i => i.family === 'IPv4' && !i.internal)?.address;
const address = option('address', undefined, lan ?? '127.0.0.1');
const only = option('paths', undefined, undefined)?.split(',');
const harnessDll = option('harness-dll', 'HARNESS_DLL', join(here, '..', 'bin', 'Release', 'net10.0', 'HPD.Media.WebRTC.BrowserHarness.dll'));

function loadPlaywright() {
  for (const root of [process.env.PLAYWRIGHT_DIR, process.cwd(), here].filter(Boolean)) {
    try { return createRequire(join(resolve(root), 'noop.js'))('playwright'); } catch { /* try the next root */ }
  }
  return createRequire(import.meta.url)('playwright');
}

const sleep = ms => new Promise(r => setTimeout(r, ms));
const round = (v, d = 1) => (typeof v === 'number' && Number.isFinite(v)) ? Math.round(v * 10 ** d) / 10 ** d : v ?? null;
const median = values => { const s = [...values].sort((a, b) => a - b); return s.length ? s[s.length >> 1] : null; };
const freePort = () => new Promise((res, rej) => {
  const s = createServer();
  s.once('error', rej);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => res(port)); });
});

// ---- results ----
const paths = [];
let current = null;
/** A number against its bar. */
function bar(name, limit, measured, pass) {
  current.bars.push({ name, bar: limit, measured, pass: !!pass });
  console.log(`${pass ? 'PASS' : 'MISS'}  ${current.id}  ${name}: ${JSON.stringify(measured)}  (bar: ${limit})`);
}
/** A number without a bar. */
function note(name, value) {
  current.numbers[name] = value;
  console.log(`      ${current.id}  ${name}: ${JSON.stringify(value)}`);
}

// ---- the machine ----
const cpuTimes = () => cpus().reduce((sum, c) => ({ idle: sum.idle + c.times.idle, all: sum.all + Object.values(c.times).reduce((a, b) => a + b, 0) }), { idle: 0, all: 0 });
function loadSince(before) {
  const after = cpuTimes();
  return { cpus: cpus().length, loadAverage1m: round(loadavg()[0], 2), busyPercent: round(100 * (1 - (after.idle - before.idle) / Math.max(1, after.all - before.all)), 0) };
}

// ---- the harness process ----
let harness = null;
const harnessLog = [];
async function startHarness(port) {
  const args = [harnessDll, '--port', String(port), '--address', address];
  if (libopus) args.push('--libopus', libopus);
  harness = spawn('dotnet', args, { stdio: ['ignore', 'pipe', 'pipe'], cwd: dirname(harnessDll) });
  const keep = chunk => { harnessLog.push(...chunk.toString().split('\n').filter(Boolean)); if (harnessLog.length > 200) harnessLog.splice(0, harnessLog.length - 200); };
  harness.stdout.on('data', keep);
  harness.stderr.on('data', keep);
  for (let i = 0; i < 300; i++) {
    if (harness.exitCode !== null) throw new Error(`harness exited with ${harness.exitCode}: ${harnessLog.slice(-5).join(' | ')}`);
    try { if ((await fetch(`http://localhost:${port}/status`)).ok) return; } catch { /* not listening yet */ }
    await sleep(100);
  }
  throw new Error('harness did not start listening');
}
process.on('exit', () => { try { harness?.kill('SIGKILL'); } catch { /* gone */ } });

let base;
let browser;
const post = async url => {
  const response = await fetch(base + url, { method: 'POST' });
  if (!response.ok) throw new Error(`POST ${url}: ${response.status}`);
  return response.json();
};
const network = (settings = {}) => post(`/net?${new URLSearchParams(settings)}`);

/** A page, and everything both ends have measured of its call, collected as it comes. */
async function open() {
  const context = await browser.newContext();
  await context.grantPermissions(['microphone'], { origin: base });
  const page = await context.newPage();
  const messages = [];
  page.on('console', m => messages.push(m.text()));
  page.on('pageerror', e => messages.push('pageerror ' + e.message));
  await page.goto(`${base}/video`);
  await page.waitForFunction(() => window.ready);
  const call = {
    page, messages, pcId: null,
    server: { camera: [], screen: [], windows: [], beeps: [], bandwidth: [], reports: [], status: null },
    shown: { video: [], screen: [], windows: [], beeps: [], own: { flashes: [], beeps: [] }, events: [], written: {} },
    run: (name, ...args) => page.evaluate(([n, a]) => window.harness[n](...a), [name, args]),
    async connect(options) {
      const connected = await call.run('connect', options);
      call.pcId = connected.pcId;
      call.connectedAt = Date.now();
      return connected;
    },
    control: (command, value = 0) => post(`/video/control?id=${call.pcId}&command=${command}&value=${value}`),
    async collect() {
      const s = call.server;
      const response = await fetch(`${base}/video/status?id=${call.pcId}&camera=${s.camera.length}&screen=${s.screen.length}&windows=${s.windows.length}&beeps=${s.beeps.length}`);
      if (!response.ok) throw new Error(`status: ${response.status}`);
      s.status = await response.json();
      if (s.status.error) throw new Error(`the harness's call failed: ${s.status.error}`);
      s.camera.push(...s.status.camera.pictures);
      s.screen.push(...s.status.screen.pictures);
      s.windows.push(...s.status.audio.windows);
      s.beeps.push(...s.status.audio.beeps);
      for (const r of s.status.senderReports) if (!s.reports.some(h => h[0] === r[0] && h[1] === r[1])) s.reports.push(r);
      const { targetBitrate, limit, lossFraction, state } = s.status.bandwidth ?? {};
      s.bandwidth.push([round((Date.now() - (call.connectedAt ?? Date.now())) / 1000, 1), round(targetBitrate / 1000), limit, round(lossFraction, 2), state]);
      const p = call.shown;
      const shown = await call.run('status', p.video.length, p.screen.length, p.windows.length);
      p.video.push(...shown.pictures.video);
      p.screen.push(...shown.pictures.screen);
      p.windows.push(...shown.windows);
      p.events = shown.events;
      p.beeps = shown.beeps;
      p.own = shown.own;
      p.written = shown.written;
      return call;
    },
    /** Waits, collecting on the way. */
    async during(ms, step = 500, each) {
      const end = Date.now() + ms;
      while (Date.now() < end) {
        await sleep(Math.min(step, Math.max(0, end - Date.now())));
        await call.collect();
        if (each) await each();
      }
    },
    report: () => call.run('report'),
    close: async () => { await call.run('close').catch(() => {}); await context.close(); },
  };
  return call;
}

const rtp = (report, type, kind, index = 0) => report.rows.filter(r => r.type === type && r.kind === kind).sort((a, b) => Number(a.mid) - Number(b.mid))[index] ?? {};
const inbound = (report, kind, index) => rtp(report, 'inbound-rtp', kind, index);
const outbound = (report, kind, index) => rtp(report, 'outbound-rtp', kind, index);

// server pictures: [at, number, psnr, width, captureMs, flash, source]; page pictures: [at, number, psnr, width, source, flash].
const psnrOf = pictures => {
  const all = pictures.map(p => p[2]).filter(v => v !== null).sort((a, b) => a - b);
  return { pictures: pictures.length, compared: all.length, otherSize: pictures.length - all.length, min: all[0] ?? null, p5: all[Math.floor(all.length / 20)] ?? null, median: median(all) };
};
/** The median SNR of the windows in which the tone is there at more than half its largest amplitude. */
function snrOf(windows, amplitudeAt, snrAt, from = 0, to = Infinity) {
  const chosen = windows.filter(w => w[0] >= from && w[0] < to);
  const loudest = Math.max(0, ...chosen.map(w => w[amplitudeAt]));
  const present = chosen.filter(w => w[amplitudeAt] > loudest / 2 && w[amplitudeAt] > 100);
  return { medianDb: round(median(present.map(w => w[snrAt])) ?? null), windows: chosen.length, withTone: present.length };
}
const serverSnr = (call, from, to) => snrOf(call.server.windows, 2, 1, from, to);
const pageSnr = (call, from, to) => snrOf(call.shown.windows, 2, 1, from, to);
/** The answer's sections of a kind: rejected (port 0), or the direction the server states. */
const sectionsOf = (lines, kind) => lines.join('\n').split(/\n(?=m=)/).filter(s => s.startsWith(`m=${kind}`))
  .map(s => s.split(' ')[1] === '0' ? 'rejected' : s.match(/^a=(sendrecv|sendonly|recvonly|inactive)$/m)?.[1] ?? 'sendrecv');
/** The gaps of more than 150 ms between pictures: when each ended, in seconds into the path as the stalls are, and how long it was. */
const gapsIn = (pictures, captureAt = null) => pictures.slice(1).map((p, i) => [pictures[i], p]).filter(([a, b]) => b[0] - a[0] > 150)
  .map(([a, b]) => ({ at: round((b[0] - current.startedAt) / 1000, 1), arrivalMs: round(b[0] - a[0], 0),
    ...captureAt === null ? {} : { captureMs: a[captureAt] === null || b[captureAt] === null ? null : round(b[captureAt] - a[captureAt], 0) }, numbers: [a[1], b[1]] }));
const longestGap = times => times.slice(1).reduce((most, t, i) => Math.max(most, t - times[i]), 0);

// ---- the paths ----

async function clean() {
  await network();
  const call = await open();
  try {
    await call.connect({ endpoint: '/video/sharp/offer', camera: true, maintainResolution: true });
    await call.control('camera', 1);
    await call.during(8000);
    const early = await call.report();
    const earlyAt = Date.now();
    await call.during(12000);
    const late = await call.report();
    const seconds = (Date.now() - earlyAt) / 1000;
    const bandwidth = call.server.status.bandwidth;
    // Freezes are counted while both sources run: a source that stops is sent again once a second, which counts as frozen.
    const freezes = { chrome: { count: inbound(late, 'video').freezeCount, seconds: inbound(late, 'video').totalFreezesDuration },
      hpd: { count: call.server.status.camera.inbound.freezeCount, duration: call.server.status.camera.inbound.totalFreezesDuration } };
    // Stop both cameras, and let what is on the way arrive, so that decoded and encoded are of the same pictures.
    await call.run('stopDrawing');
    await call.control('camera', 0);
    await call.during(1500);
    const end = await call.report();
    const server = call.server.status;
    note('the estimate', call.server.bandwidth.filter((_, i) => i % 2 === 0));
    note('sourceCost', {
      chromeSentKbps: round((outbound(late, 'video').bytesSent - outbound(early, 'video').bytesSent) * 8 / seconds / 1000, 0),
      hpdSentKbps: round((inbound(late, 'video').bytesReceived - inbound(early, 'video').bytesReceived) * 8 / seconds / 1000, 0),
      chromeFramesDrawn: call.shown.written.camera, hpdFramesWritten: server.cameraWritten,
    });
    const toPage = { decoded: inbound(end, 'video').framesDecoded, encoded: server.camera.sent.frames };
    const toHpd = { decoded: server.camera.inbound.frames, encoded: outbound(end, 'video').framesEncoded };
    for (const [name, frames] of [['HPD to Chrome', toPage], ['Chrome to HPD', toHpd]]) {
      bar(`frames decoded of encoded, ${name}`, '>= 95 %', { ...frames, percent: round(100 * frames.decoded / frames.encoded, 2) }, frames.decoded >= 0.95 * frames.encoded);
    }
    bar('no freeze, HPD to Chrome', 'freezeCount 0', freezes.chrome, freezes.chrome.count === 0);
    // A gap between pictures that were also captured that far apart was in what Chrome sent, as on a machine short of CPU.
    const gaps = gapsIn(call.server.camera, 4);
    note('gaps in the pictures, HPD to Chrome', gapsIn(call.shown.video));
    const captured = gaps.filter(g => g.captureMs > 150).length;
    bar('no freeze, Chrome to HPD', 'FreezeCount 0, but for gaps Chrome captured', { ...freezes.hpd, gapsCaptured: captured, gaps }, freezes.hpd.count <= captured);
    for (const [name, pictures] of [['HPD to Chrome', call.shown.video], ['Chrome to HPD', call.server.camera]]) {
      const psnr = psnrOf(pictures);
      const after5 = psnrOf(pictures.filter(p => p[0] >= pictures[0][0] + 5000));
      bar(`PSNR of every picture, ${name}`, '>= 30 dB, all 1280x720', { ...psnr, after5sMin: after5.min }, psnr.compared > 100 && psnr.otherSize === 0 && psnr.min >= 30);
    }
    bar('the estimate leaves its 300 kbit/s start', '> 1 Mbit/s', { hpdTargetBitrate: bandwidth.targetBitrate, limit: bandwidth.limit }, bandwidth.targetBitrate > 1_000_000);
    note('chromeAvailableOutgoingBitrate', late.availableOutgoingBitrate);
    note('toneSnr', { pageHearsHpd: pageSnr(call), hpdHearsPage: serverSnr(call) });
  } finally {
    await call.close();
  }
}

async function randomLoss() {
  await network({ loss: 0.05, seed: 7 });
  const call = await open();
  try {
    await call.connect({ endpoint: '/shaped/video/sharp/offer', camera: true, maintainResolution: true });
    await call.control('camera', 1);
    await call.during(25000);
    const report = await call.report();
    const server = call.server.status;
    const net = await (await fetch(`${base}/net/status?id=${call.pcId}`)).json();
    note('relay', Object.fromEntries(['up', 'down'].map(d => [d, { offered: net[d].offered, dropped: net[d].lossDropped, percent: round(100 * net[d].lossDropped / net[d].offered, 2) }])));
    const span = pictures => (pictures.at(-1)?.[0] - pictures[0]?.[0]) / 1000;
    const directions = [
      ['HPD to Chrome', call.shown.video, inbound(report, 'video').totalFreezesDuration, inbound(report, 'video').freezeCount],
      ['Chrome to HPD', call.server.camera, seconds(server.camera.inbound.totalFreezesDuration), server.camera.inbound.freezeCount]];
    for (const [name, pictures, frozen, count] of directions) {
      const psnr = psnrOf(pictures);
      bar(`no wrong picture, ${name}`, 'every picture >= 27 dB', psnr, psnr.compared > 100 && psnr.otherSize === 0 && psnr.min >= 27);
      bar(`time frozen, ${name}`, '< 5 %', { frozenSeconds: round(frozen, 2), ofSeconds: round(span(pictures), 1), percent: round(100 * frozen / span(pictures), 2), freezes: count },
        pictures.length > 100 && frozen < 0.05 * span(pictures));
    }
    note('gaps in the pictures, HPD to Chrome', gapsIn(call.shown.video));
    note('gaps in the pictures, Chrome to HPD', gapsIn(call.server.camera, 4));
    note('the estimate', call.server.bandwidth.filter((_, i) => i % 2 === 0));
    note('hpdEstimate', server.bandwidth);
    note('hpdEncoding', server.camera.sent);
    note('frames', { chromeEncoded: outbound(report, 'video').framesEncoded, hpdDecoded: server.camera.inbound.frames, hpdEncoded: server.camera.sent.frames,
      chromeDecoded: inbound(report, 'video').framesDecoded, chromeNacks: inbound(report, 'video').nackCount, chromePlis: inbound(report, 'video').pliCount });
  } finally {
    await call.close();
  }
}

/** A TimeSpan as the harness's JSON writes it, "hh:mm:ss.fffffff", in seconds. */
const seconds = span => span.split(':').reduce((total, part) => total * 60 + Number(part), 0);

async function narrowPath() {
  await network({ delayMs: 100, kbps: 500, seed: 11 });
  const call = await open();
  try {
    await call.connect({ endpoint: '/shaped/video/offer', camera: true });
    await call.run('shareScreen');
    await call.control('camera', 1);
    await call.control('screen', 1);
    await call.during(15000 - (Date.now() - call.connectedAt));
    const early = await call.report();
    const earlyAt = Date.now();
    await call.during(25000);
    const late = await call.report();
    const span = (Date.now() - earlyAt) / 1000;
    const net = await (await fetch(`${base}/net/status?id=${call.pcId}`)).json();
    for (const [name, link] of [['Chrome to HPD', net.up], ['HPD to Chrome', net.down]]) {
      // IP bytes offered to the link, in whole seconds from the first datagram.
      const perSecond = [];
      for (let i = 0; i + 10 <= link.offeredPer100Ms.length; i += 10) {
        perSecond.push(round(link.offeredPer100Ms.slice(i, i + 10).reduce((a, b) => a + b, 0) * 8 / 1000, 0));
      }
      const settled = perSecond.slice(15);
      // For reading a miss: the same seconds without the 28 bytes of IPv4 and UDP header a datagram, which a sender's estimate does not count.
      const withoutHeaders = settled.map((v, i) => v - round(link.packetsPer100Ms.slice((i + 15) * 10, (i + 16) * 10).reduce((a, b) => a + b, 0) * 28 * 8 / 1000, 0));
      const mean = settled.reduce((a, b) => a + b, 0) / settled.length;
      // A sender that finds the limit by the delay it causes is over it for moments, which the link's queue takes: what must not
      // happen is that it stays there, or that the queue overflows. How hard Chrome probes for its rate at the start is its own affair,
      // so its packets count from 15 s, as the rate does; HPD's count from the first.
      const droppedLate = link.queueDroppedAtSeconds.filter(at => at >= 15).length, dropped = link === net.up ? droppedLate : link.queueDropped;
      bar(`send rate from 15 s, ${name}`, 'mean < 500 kbit/s of IP bytes, and the 300 ms queue never overflows',
        { maxKbps: Math.max(...settled), meanKbps: round(mean, 0), queueDropped: dropped, secondsAtOrOver: settled.filter(v => v >= 500).length, seconds: settled.length,
          maxKbpsWithoutIpAndUdpHeaders: Math.max(...withoutHeaders) },
        settled.length >= 15 && mean < 500 && dropped === 0);
      note(`kbpsPerSecond, ${name}`, perSecond.join(' '));
      note(`relay, ${name}`, { queueDropped: link.queueDropped, queueDroppedAtSeconds: link.queueDroppedAtSeconds, offered: link.offered, latestDeliveryMs: link.latestDeliveryMs });
    }
    const rate = (from, to, type, bytes, header, index) => round((rtp(to, type, 'video', index)[bytes] + (rtp(to, type, 'video', index)[header] ?? 0)
      - rtp(from, type, 'video', index)[bytes] - (rtp(from, type, 'video', index)[header] ?? 0)) * 8 / span / 1000, 1);
    for (const [name, type, bytes, header] of [['Chrome to HPD', 'outbound-rtp', 'bytesSent', 'headerBytesSent'], ['HPD to Chrome', 'inbound-rtp', 'bytesReceived', 'headerBytesReceived']]) {
      const rates = { cameraKbps: rate(early, late, type, bytes, header, 0), screenKbps: rate(early, late, type, bytes, header, 1) };
      bar(`the screen gets at least the camera's rate, ${name}`, 'screen >= camera, from 15 s', rates, rates.screenKbps >= rates.cameraKbps && rates.screenKbps > 0);
    }
    const pageHears = pageSnr(call), hpdHears = serverSnr(call);
    bar('audio SNR median, HPD to Chrome', '>= 30 dB', { ...pageHears, from15s: pageSnr(call, call.connectedAt + 15000).medianDb }, pageHears.medianDb >= 30);
    bar('audio SNR median, Chrome to HPD', '>= 30 dB', { ...hpdHears, from15s: serverSnr(call, call.connectedAt + 15000).medianDb }, hpdHears.medianDb >= 30);
    note('pictures', { hpdCameraFrames: call.server.camera.length, hpdScreenFrames: call.server.screen.length, pageCameraFrames: call.shown.video.length, pageScreenFrames: call.shown.screen.length,
      chromeQuality: [0, 1].map(i => `${outbound(late, 'video', i).frameWidth}x${outbound(late, 'video', i).frameHeight} ${outbound(late, 'video', i).qualityLimitationReason}`),
      hpdSizes: [call.server.status.camera.sent, call.server.status.screen.sent].map(s => `${s.width}x${s.height} ${s.qualityLimitation}`) });
  } finally {
    await call.close();
  }
}

async function offAndOn() {
  await network();
  const call = await open();
  try {
    await call.connect({ camera: true });
    await call.control('camera', 1);
    await call.during(6000);
    const before = await call.report();
    const missing = call.server.status.audio.missingMs, lost = call.server.status.audioLost;
    const back = { 'Chrome to HPD': [], 'HPD to Chrome': [] };
    const stale = [];
    for (let cycle = 0; cycle < 5; cycle++) {
      await call.run('cameraOff');
      await call.control('camera', 0);
      await call.during(2500);
      // Back is a picture made after the camera was turned on again: its number is above every one made before.
      const before = { page: call.shown.written.camera, server: call.server.status.cameraWritten };
      const at = Date.now();
      await Promise.all([call.run('cameraOn'), call.control('camera', 1)]);
      let toHpd, toPage;
      for (; Date.now() - at < 6000 && !(toHpd && toPage); await sleep(100)) {
        await call.collect();
        toHpd = call.server.camera.find(p => p[1] > before.page);
        toPage = call.shown.video.find(p => p[1] > before.server);
      }
      back['Chrome to HPD'].push(toHpd ? round(toHpd[0] - at, 0) : null);
      back['HPD to Chrome'].push(toPage ? round(toPage[0] - at, 0) : null);
      // For the report: whether anything arrived while the camera was off.
      stale.push(call.shown.video.filter(p => p[0] > at - 1000 && p[0] < at).map(p => p[1] - before.server));
      await call.during(1500);
    }
    const after = await call.report();
    note('pageCameraPicturesInTheSecondBeforeEachCameraOn (number minus last written)', stale);
    for (const [name, times] of Object.entries(back)) {
      bar(`picture back after camera on, five times, ${name}`, 'each <= 2000 ms', { ms: times }, times.every(t => t !== null && t <= 2000));
    }
    const concealed = {
      concealedSamples: inbound(after, 'audio').concealedSamples - inbound(before, 'audio').concealedSamples,
      silentConcealedSamples: inbound(after, 'audio').silentConcealedSamples - inbound(before, 'audio').silentConcealedSamples,
      concealmentEvents: inbound(after, 'audio').concealmentEvents - inbound(before, 'audio').concealmentEvents,
    };
    bar('no audio gap, HPD to Chrome', 'concealedSamples 0', concealed, concealed.concealedSamples === 0);
    const server = { missingMs: round(call.server.status.audio.missingMs - missing), lostPackets: call.server.status.audioLost - lost, longestArrivalGapMs: round(call.server.status.audio.longestArrivalGapMs) };
    bar('no audio gap, Chrome to HPD', 'no time without a frame on the call timeline, no packet lost', server, server.missingMs === 0 && server.lostPackets === 0);
  } finally {
    await call.close();
  }
}

async function cameraAndScreen() {
  await network();
  for (const order of ['camera first', 'screen first']) {
    const call = await open();
    try {
      await call.connect({ endpoint: '/video/sharp/offer', maintainResolution: true });
      const camera = async () => { await call.run('cameraOn'); await call.control('camera', 1); };
      const screen = async () => { await call.run('shareScreen'); await call.control('screen', 1); };
      const [first, second] = order === 'camera first' ? [camera, screen] : [screen, camera];
      await first();
      await call.during(3000);
      // The second audio section goes out with the negotiation the second video starts.
      await call.run('addSecondAudio');
      await second();
      await call.during(8000);
      const of = (pictures, at) => pictures.reduce((counts, p) => (counts[p[at]] = (counts[p[at]] ?? 0) + 1, counts), {});
      const right = [
        ['call.Video has the page camera', call.server.camera, 6, 1], ['call.Screen has the page screen', call.server.screen, 6, 2],
        ['the video element has the server camera', call.shown.video, 4, 3], ['the screen element has the server screen', call.shown.screen, 4, 4]];
      for (const [name, pictures, at, source] of right) {
        const sources = of(pictures, at);
        bar(`${name}, ${order}`, `more than 30 pictures, all of video ${source}`, { sources }, pictures.length > 30 && Object.keys(sources).join() === String(source));
      }
      const loudest = Math.max(0, ...call.server.windows.map(w => w[3]));
      const voice = median(call.server.windows.map(w => w[2]));
      bar(`a second audio section never reaches call.Audio, ${order}`, '1500 Hz in no window above 1 % of the 440 Hz amplitude',
        { loudest1500: loudest, median440: voice, audioSections: sectionsOf(await call.run('sdp'), 'audio') },
        voice > 1000 && loudest < voice / 100);
    } finally {
      await call.close();
    }
  }
}

async function iceRestart() {
  await network();
  const call = await open();
  try {
    await call.connect({ endpoint: '/video/sharp/offer', camera: true, maintainResolution: true });
    await call.control('camera', 1);
    await call.during(5000);
    for (const [name, on] of [['camera off', false], ['camera on', true]]) {
      const counts = { server: call.server.camera.length, page: call.shown.video.length, voice: call.server.status.audio.frames };
      const at = Date.now();
      const restarted = await call.run('restartWithCamera', on);
      await call.during(6000, 200);
      bar(`ICE restarted, ${name}`, 'new ICE credentials', { restarted }, restarted);
      const times = call.shown.video.filter(p => p[0] >= at - 500).map(p => p[0]);
      const gap = { longestMs: round(longestGap(times), 0), lastPictureAfterMs: round(times.at(-1) - at, 0) };
      bar(`picture back after the restart, ${name}, HPD to Chrome`, 'no gap over 2000 ms', gap, times.length > 30 && gap.longestMs <= 2000 && gap.lastPictureAfterMs > 5000);
      if (on) {
        const first = call.server.camera[counts.server];
        bar(`picture back after the restart, ${name}, Chrome to HPD`, '<= 2000 ms', { ms: first ? round(first[0] - at, 0) : null }, first && first[0] - at <= 2000);
      }
      bar(`the voice still arrives, ${name}`, 'frames go on', { framesIn6s: call.server.status.audio.frames - counts.voice }, call.server.status.audio.frames - counts.voice > 200);
    }
    const failures = call.shown.events.filter(e => e === 'state failed' || e.startsWith('error'));
    bar('no failure', 'no failed state and no error at either end', { page: failures, server: call.server.status.state, failure: call.server.status.failure },
      failures.length === 0 && call.server.status.state === 'Connected' && !call.server.status.failure);
  } finally {
    await call.close();
  }
}

async function lipSync() {
  await network();
  const call = await open();
  try {
    await call.connect({ endpoint: '/shaped/video/offer', camera: true, microphone: 'beep' });
    await call.control('camera', 1);
    // Outbound: what Chrome says it plays of each, sound minus picture, by the sender's clock.
    const playout = [], buffers = [];
    const sample = async () => {
      const report = await call.report();
      const audio = inbound(report, 'audio').estimatedPlayoutTimestamp, video = inbound(report, 'video').estimatedPlayoutTimestamp;
      if (audio !== undefined && video !== undefined) playout.push([Date.now(), audio - video]);
      const held = kind => { const r = inbound(report, kind); return [r.jitterBufferDelay * 1000, r.jitterBufferEmittedCount]; };
      buffers.push([Date.now(), held('audio'), held('video'), audio - video]);
    };
    const phases = [];
    const phase = async (name, ms) => {
      const from = Date.now();
      await call.during(ms, 200, sample);
      phases.push({ name, from, to: Date.now() });
    };
    await call.during(15000 - (Date.now() - call.connectedAt), 200, sample);
    await phase('from 15 s', 10000);
    note('pause', await call.control('pause'));
    await call.during(3000, 200, sample);
    note('resume', await call.control('resume'));
    await phase('after a pause', 8000);
    await call.control('underrun', 3000);
    await call.during(3000, 200, sample);
    await phase('after an underrun', 8000);
    note('clear', await call.control('clear'));
    await phase('after a clear', 8000);
    // How Chrome gets there: [second, ms that it held sound, ms that it held pictures, sound minus picture] of each second.
    const every = buffers.filter((_, i) => i % 5 === 0);
    note('held by Chrome, HPD to Chrome', every.slice(1).map((b, i) => [round((b[0] - call.connectedAt) / 1000, 0),
      ...[1, 2].map(k => b[k][1] > every[i][k][1] ? round((b[k][0] - every[i][k][0]) / (b[k][1] - every[i][k][1]), 0) : null), round(b[3], 0)]));
    // Inbound: the first picture of each flash against the beep nearest to it, by CaptureTime.
    const flashes = call.server.camera.filter((p, i, all) => p[5] === 1 && all[i - 1]?.[5] === 0 && p[4] !== null);
    const offsets = flashes.map(f => {
      const nearest = call.server.beeps.reduce((best, b) => best === null || Math.abs(f[4] - b[0]) < Math.abs(f[4] - best) ? b[0] : best, null);
      return nearest !== null && Math.abs(f[4] - nearest) < 500 ? [f[0], f[4] - nearest] : null;
    }).filter(Boolean);
    // What was out of step before HPD had it: the picture's time as Chrome's sender reports state it against the beep as it left
    // Chrome. An overloaded Chrome holds sound back before it encodes it, and its reports give sound the time it is sent
    // (libwebrtc's RTCPSender::SetLastRtpTime). And they can state every picture of a call too early by the same time: pictures
    // that reached libwebrtc late at the start leave its TimestampAligner with a correction that it never takes back. Two
    // connections within Chrome, whose page is frozen while the first pictures are drawn, show it without HPD: up to 84 ms, to the
    // end. No receiver can tell either.
    const net = await (await fetch(`${base}/net/status?id=${call.pcId}`)).json();
    const quiet = median(net.up.opus.map(([, , length]) => length));
    const beepsSent = net.up.opus.filter(([, , length], i, all) => length > 2 * quiet && i >= 15 && all.slice(i - 15, i).every(p => p[2] <= 2 * quiet)).map(([at]) => at);
    const drawnMinus = beeps => call.shown.own.flashes.map(f => {
      const nearest = beeps.reduce((best, b) => best === null || Math.abs(f - b) < Math.abs(f - best) ? b : best, null);
      return nearest !== null && Math.abs(f - nearest) < 500 ? [f, f - nearest] : null;
    }).filter(Boolean);
    const ssrc = outbound(await call.report(), 'video').ssrc;
    const reports = call.server.reports.filter(r => r[0] === ssrc);
    // By the report nearest to the picture, from the packets alone.
    const statedAt = rtp => reports.map(([, ntp, at]) => [((rtp - at) | 0) / 90, ntp]).reduce((best, r) => Math.abs(r[0]) < Math.abs(best[0]) ? r : best).reduce((a, b) => a + b);
    const near = (times, to) => times.reduce((best, t) => best === null || Math.abs(to - t) < Math.abs(to - best) ? t : best, null);
    const pairs = (times, others) => times.map(([at, time]) => [at, time - near(others, time)]).filter(([, apart]) => Math.abs(apart) < 500);
    const stated = flashes.map(f => [f[0], statedAt(f[7])]);
    const made = drawnMinus(call.shown.own.beeps), drawn = drawnMinus(beepsSent), sent = pairs(stated, beepsSent), early = pairs(stated, call.shown.own.flashes);
    for (const { name, from, to } of phases) {
      const during = values => median(values.filter(([at]) => at >= from && at < to).map(([, value]) => value));
      const source = during(sent);
      note(`flash drawn minus beep ${name}`, { fromTheSoundGraphMs: round(during(made), 0), leavingChromeMs: round(during(drawn), 0),
        pictureStatedLateByChromeMs: round(during(early), 0), statedByChromeMs: round(source, 0), byHpdMs: round(during(offsets), 0) });
      for (const measure of offsets) if (measure[0] >= from && measure[0] < to) measure[1] -= source ?? 0;
      for (const [direction, measured, least] of [['HPD to Chrome (estimatedPlayoutTimestamp)', playout, 20], ['Chrome to HPD (CaptureTime of flash and beep, less what Chrome said they were apart)', offsets, 4]]) {
        const values = measured.filter(([at]) => at >= from && at < to).map(([, value]) => value);
        const result = { samples: values.length, medianMs: round(median(values), 0), medianAbsoluteMs: round(median(values.map(Math.abs)), 0),
          minMs: values.length ? round(Math.min(...values), 0) : null, maxMs: values.length ? round(Math.max(...values), 0) : null };
        bar(`lip sync ${name}, ${direction}`, 'median offset <= 80 ms', result, values.length >= least && result.medianAbsoluteMs <= 80);
      }
    }
  } finally {
    await call.close();
  }
}

/** An avatar, call.PlayAsync(audio, video): each flash against the beep nearest to it, as both leave the page's tracks. */
async function avatar() {
  await network();
  const call = await open();
  try {
    await call.connect();
    await call.during(3000);
    await call.control('avatar', 24);
    const started = Date.now();
    const phases = [];
    const phase = async (name, ms) => {
      const from = Date.now();
      await call.during(ms);
      phases.push({ name, from, to: Date.now() });
    };
    await call.during(2000);
    await phase('from the start', 9000);
    note('pause', await call.control('pause'));
    await call.during(3000);
    const paused = call.shown.video.filter(p => p[0] > Date.now() - 2000).map(p => p[1]);
    note('resume', await call.control('resume'));
    await call.during(500);
    await phase('after a pause', 9000);
    const pictures = call.shown.video;
    const offsets = pictures.filter((p, i) => p[5] === 1 && pictures[i - 1]?.[5] === 0).map(f => {
      const nearest = call.shown.beeps.reduce((best, b) => best === null || Math.abs(f[0] - b) < Math.abs(f[0] - best) ? b : best, null);
      return nearest !== null && Math.abs(f[0] - nearest) < 500 ? [f[0], nearest - f[0]] : null;
    }).filter(Boolean);
    for (const { name, from, to } of phases) {
      const values = offsets.filter(([at]) => at >= from && at < to).map(([, value]) => value);
      const result = { samples: values.length, medianMs: round(median(values), 0), medianAbsoluteMs: round(median(values.map(Math.abs)), 0),
        minMs: values.length ? round(Math.min(...values), 0) : null, maxMs: values.length ? round(Math.max(...values), 0) : null };
      bar(`an avatar's sound minus picture ${name}`, 'median offset <= 80 ms', result, values.length >= 6 && result.medianAbsoluteMs <= 80);
    }
    bar('the avatar stands still while the voice is paused', 'one picture', { pictures: [...new Set(paused)].length }, new Set(paused).size <= 1);
    note('the estimate', call.server.bandwidth.filter((_, i) => i % 2 === 0));
    note('avatar', { secondsWatched: round((Date.now() - started) / 1000), pictures: pictures.length, beeps: call.shown.beeps.length, sent: call.server.status.camera.sent });
  } finally {
    await call.close();
  }
}

async function serverWithoutVideo() {
  const call = await open();
  try {
    const connected = await call.connect({ endpoint: '/offer', camera: true });
    await sleep(6000);
    const report = await call.report();
    const status = await (await fetch(`${base}/status`)).json();
    await call.run('status').then(shown => { call.shown.windows = shown.windows; });
    const measured = { videoRefused: connected.videoRefused, audioRefused: connected.audioRefused, serverState: status.state,
      pageAudioPackets: inbound(report, 'audio').packetsReceived, serverAudioPackets: status.receivedRtpPackets,
      pageHearsDb: pageSnr(call).medianDb, serverHearsDb: status.inboundSnrDb };
    bar('the call connects as audio', 'video refused, audio both ways', measured,
      connected.videoRefused && !connected.audioRefused && status.state === 'Connected' && measured.pageAudioPackets > 100 && measured.serverAudioPackets > 100);
  } finally {
    await call.close();
  }
}

async function videoOnly() {
  await network();
  for (const receiveAudio of [false, true]) {
    const name = receiveAudio ? 'microphone: false' : 'microphone: false, receiveAudio: false';
    const call = await open();
    try {
      await call.connect({ camera: true, microphone: false, receiveAudio });
      await call.control('camera', 1);
      await call.during(6000);
      const sections = (await call.run('sdp')).filter(l => l.startsWith('m=')).map(l => l.split(' ')[0]);
      if (!receiveAudio) {
        bar(`connects without audio and shows the picture, ${name}`, 'no audio section; more than 30 pictures both ways',
          { sections, page: call.shown.video.length, server: call.server.camera.length }, !sections.includes('m=audio') && call.shown.video.length > 30 && call.server.camera.length > 30);
      } else {
        const heard = pageSnr(call);
        note(`page hears before its microphone, ${name}`, heard);
      }
      // What had frozen before the microphone came, so that a freeze can be placed before or after it.
      const freezesBefore = inbound(await call.report(), 'video').freezeCount;
      const at = Date.now();
      await call.run('microphoneOn');
      await call.during(8000);
      const hpd = serverSnr(call, at + 1000);
      bar(`the server hears the page once the microphone is on, ${name}`, 'SNR >= 30 dB', hpd, hpd.medianDb >= 30);
      if (receiveAudio) {
        const page = pageSnr(call, at + 1000);
        bar(`the page hears the server, ${name}`, 'SNR >= 30 dB', page, page.medianDb >= 30);
      }
      const report = await call.report();
      const freezes = { chrome: inbound(report, 'video').freezeCount, chromeBeforeTheMicrophone: freezesBefore, hpd: call.server.status.camera.inbound.freezeCount,
        longestPageGapMsAroundTheMicrophone: round(longestGap(call.shown.video.filter(p => p[0] >= at - 1000 && p[0] < at + 3000).map(p => p[0])), 0) };
      bar(`the picture never freezes, ${name}`, 'freezeCount 0 at both ends', freezes, freezes.chrome === 0 && freezes.hpd === 0);
    } finally {
      await call.close();
    }
  }
}

/** Polls until `check` says something, and returns it with the milliseconds it took; null after `limitMs`. */
async function timeUntil(check, limitMs = 5000) {
  const started = Date.now();
  while (Date.now() - started < limitMs) {
    const value = await check();
    if (value) return { ms: Date.now() - started, value };
    await sleep(50);
  }
  return { ms: null, value: null };
}

async function nobodyReads() {
  await network();
  await post('/video/reads?camera=0');
  const call = await open();
  try {
    // The page keeps its size, as paths 1 and 3 do: left to itself Chrome starts a 720p source smaller and takes its
    // time, and it scales what it is asked to scale from that, so fewer than the pixels asked for arrive for a while.
    await call.connect({ camera: true, maintainResolution: true });
    const stopped = await timeUntil(async () => (await call.run('sending')).active === false);
    await sleep(Math.max(0, 2000 - (Date.now() - call.connectedAt)));
    const at2s = await call.run('sending');
    await call.during(3000);
    const later = await call.run('sending');
    const nothing = { stoppedAfterMs: stopped.ms === null ? null : Date.now() - call.connectedAt > 2000 ? stopped.ms : null,
      framesAt2s: at2s.frames, framesAfter5s: later.frames, active: later.active, delivered: call.server.camera.length, sendPause: call.server.status.camera.state.sendPause,
      receivePause: call.server.status.camera.state.receivePause };
    bar('nobody reads the camera: the page sends nothing', 'within 2 s of connecting; no frame encoded in the 3 s after',
      nothing, stopped.ms !== null && stopped.ms <= 2000 && later.active === false && later.frames === at2s.frames && call.server.camera.length === 0);

    const readAt = Date.now();
    await call.control('read');
    const first = await timeUntil(async () => { await call.collect(); return call.server.camera.length > 0; });
    const picture = { afterMs: first.ms === null ? null : round(call.server.camera[0][0] - readAt, 0), roundTripMs: round(call.server.status.roundTripMs ?? null) };
    bar('a read brings the picture', 'within a round trip and a keyframe: 1 s on this path', picture, picture.afterMs !== null && picture.afterMs <= 1000);

    await call.during(2000);
    const wantAt = Date.now();
    await call.control('want', 320);
    const small = await timeUntil(async () => { await call.collect(); return call.server.camera.find(p => p[0] > wantAt && p[3] === 320); });
    await call.during(1000, 100);
    const before = await call.run('sending');
    const beforeAt = Date.now();
    await call.during(4000);
    const after = await call.run('sending');
    const seconds = (Date.now() - beforeAt) / 1000;
    const arrived = call.server.camera.filter(p => p[0] >= beforeAt);
    const asked = { followedAfterMs: small.value ? round(small.value[0] - wantAt, 0) : null, widths: [...new Set(arrived.map(p => p[3]))],
      encodedPerSecond: round((after.frames - before.frames) / seconds), arrivedPerSecond: round(arrived.length / seconds), scale: round(after.scale, 2), maxFrameRate: after.rate };
    bar('320 wide at 10 pictures a second is what arrives', 'followed within 1 s; every picture 320 wide; 8 to 11 a second encoded and arriving', asked,
      asked.followedAfterMs !== null && asked.followedAfterMs <= 1000 && asked.widths.join() === '320'
        && asked.encodedPerSecond >= 8 && asked.encodedPerSecond <= 11 && asked.arrivedPerSecond >= 8 && asked.arrivedPerSecond <= 11);
    await call.control('want', 0);
    const full = await timeUntil(async () => { const sent = await call.run('sending'); return sent.scale === 1 && sent.rate === undefined && sent; });
    bar('wanting all of it again lifts the limits', 'within 1 s', { afterMs: full.ms }, full.ms !== null && full.ms <= 1000);

    // The other direction: the page asks of the server.
    await call.control('camera', 1);
    await call.during(3000);
    await call.run('wish', 'camera', { paused: true });
    const paused = await timeUntil(async () => { await call.collect(); return String(call.server.status.camera.state.sendPause).includes('Requested'); });
    await call.during(1000);
    const shownAtPause = call.shown.video.length;
    const sentAtPause = call.server.status.camera.sent.frames;
    await call.during(2000);
    const halted = { saidAfterMs: paused.ms, sendPause: call.server.status.camera.state.sendPause,
      shownInTheTwoSecondsAfter: call.shown.video.length - shownAtPause, sentInTheTwoSecondsAfter: call.server.status.camera.sent.frames - sentAtPause };
    bar('the page pauses the server\'s picture', 'said within 1 s; then nothing sent or shown', halted,
      paused.ms !== null && paused.ms <= 1000 && halted.shownInTheTwoSecondsAfter === 0 && halted.sentInTheTwoSecondsAfter === 0);
    const resumeAt = Date.now();
    await call.run('wish', 'camera', { maxWidth: 320 });
    const resumed = await timeUntil(async () => { await call.collect(); return call.shown.video.find(p => p[0] > resumeAt); });
    await call.during(2000);
    const resumedSmall = { firstAfterMs: resumed.value ? round(resumed.value[0] - resumeAt, 0) : null,
      widths: [...new Set(call.shown.video.filter(p => p[0] > resumeAt + 1000).map(p => p[3]))] };
    bar('the page asks for 320 wide, and gets it', 'a picture within 1 s; 320 wide after that', resumedSmall,
      resumedSmall.firstAfterMs !== null && resumedSmall.firstAfterMs <= 1000 && resumedSmall.widths.join() === '320');
  } finally {
    await post('/video/reads?camera=1');
    await call.close();
  }
}

async function receiveLater() {
  await network();
  const call = await open();
  try {
    await call.connect({ receiveVideo: false });
    await call.during(4000);
    const audio = await call.run('sending');
    const sections = (await call.run('sdp')).filter(l => l.startsWith('m=')).map(l => l.split(' ')[0]);
    bar('an audio call on a server with video is unchanged', 'one audio section: no video, no data channel',
      { sections, offeredVideo: audio.video, offeredChannel: audio.channel, heardDb: pageSnr(call).medianDb, serverHearsDb: serverSnr(call).medianDb },
      sections.join() === 'm=audio' && !audio.video && !audio.channel && pageSnr(call).medianDb >= 30 && serverSnr(call).medianDb >= 30);

    await call.control('camera', 1);
    const concealedBefore = inbound(await call.report(), 'audio').concealedSamples ?? 0;
    const missingBefore = call.server.status.audio.missingMs;
    const askedAt = Date.now();
    await call.run('receiveVideo', true);
    const shown = await timeUntil(async () => { await call.collect(); return call.shown.video[0]; });
    await call.during(4000);
    const now = await call.run('sending');
    const concealed = (inbound(await call.report(), 'audio').concealedSamples ?? 0) - concealedBefore;
    const came = { pictureAfterMs: shown.value ? round(shown.value[0] - askedAt, 0) : null, sameIceCredentials: now.ufrag === audio.ufrag, dataChannel: now.channel,
      concealedMs: round(concealed / 48, 0), serverMissingMs: round(call.server.status.audio.missingMs - missingBefore, 0),
      heard: pageSnr(call, askedAt - 500), serverHears: serverSnr(call, askedAt - 500) };
    bar('setReceiveVideo during a call brings the picture without a gap in the sound', 'picture within 2 s; same ICE credentials; no more than 40 ms concealed or missing', came,
      came.pictureAfterMs !== null && came.pictureAfterMs <= 2000 && came.sameIceCredentials && came.dataChannel
        && came.concealedMs <= 40 && came.serverMissingMs <= 40 && came.heard.medianDb >= 30 && came.serverHears.medianDb >= 30);

    await call.run('receiveVideo', false);
    await call.during(1000);
    const atOff = call.shown.video.length;
    await call.during(2000);
    bar('setReceiveVideo(false) ends the pictures', 'none in the 2 s after the first', { after: call.shown.video.length - atOff }, call.shown.video.length === atOff);
  } finally {
    await call.close();
  }
}

const all = [
  ['1', 'clean', clean], ['2', '5 % random loss', randomLoss], ['3', '100 ms and 500 kbit/s', narrowPath], ['4', 'camera off and on', offAndOn],
  ['5', 'camera and screen', cameraAndScreen], ['6', 'ICE restart', iceRestart], ['7', 'lip sync', async () => { await lipSync(); await avatar(); }], ['8', 'a server without video', serverWithoutVideo],
  ['9', 'video only, then the microphone', videoOnly],
  ['10', 'receive requests', async () => { await nobodyReads(); await receiveLater(); }]];

async function run(id, title, path) {
  if (only && !only.includes(id)) return;
  current = { id, title, bars: [], numbers: {} };
  paths.push(current);
  const before = cpuTimes();
  const started = Date.now();
  current.startedAt = started;
  // Which programs the processor went to 5 s in, for reading a miss: it may be none of ours.
  let busiest = null;
  const look = setTimeout(() => execFile('ps', process.platform === 'darwin' ? ['-Aro', 'pcpu=,comm='] : ['-Ao', 'pcpu=,comm=', '--sort=-pcpu'], (error, lines) => {
    busiest = error ? String(error.message) : lines.split('\n').slice(0, 8).map(line => line.trim().replace(/ +.*\//, ' ')).join(', ');
  }), 5000);
  try {
    await path();
  } catch (error) {
    bar('the path ran', 'no error', { error: String(error.message ?? error).slice(0, 400) }, false);
  }
  clearTimeout(look);
  // When HPD's process and the relay in it stood still for more than 50 ms: [seconds into the path, ms].
  if (harness) {
    const stalls = await (await fetch(`${base}/stalls?from=${started}`)).json().catch(() => null);
    note('stalls of the HPD process', stalls?.map(([at, ms]) => [round((at - started) / 1000, 1), ms]) ?? null);
  }
  current.seconds = round((Date.now() - started) / 1000, 0);
  current.load = loadSince(before);
  current.load.busiest = busiest;
  console.log(`      ${id}  load ${JSON.stringify(current.load)}, ${current.seconds} s`);
}

mkdirSync(outDir, { recursive: true });
const started = Date.now();
let version = null;
let fatal = null;
try {
  if (!existsSync(harnessDll)) throw new Error(`harness not built: ${harnessDll}`);
  await run('shaper', 'the relay, without WebRTC', async () => {
    const test = await new Promise(done => execFile('dotnet', [harnessDll, '--shaper-test'], { timeout: 90000 }, (error, stdout, stderr) => done({ error, stdout, stderr })));
    if (!test.stdout.trim()) throw new Error(`the shaper test wrote nothing (${test.error?.message ?? 'exit 0'}): ${test.stderr.slice(-300)}`);
    const report = JSON.parse(test.stdout.trim().split('\n').at(-1));
    for (const check of report.checks) bar(check.name, 'rate 500 +/- 10 kbit/s; delay as stated +/- 5 ms (30 ms with a full queue); loss 5 +/- 0.5 %', check.measured, check.pass);
  });
  const port = await freePort();
  base = `http://localhost:${port}`;
  await startHarness(port);
  const { chromium } = loadPlaywright();
  browser = await chromium.launch({
    channel, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream', '--autoplay-policy=no-user-gesture-required'],
  });
  version = `${channel ?? 'chromium'} ${browser.version()}`;
  for (const [id, title, path] of all) await run(id, title, path);
} catch (error) {
  fatal = String(error.message ?? error);
  console.log('ERROR ' + (error?.stack ?? error));
} finally {
  await browser?.close().catch(() => {});
  harness?.kill('SIGTERM');
}

const bars = paths.flatMap(p => p.bars);
const missed = bars.filter(b => !b.pass).length;
const summary = { when: new Date().toISOString(), browser: version, address, seconds: round((Date.now() - started) / 1000, 0), fatal,
  passed: bars.length - missed, missed, paths, harnessLogTail: fatal ? harnessLog.slice(-20) : undefined };
writeFileSync(join(outDir, 'chrome-video.json'), JSON.stringify(summary, null, 1));
const cell = value => JSON.stringify(value).replace(/\|/g, '/');
const markdown = [`## Chrome video acceptance (${version ?? 'no browser'}): ${summary.passed} bars passed, ${missed} missed, ${summary.seconds} s`,
  ...paths.flatMap(p => ['', `### Path ${p.id}: ${p.title} (load ${p.load?.loadAverage1m}, CPU ${p.load?.busyPercent} % of ${p.load?.cpus}, ${p.seconds} s)`, '',
    '| what | bar | measured | result |', '|---|---|---|---|',
    ...p.bars.map(b => `| ${b.name} | ${b.bar} | \`${cell(b.measured)}\` | ${b.pass ? 'pass' : '**MISS**'} |`),
    ...Object.entries(p.numbers).map(([name, value]) => `| ${name} | | \`${cell(value)}\` | |`)]),
  ...(fatal ? ['', `**Run error:** ${fatal}`] : [])].join('\n');
writeFileSync(join(outDir, 'chrome-video.md'), markdown + '\n');
if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, markdown + '\n');
console.log(`\n${summary.passed} bars passed, ${missed} missed${fatal ? ', run error' : ''}; ${summary.seconds} s; summary in ${outDir}`);
process.exit(missed > 0 || fatal || bars.length === 0 ? 1 : 0);
