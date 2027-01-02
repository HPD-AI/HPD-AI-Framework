#!/usr/bin/env node
// The acceptance run of browser video and of recovery (V-S5 design 8, V-S8 design 6 and 7), in Chrome, Firefox and Safari:
// starts the BrowserHarness, drives its pages (the built TypeScript client) over WebDriver through the paths, each with its bar,
// and writes every number, passed or not, to browser-video-<browser>.json and .md in the output directory. A bar that cannot run
// in the browser is reported as not run, never as passed (the table below). Exits 1 when a bar is missed. See README.md.
//
//   node browser-video.mjs --browser chrome|firefox|safari [--size 1280x720] [--paths shaper,1,2,...] [--without b5,...] [--libopus PATH]
//     [--out DIR] [--address A] [--driver PATH] [--binary PATH] [--reader elements]
//
// Environment: BROWSER_NAME, BROWSER_BINARY, HPD_LIBOPUS_PATH, HARNESS_DLL, INTEROP_OUT, QUIET_WAIT, GITHUB_STEP_SUMMARY. The
// harness must be built with libvpx staged (HPD-Video.Codecs.Vpx.Native) and the client built (dist/). The address is this
// machine's first LAN IPv4 address unless given: HPD, the relay and the browser must reach each other.

import { execFile } from 'node:child_process';
import { readdirSync, rmSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { bar, currentPath, harnessDll, longestGap, median, note, option, outDir, pageStalls, post, psnrOf,
  round, runPath, setCannotRun, sleep, startHarness, summarise, timeUntil, watchStalls } from './common.mjs';
import { bridgePaths } from './bridge-paths.mjs';
import { BROWSERS, driverLog, launch } from './webdriver.mjs';

const name = option('browser', 'BROWSER_NAME', 'chrome');
if (!BROWSERS.includes(name)) throw new Error(`unknown browser ${name}`);
const Name = name[0].toUpperCase() + name.slice(1);
const only = option('paths', undefined, undefined)?.split(',');
const without = option('without', undefined, '').split(',');
// A Mac runner has three processors and runs both ends of the call: its pictures are smaller (V-S8 design 6.2).
const size = option('size', undefined, process.platform === 'darwin' ? '640x360' : '1280x720');
const [WIDTH, HEIGHT] = size.split('x').map(Number);
const reader = option('reader', undefined, undefined);

// What cannot run where, in one place. `feature` is what the page finds out about the browser (harness.features()), or what a
// path finds out as it runs; its bars are not run only where that says false. An entry without one holds in every browser.
const features = { microphone: !(process.platform === 'darwin' && process.env.CI && option('browser', undefined, undefined) === 'chrome'),
  limitsRate: name !== 'safari' };
const CANNOT_RUN = [
  { bar: /estimatedPlayoutTimestamp/, feature: 'estimatedPlayoutTimestamp', why: 'the browser reports no estimatedPlayoutTimestamp' },
  { bar: /^no freeze, HPD to|^the picture never freezes/, feature: 'freezeCount', why: 'the browser counts no freezes (freezeCount)' },
  { bar: /^time frozen, HPD to/, feature: 'totalFreezesDuration', why: 'the browser times no freezes (totalFreezesDuration)' },
  { bar: /^no audio gap, HPD to|^no gap in the voice, HPD to|^setReceiveVideo during/, feature: 'concealedSamples', why: 'the browser counts no concealed samples' },
  { path: '13', feature: 'hides', why: 'another tab in front does not hide a page of this browser under WebDriver' },
  { path: 'own', feature: 'microphone', why: 'Chrome on GitHub\'s Mac never answers a request for a microphone, a fake one either, and its sound stops with it' },
  { path: '10', bar: /^no more is encoded/, feature: 'limitsRate', why: 'Safari takes a limit of its picture rate (maxFramerate), says that it has it, and encodes every picture' },
  { path: 's4', feature: 'tabSound', why: 'the browser gives no sound with a tab it is asked to share under WebDriver' },
];
setCannotRun((path, what) => CANNOT_RUN.find(entry => (entry.path === undefined || entry.path === path)
  && (entry.bar === undefined || (what !== undefined && entry.bar.test(what)))
  && (entry.feature === undefined || features[entry.feature] === false))?.why ?? null);

const launchOptions = { driver: option('driver', undefined, undefined), binary: option('binary', 'BROWSER_BINARY', undefined) };
let base;
let browser;
const shotsIn = directory => { try { return readdirSync(directory).filter(f => f.endsWith('.png')); } catch { return []; } };
const network = (settings = {}) => post(`/net?${new URLSearchParams(settings)}`);

/** A tab on one of the harness's pages, ready, watched for stalls, and allowed to play sound. */
async function openPage(path) {
  const page = await browser.newPage();
  await page.goto(`${base}${path}`);
  await page.waitForFunction(() => window.ready);
  await page.evaluate(watchStalls);
  return page;
}

let shots = 0;
/** Closes a page of a path: what its picture was, its errors and its stalls are kept. */
async function closePage(page) {
  // Kept only for a path that missed something.
  await page.screenshot(join(outDir, `${name}-path-${currentPath().id}-${++shots}.png`)).catch(() => {});
  const errors = await page.evaluate(() => window.__errors).catch(() => []);
  if (errors?.length) note('page errors', errors.slice(0, 5));
  const unconnected = await page.evaluate(() => window.__connections).catch(() => []);
  if (unconnected?.length) note('connections that were not there after 6 s', unconnected.slice(0, 3));
  pageStalls(await page.evaluate(() => window.__stalls).catch(() => []));
}

/** A page, and everything both ends have measured of its call, collected as it comes. */
async function open() {
  const page = await openPage(`/video${reader ? `?reader=${reader}` : ''}`);
  await page.click('#go');
  const call = {
    page, pcId: null,
    server: { camera: [], screen: [], windows: [], beeps: [], sides: [], sideBeeps: [], bandwidth: [], reports: [], status: null },
    shown: { video: [], screen: [], windows: [], beeps: [], sides: [], screenBeeps: [], own: { flashes: [], beeps: [] }, events: [], written: {} },
    run: (method, ...args) => page.evaluate((n, a) => window.harness[n](...a), method, args),
    async connect(options) {
      const connected = await call.run('connect', options);
      call.pcId = connected.pcId;
      call.connectedAt = Date.now();
      // A browser that plays only after a click gets one.
      if ((await call.run('life')).marks.some(([, what]) => what === 'playback blocked')) await page.click('#go');
      return connected;
    },
    control: (command, value = 0) => post(`/video/control?id=${call.pcId}&command=${command}&value=${value}`),
    async collect() {
      const s = call.server;
      const response = await fetch(`${base}/video/status?id=${call.pcId}&camera=${s.camera.length}&screen=${s.screen.length}&windows=${s.windows.length}&beeps=${s.beeps.length}&sides=${s.sides.length}&sideBeeps=${s.sideBeeps.length}`);
      if (!response.ok) throw new Error(`status: ${response.status}`);
      s.status = await response.json();
      if (s.status.error) throw new Error(`the harness's call failed: ${s.status.error}`);
      s.camera.push(...s.status.camera.pictures);
      s.screen.push(...s.status.screen.pictures);
      s.windows.push(...s.status.audio.windows);
      s.beeps.push(...s.status.audio.beeps);
      s.sides.push(...s.status.screenAudio.windows);
      s.sideBeeps.push(...s.status.screenAudio.beeps);
      for (const r of s.status.senderReports) if (!s.reports.some(h => h[0] === r[0] && h[1] === r[1])) s.reports.push(r);
      const { targetBitrate, limit, lossFraction, state } = s.status.bandwidth ?? {};
      s.bandwidth.push([round((Date.now() - (call.connectedAt ?? Date.now())) / 1000, 1), round(targetBitrate / 1000), limit, round(lossFraction, 2), state]);
      const p = call.shown;
      const shown = await call.run('status', p.video.length, p.screen.length, p.windows.length, p.sides.length);
      p.sides.push(...shown.sides);
      p.screenBeeps = shown.screenBeeps;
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
    close: async () => {
      await closePage(page);
      await call.run('close').catch(() => {});
      await page.close();
    },
  };
  return call;
}

const rtp = (report, type, kind, index = 0) => report.rows.filter(r => r.type === type && r.kind === kind).sort((a, b) => Number(a.mid) - Number(b.mid))[index] ?? {};
const inbound = (report, kind, index) => rtp(report, 'inbound-rtp', kind, index);
const outbound = (report, kind, index) => rtp(report, 'outbound-rtp', kind, index);

/** The median SNR of the windows in which the tone is there at more than half its largest amplitude. */
function snrOf(windows, amplitudeAt, snrAt, from = 0, to = Infinity, frequencyAt = null) {
  const chosen = windows.filter(w => w[0] >= from && w[0] < to);
  const loudest = Math.max(0, ...chosen.map(w => w[amplitudeAt]));
  const present = chosen.filter(w => w[amplitudeAt] > loudest / 2 && w[amplitudeAt] > 100);
  const hertz = present.map(w => w[frequencyAt]);
  return { medianDb: round(median(present.map(w => w[snrAt])) ?? null), windows: chosen.length, withTone: present.length,
    ...(frequencyAt !== null && hertz.length > 0 && { hertz: median(hertz) }) };
}
const serverSnr = (call, from, to) => snrOf(call.server.windows, 2, 1, from, to);
const pageSnr = (call, from, to) => snrOf(call.shown.windows, 2, 1, from, to, 3);
/** The answer's sections of a kind: rejected (port 0), or the direction the server states. */
const sectionsOf = (lines, kind) => lines.join('\n').split(/\n(?=m=)/).filter(s => s.startsWith(`m=${kind}`))
  .map(s => s.split(' ')[1] === '0' ? 'rejected' : s.match(/^a=(sendrecv|sendonly|recvonly|inactive)$/m)?.[1] ?? 'sendrecv');
/** The gaps of more than 150 ms between pictures: when each ended, in seconds into the path as the stalls are, and how long it was. */
const gapsIn = (pictures, captureAt = null) => pictures.slice(1).map((p, i) => [pictures[i], p]).filter(([a, b]) => b[0] - a[0] > 150)
  .map(([a, b]) => ({ at: round((b[0] - currentPath().startedAt) / 1000, 1), arrivalMs: round(b[0] - a[0], 0),
    ...captureAt === null ? {} : { captureMs: a[captureAt] === null || b[captureAt] === null ? null : round(b[captureAt] - a[captureAt], 0) }, numbers: [a[1], b[1]] }));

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
    for (const [name, frames] of [[`HPD to ${Name}`, toPage], [`${Name} to HPD`, toHpd]]) {
      bar(`frames decoded of encoded, ${name}`, '>= 95 %', { ...frames, percent: round(100 * frames.decoded / frames.encoded, 2) }, frames.decoded >= 0.95 * frames.encoded);
    }
    bar(`no freeze, HPD to ${Name}`, 'freezeCount 0', freezes.chrome, freezes.chrome.count === 0);
    // A gap between pictures that were also captured that far apart was in what Chrome sent, as on a machine short of CPU.
    const gaps = gapsIn(call.server.camera, 4);
    note(`gaps in the pictures, HPD to ${Name}`, gapsIn(call.shown.video));
    const captured = gaps.filter(g => g.captureMs > 150).length;
    bar(`no freeze, ${Name} to HPD`, 'FreezeCount 0, but for gaps Chrome captured', { ...freezes.hpd, gapsCaptured: captured, gaps }, freezes.hpd.count <= captured);
    for (const [name, pictures] of [[`HPD to ${Name}`, call.shown.video], [`${Name} to HPD`, call.server.camera]]) {
      const psnr = psnrOf(pictures);
      const after5 = psnrOf(pictures.filter(p => p[0] >= pictures[0][0] + 5000));
      bar(`PSNR of every picture, ${name}`, `>= 30 dB, all ${size}`, { ...psnr, after5sMin: after5.min }, psnr.compared > 100 && psnr.otherSize === 0 && psnr.min >= 30);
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
      [`HPD to ${Name}`, call.shown.video, inbound(report, 'video').totalFreezesDuration, inbound(report, 'video').freezeCount],
      [`${Name} to HPD`, call.server.camera, seconds(server.camera.inbound.totalFreezesDuration), server.camera.inbound.freezeCount]];
    for (const [name, pictures, frozen, count] of directions) {
      const psnr = psnrOf(pictures);
      bar(`no wrong picture, ${name}`, 'every picture >= 27 dB', psnr, psnr.compared > 100 && psnr.otherSize === 0 && psnr.min >= 27);
      bar(`time frozen, ${name}`, '< 5 %', { frozenSeconds: round(frozen, 2), ofSeconds: round(span(pictures), 1), percent: round(100 * frozen / span(pictures), 2), freezes: count },
        pictures.length > 100 && frozen < 0.05 * span(pictures));
    }
    note(`gaps in the pictures, HPD to ${Name}`, gapsIn(call.shown.video));
    note(`gaps in the pictures, ${Name} to HPD`, gapsIn(call.server.camera, 4));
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
    for (const [name, link] of [[`${Name} to HPD`, net.up], [`HPD to ${Name}`, net.down]]) {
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
    for (const [name, type, bytes, header] of [[`${Name} to HPD`, 'outbound-rtp', 'bytesSent', 'headerBytesSent'], [`HPD to ${Name}`, 'inbound-rtp', 'bytesReceived', 'headerBytesReceived']]) {
      const rates = { cameraKbps: rate(early, late, type, bytes, header, 0), screenKbps: rate(early, late, type, bytes, header, 1) };
      bar(`the screen gets at least the camera's rate, ${name}`, 'screen >= camera, from 15 s', rates, rates.screenKbps >= rates.cameraKbps && rates.screenKbps > 0);
    }
    const pageHears = pageSnr(call), hpdHears = serverSnr(call);
    bar(`audio SNR median, HPD to ${Name}`, '>= 30 dB', { ...pageHears, from15s: pageSnr(call, call.connectedAt + 15000).medianDb }, pageHears.medianDb >= 30);
    bar(`audio SNR median, ${Name} to HPD`, '>= 30 dB', { ...hpdHears, from15s: serverSnr(call, call.connectedAt + 15000).medianDb }, hpdHears.medianDb >= 30);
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
    const back = { [`${Name} to HPD`]: [], [`HPD to ${Name}`]: [] };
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
      back[`${Name} to HPD`].push(toHpd ? round(toHpd[0] - at, 0) : null);
      back[`HPD to ${Name}`].push(toPage ? round(toPage[0] - at, 0) : null);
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
    bar(`no audio gap, HPD to ${Name}`, 'concealedSamples 0', concealed, concealed.concealedSamples === 0);
    const server = { missingMs: round(call.server.status.audio.missingMs - missing), lostPackets: call.server.status.audioLost - lost, longestArrivalGapMs: round(call.server.status.audio.longestArrivalGapMs) };
    bar(`no audio gap, ${Name} to HPD`, 'no time without a frame on the call timeline, no packet lost', server, server.missingMs === 0 && server.lostPackets === 0);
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

/** An ended picture ends at the page, and the next one starts; what the page asks is what the server's state says. */
async function endedPictureAndPeerRequest() {
  const call = await open();
  const within = async (ms, holds) => {
    const at = Date.now();
    for (;;) {
      await call.collect();
      if (await holds()) return { ms: Date.now() - at, ok: true };
      if (Date.now() - at > ms) return { ms: Date.now() - at, ok: false };
      await sleep(50);
    }
  };
  const said = what => call.shown.events.filter(e => e === what).length;
  try {
    await call.connect({ camera: true });
    await call.control('camera', 1);
    await call.during(5000);
    for (const [cycle, quiet] of [['first', 3000], ['second', 500]]) {
      const nulls = said('track video null'), starts = said('track video');
      await call.control('end');
      const ended = await within(1000, async () => said('track video null') > nulls && await call.run('shownPictures') === 0);
      bar(`ended picture, ${cycle}: the page has none`, 'track null and no picture in the element within 1000 ms', ended, ended.ok);
      const from = Date.now() + 500;
      await call.during(quiet);
      const late = call.shown.video.filter(p => p[0] > from).length;
      bar(`ended picture, ${cycle}: nothing more is sent`, 'no picture after 500 ms', { pictures: late }, late === 0);
      const written = call.server.status.cameraWritten;
      await call.control('camera', 1);
      const back = await within(2000, async () => said('track video') > starts && await call.run('shownPictures') === 1
        && call.shown.video.some(p => p[1] > written));
      bar(`ended picture, ${cycle}: the next one`, 'the stream again and a new picture within 2000 ms', back, back.ok);
      await call.during(1500);
    }
    for (const [name, request, holds] of [
      ['320 wide', { maxWidth: 320 }, s => s.peerRequest.maxWidth === 320 && !s.peerRequest.isPaused],
      ['paused', { paused: true }, s => s.peerRequest.isPaused && s.sendPause === 'Requested'],
      ['everything', {}, s => !s.peerRequest.maxWidth && !s.peerRequest.isPaused && s.sendPause === 'None'],
    ]) {
      await call.run('wish', 'camera', request);
      const seen = await within(1000, async () => holds(call.server.status));
      bar(`peer request, ${name}`, 'in the call state within 1000 ms', { ...seen, state: call.server.status.peerRequest }, seen.ok);
    }
  } finally {
    await call.close();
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
      bar(`picture back after the restart, ${name}, HPD to ${Name}`, 'no gap over 2000 ms', gap, times.length > 30 && gap.longestMs <= 2000 && gap.lastPictureAfterMs > 5000);
      if (on) {
        const first = call.server.camera[counts.server];
        bar(`picture back after the restart, ${name}, ${Name} to HPD`, '<= 2000 ms', { ms: first ? round(first[0] - at, 0) : null }, first && first[0] - at <= 2000);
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
    note(`held by Chrome, HPD to ${Name}`, every.slice(1).map((b, i) => [round((b[0] - call.connectedAt) / 1000, 0),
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
      for (const [direction, measured, least] of [[`HPD to ${Name} (estimatedPlayoutTimestamp)`, playout, 20], [`${Name} to HPD (CaptureTime of flash and beep, less what ${Name} said they were apart)`, offsets, 4]]) {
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
      note(`sound minus picture ${name}, each flash`, values.map(value => round(value, 0)));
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
        // The one audio section of such a call is the screen's sound, which comes with receiveVideo and HPD only sends on.
        const audio = sectionsOf(await call.run('sdp'), 'audio');
        bar(`connects without the voice and shows the picture, ${name}`, 'no audio section but the screen sound\'s; more than 30 pictures both ways',
          { sections, audio, page: call.shown.video.length, server: call.server.camera.length },
          audio.join() === 'sendonly' && call.shown.video.length > 30 && call.server.camera.length > 30);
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
    bar('320 wide at 10 pictures a second is what arrives', 'followed within 1 s; every picture 320 wide; 8 to 11 a second', asked,
      asked.followedAfterMs !== null && asked.followedAfterMs <= 1000 && asked.widths.join() === '320'
        && asked.arrivedPerSecond >= 8 && asked.arrivedPerSecond <= 11);
    bar('no more is encoded than is asked for', '8 to 11 pictures a second', { encodedPerSecond: asked.encodedPerSecond },
      asked.encodedPerSecond >= 8 && asked.encodedPerSecond <= 11);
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

// ---- the browser's own camera and microphone ----

/** One call from /browser, with the devices the browser has (the fake ones of a test run), as a page would open them. */
async function ownDevices() {
  await network();
  const page = await openPage('/browser');
  const run = (method, ...args) => page.evaluate((n, a) => window.page[n](...a), method, args);
  // What both sides have received so far, collected as it comes. The harness's pictures: [at, number, psnr, width, ...]; the
  // page's: [at, number, width]; windows: the harness's [at, snr440, amplitude440, amplitude1500, loudness], the page's
  // [at, SNR of its tone, amplitude, loudness, the tone's frequency].
  const hpd = { pictures: [], windows: [], status: null };
  const own = { pictures: [], windows: [], status: null };
  let id = null;
  const collect = async () => {
    const response = await fetch(`${base}/video/status?id=${encodeURIComponent(id)}&camera=${hpd.pictures.length}&windows=${hpd.windows.length}`);
    if (!response.ok) throw new Error(`GET /video/status: ${response.status}`);
    hpd.status = await response.json();
    hpd.pictures.push(...hpd.status.camera.pictures);
    hpd.windows.push(...hpd.status.audio.windows);
    own.status = await run('status', own.pictures.length, own.windows.length);
    own.pictures.push(...own.status.pictures);
    own.windows.push(...own.status.windows);
  };
  const until = (check, limitMs) => timeUntil(async () => { await collect(); return check(); }, limitMs, 100);
  const during = async ms => {
    for (const end = Date.now() + ms; Date.now() < end; await sleep(100)) await collect();
  };
  const control = (command, value) => post(`/video/control?id=${encodeURIComponent(id)}&command=${command}&value=${value}`);
  const seenSince = (side, at) => side.pictures.filter(p => p[0] > at);
  const hpdWidth = () => hpd.pictures.at(-1)?.[3], pageWidth = () => own.pictures.at(-1)?.[2];
  try {
    await page.click('#start');
    // Not waited for in the page: devices that never open would hold the driver up, and say nothing.
    let started;
    const opened = await timeUntil(async () => (started = await page.evaluate(() => Promise.race([window.page.started(), new Promise(done => setTimeout(done, 200))]))), 30000, 100);
    if (opened.ms === null) throw new Error(`the call did not start in 30 s: ${JSON.stringify(await run('starting'))}`);
    if (!started || started.failed) throw new Error(`the call did not start: ${started?.failed ?? 'the click did nothing'}`);
    id = started.pcId;
    const connected = await timeUntil(async () => (await run('status', 1e9, 1e9)).state === 'connected', 30000, 100);
    bar('connects', 'connected within 30 s, no section refused', { ms: connected.ms, ...started, pcId: undefined },
      connected.ms !== null && !started.videoRefused && !started.audioRefused);
    await control('camera', 1);

    const sent = await until(() => hpd.pictures.length > 0, 30000);
    bar('HPD sees the camera', 'a picture within 30 s', { ms: sent.ms }, sent.ms !== null);
    let from = Date.now();
    await during(5000);
    const sees = seenSince(hpd, from).length;
    const loud = hpd.windows.filter(w => w[0] > from && w[4] > 100).length;
    bar('HPD goes on seeing the camera', 'at least 30 pictures in 5 s', { pictures: sees, width: hpdWidth() }, sees >= 30);
    // A fake microphone beeps in one browser and hums in another, so loudness is all that is asked of it.
    bar('HPD hears the microphone', 'at least 5 windows of sound in 5 s', { loudWindows: loud, of: hpd.windows.filter(w => w[0] > from).length }, loud >= 5);
    const heard = own.windows.filter(w => w[0] > from);
    // A browser that catches up plays faster for a while, and the tone is higher then: Safari on GitHub's Mac at 633 Hz for 5 s,
    // clean and as loud as before. So its frequency may be 10 % off; how clean it is has no such room.
    const tone = heard.filter(w => w[1] >= 20 && w[2] > 300 && Math.abs(w[4] - 600) <= 60).length;
    bar('the page hears HPD\'s tone', 'within 10 % of 600 Hz, SNR >= 20 dB, in 80 % of the windows of 5 s',
      { windows: heard.length, tone, frequency: [Math.min(...heard.map(w => w[4])), Math.max(...heard.map(w => w[4]))], medianSnr: median(heard.map(w => w[1])), audio: own.status.audio },
      heard.length >= 20 && tone >= heard.length * 0.8);
    bar('no picture before it is asked for', 'none', { pictures: own.pictures.length }, own.pictures.length === 0);

    await run('receiveVideo', true);
    const shown = await until(() => own.pictures.length > 0, 10000);
    bar('setReceiveVideo(true): HPD\'s picture arrives', 'within 10 s', { ms: shown.ms }, shown.ms !== null);
    from = Date.now();
    await during(5000);
    bar('the page goes on seeing HPD', 'at least 30 pictures in 5 s', { pictures: seenSince(own, from).length, width: pageWidth() }, seenSince(own, from).length >= 30);
    // A call starts low: HPD's picture grows with what the link is found to carry, and only one that is larger can become smaller.
    const grown = await until(() => pageWidth() > 320, 20000);
    const full = pageWidth();
    bar('HPD\'s picture grows', 'over 320 wide within 20 s more', { ms: grown.ms, width: full }, grown.ms !== null);

    await run('camera', false);
    await during(2000);
    from = Date.now();
    await during(2000);
    bar('camera off: no more pictures at HPD', 'none for 2 s, from 2 s after', { pictures: seenSince(hpd, from).length }, seenSince(hpd, from).length === 0);
    from = Date.now();
    await run('camera', true);
    const again = await until(() => seenSince(hpd, from).length > 0, 10000);
    bar('camera on again: a picture at HPD', 'within 10 s', { ms: again.ms }, again.ms !== null);
    await during(3000);
    const before = hpdWidth();

    await control('want', 320);
    const small = await until(() => hpdWidth() <= 320, 10000);
    bar('HPD asks for 320 wide, and gets it', 'within 10 s', { ms: small.ms, before, width: hpdWidth() }, small.ms !== null && before > 320);
    await control('want', 0);
    const whole = await until(() => hpdWidth() >= before, 10000);
    bar('HPD asks for all of it, and gets it', 'within 10 s', { ms: whole.ms, width: hpdWidth() }, whole.ms !== null);

    await run('wish', { maxWidth: 320 });
    const narrow = await until(() => pageWidth() <= 320, 10000);
    bar('the page asks for 320 wide, and gets it', 'within 10 s', { ms: narrow.ms, before: full, width: pageWidth() }, narrow.ms !== null && full > 320);
    await run('wish', {});
    const wide = await until(() => pageWidth() >= full, 10000);
    bar('the page asks for all of it, and gets it', 'within 10 s', { ms: wide.ms, width: pageWidth() }, wide.ms !== null);

    // Read here, while both directions have been flowing for a while.
    const report = await run('report');
    note('the page\'s streams', report);
    const video = report.filter(r => r.kind === 'video' && r.codec);
    bar('video is VP8 both ways', 'video/VP8', video.map(r => `${r.type} ${r.codec}`),
      video.some(r => r.type === 'inbound-rtp') && video.some(r => r.type === 'outbound-rtp') && video.every(r => /vp8/i.test(r.codec)));

    await run('receiveVideo', false);
    await during(2000);
    from = Date.now();
    await during(2000);
    bar('setReceiveVideo(false): no more pictures', 'none for 2 s, from 2 s after', { pictures: seenSince(own, from).length }, seenSince(own, from).length === 0);
    from = Date.now();
    await run('receiveVideo', true);
    const back = await until(() => seenSince(own, from).length > 0, 10000);
    bar('setReceiveVideo(true) again: HPD\'s picture', 'within 10 s', { ms: back.ms }, back.ms !== null);

    await collect();
    const { errors, events } = own.status;
    note('the page\'s events', events.slice(0, 30));
    note('HPD\'s call', { state: hpd.status.state, failure: hpd.status.failure, error: hpd.status.error, loudness: round(Math.max(...hpd.windows.map(w => w[4])), 0) });
    bar('no error', 'none at the page or at HPD, and the call goes on', { errors, failure: hpd.status.failure, error: hpd.status.error, page: own.status.state, hpd: hpd.status.state },
      errors.length === 0 && !hpd.status.failure && !hpd.status.error && own.status.state === 'connected' && hpd.status.state === 'Connected');
  } finally {
    await closePage(page);
    await run('close').catch(() => {});
    await page.close();
  }
}

// ---- recovery (V-S8 design 5 and 7) ----

/** Collects until `check` says something; the milliseconds since `at`, by the collected time `check` returns, or null. */
async function since(call, at, check, limitMs) {
  const found = await timeUntil(async () => { await call.collect(); return check(); }, limitMs, 100);
  return found.value ? round(found.value - at, 0) : null;
}

// Row 11.
async function lostDevices() {
  await network();
  const call = await open();
  try {
    await call.connect({ camera: true, simulated: true });
    await call.during(5000);
    const offersNow = async () => (await call.run('life')).offers.length;
    // The first picture of video `source` after `at`, and the first window of the voice after `at` whose amplitude says it is
    // that of microphone `loud` (0.25) or of the quieter one (0.1); a window is 200 ms, so one that began before is not counted.
    const picture = (at, source) => () => call.server.camera.find(p => p[0] > at && p[6] === source)?.[0];
    const voice = (at, loud) => () => call.server.windows.find(w => w[0] > at + 200 && (loud ? w[2] > 5500 : w[2] > 1500 && w[2] < 5000))?.[0];
    bar('the call opened its devices', 'pictures of camera 1 and the voice of microphone 1 at HPD',
      { pictures: call.server.camera.length, amplitude: median(call.server.windows.slice(-10).map(w => w[2])) },
      call.server.camera.at(-1)?.[6] === 1 && call.server.windows.at(-1)?.[2] > 5500);

    for (const [kind, what, check] of [['video', 'camera', at => picture(at, 5)], ['audio', 'microphone', at => voice(at, false)]]) {
      const offers = await offersNow();
      const at = Date.now();
      await call.run('devices', 'unplug', kind);
      const back = await since(call, at, check(at), 8000);
      await call.during(Math.max(0, 4000 - (Date.now() - at)));
      bar(`the ${what} ends, another is there: back on it`, 'at HPD within 3 s, with no new offer', { ms: back, offers: await offersNow() - offers },
        back !== null && back <= 3000 && await offersNow() === offers);
    }

    // The only one left of each is unplugged.
    for (const [kind, what, id, check] of [['video', 'camera', 'cam-1', at => picture(at, 1)], ['audio', 'microphone', 'mic-1', at => voice(at, true)]]) {
      const offers = await offersNow();
      const at = Date.now();
      await call.run('devices', 'unplug', kind);
      await call.during(4500);
      const life = await call.run('life');
      const offeredAt = life.offers.slice(offers).map(t => t - at);
      const direction = life.directions.find(d => d[0] === kind);
      bar(`the ${what} ends with no other: off`, 'no offer before 3 s, then one that no longer sends it, by 4 s',
        { offersAfterMs: offeredAt, direction }, offeredAt.length === 1 && offeredAt[0] >= 2900 && offeredAt[0] <= 4000 && ['recvonly', 'inactive'].includes(direction?.[1]));
      const plugged = Date.now();
      await call.run('devices', 'plug', id);
      const back = await since(call, plugged, check(plugged), 8000);
      bar(`a ${what} appears: back`, 'at HPD within 2 s', { ms: back }, back !== null && back <= 2000);
      await call.during(1500);
    }
    note('the page\'s life', (await call.run('life')).marks);
  } finally {
    await call.close();
  }
}

// Row 12.
async function permissionTaken() {
  await network();
  const call = await open();
  try {
    await call.connect({ camera: true, simulated: true });
    await call.during(4000);
    const before = (await call.run('life')).opened.length;
    await call.run('devices', 'permission', 'camera', 'denied');
    await call.during(4000);
    // The devices change twice more, and the page is told it is seen: none of it asks again.
    await call.run('devices', 'change');
    await call.during(1500);
    await call.run('devices', 'change');
    await call.during(1500);
    const life = await call.run('life');
    const denied = life.marks.filter(([, what]) => what.startsWith('error media_denied ')).length;
    const asked = life.opened.slice(before).filter(([, kind]) => kind === 'video').length;
    bar('the camera\'s permission is taken away', 'one media_denied, getUserMedia is not called again', { denied, asked, marks: life.marks.map(m => m[1]) }, denied === 1 && asked === 0);
    const at = Date.now();
    await call.run('devices', 'permission', 'camera', 'granted');
    note('given back: a picture at HPD after, ms', await since(call, at, () => call.server.camera.find(p => p[0] > at)?.[0], 8000));
  } finally {
    await call.close();
  }
}

// Row 13.
async function hiddenPage() {
  await network();
  const call = await open();
  try {
    await call.connect({ endpoint: '/video/sharp/offer', camera: true, maintainResolution: true });
    await call.control('camera', 1);
    await call.during(6000);
    const before = await call.report();
    const missing = call.server.status.audio.missingMs, lost = call.server.status.audioLost;
    // Only the server is read while the page is away: reading the page would bring it to the front.
    const server = async () => (await fetch(`${base}/video/status?id=${call.pcId}&camera=1000000000&windows=1000000000`)).json();
    const hiddenAt = Date.now();
    const other = await browser.newPage();
    let at6, at15, writtenAt6, returnedAt;
    try {
      await sleep(Math.max(0, 6000 - (Date.now() - hiddenAt)));
      ({ cameraWritten: writtenAt6, camera: { sent: { frames: at6 } } } = await server());
      await sleep(Math.max(0, 15000 - (Date.now() - hiddenAt)));
      at15 = (await server()).camera.sent.frames;
    } finally {
      // From here on the page may be in front again, and draws the last picture it was sent.
      returnedAt = Date.now();
      await other.close();
    }
    await call.page.front();
    await call.during(4000);
    const visibility = await call.page.evaluate(() => window.__visibility);
    features.hides = visibility.some(([at, state]) => at >= hiddenAt && at < returnedAt && state === 'hidden');
    note('visibility', visibility.map(([at, state]) => [round((at - hiddenAt) / 1000, 1), state]));
    const after = await call.report();
    note('pictures beside a gap ([s after it was hidden, number])', call.shown.video.filter((p, i, all) =>
      (all[i + 1] ?? p)[0] - p[0] > 500 || p[0] - (all[i - 1] ?? p)[0] > 500).map(p => [round((p[0] - hiddenAt) / 1000, 2), p[1]]));
    // By number: a hidden page may hear of a picture seconds after it arrived.
    const shownWhileHidden = call.shown.video.filter(p => p[1] > writtenAt6 && p[0] < returnedAt).length;
    bar('no picture is sent to the hidden page', 'none from 6 s after it was hidden', { sentByHpdFrom6sTo15s: at15 - at6, arrivedAtThePage: shownWhileHidden },
      at15 === at6 && shownWhileHidden === 0);
    const inward = { missingMs: round(call.server.status.audio.missingMs - missing), lostPackets: call.server.status.audioLost - lost };
    bar(`no gap in the voice, ${Name} to HPD`, 'no time without a frame on the call timeline, no packet lost', inward, inward.missingMs === 0 && inward.lostPackets === 0);
    const concealed = inbound(after, 'audio').concealedSamples - inbound(before, 'audio').concealedSamples;
    bar(`no gap in the voice, HPD to ${Name}`, 'concealedSamples 0', { concealedSamples: concealed }, concealed === 0);
    const first = call.shown.video.find(p => p[0] >= returnedAt);
    bar('a picture when the page is seen again', 'within 1 s', { ms: first ? round(first[0] - returnedAt, 0) : null }, !!first && first[0] - returnedAt <= 1000);
  } finally {
    await call.close();
  }
}

/** One cut of rows 14 to 16; the bars carry its name, and a failure in it does not take the others with it. */
async function outageCase(seconds, signaling, said) {
  const label = `${signaling ? 'media and signaling' : 'media only'}, ${said ? 'with' : 'without'} the online event`;
  try {
    await outage(seconds, signaling, said, label);
  } catch (error) {
    bar(`${label}: ran`, 'no error', { error: String(error.message ?? error).slice(0, 400) }, false);
  }
}

/** The network cut, or mended. */
const cut = (media, signaling) => post(`/net/cut?media=${media}&signaling=${signaling}`);

/**
 * Rows 14 to 16: a call through the relay, whose network is cut for `seconds`, its media and with `signaling` its signaling
 * too; with `said` the page hears the browser's offline and online events. Then what arrives again, and when, and on which call.
 */
async function outage(seconds, signaling, said, label) {
  await network();
  await cut(false, false);
  const call = await open();
  try {
    await call.connect({ endpoint: '/shaped/video/sharp/offer', camera: true, maintainResolution: true });
    await call.control('camera', 1);
    await call.during(8000);
    // The camera's bits a second, each way, as the page counts them: what it sends, and what it receives of HPD's.
    const bytes = async () => {
      const report = await call.report();
      return { at: Date.now(), up: outbound(report, 'video').bytesSent ?? 0, down: inbound(report, 'video').bytesReceived ?? 0 };
    };
    const rate = (from, to, way) => round((to[way] - from[way]) * 8 / (to.at - from.at), 0);
    const first = await bytes();
    const before = [];
    for (let i = 0, last = first; i < 5; i++) {
      await call.during(1000);
      const now = await bytes();
      before.push([rate(last, now, 'up'), rate(last, now, 'down')]);
      last = now;
    }
    const second = await bytes();
    // What the page's camera is sent as, and what holds it back.
    const sent = async () => {
      const o = outbound(await call.report(), 'video');
      return { width: o.frameWidth, height: o.frameHeight, fps: o.framesPerSecond, targetKbps: round((o.targetBitrate ?? 0) / 1000, 0), limitedBy: o.qualityLimitationReason, resolutionChanges: o.qualityLimitationResolutionChanges, active: o.active };
    };
    const sentBefore = await sent();
    const baseline = { upKbps: rate(first, second, 'up'), downKbps: rate(first, second, 'down') };
    // The harness's call under this page's id.
    const statusOf = async (camera, windows) => (await fetch(`${base}/video/status?id=${call.pcId}&camera=${camera}&windows=${windows}`)).json().catch(() => null);
    const firstBorn = (await statusOf(1e9, 1e9)).born;

    await cut(true, signaling);
    if (said) await call.run('network', false);
    await sleep(seconds * 1000);
    await cut(false, false);
    const mendedAt = Date.now();
    if (said) await call.run('network', true);

    const limit = said ? 5000 : 10000;
    // What each of the four has received since the mend: the first picture and the first window with its tone, at each end.
    const arrived = { [`${Name} to HPD picture`]: null, [`${Name} to HPD voice`]: null, [`HPD to ${Name} picture`]: null, [`HPD to ${Name} voice`]: null };
    // A call that starts over has an id of its own, and the harness a new probe for it, which is read from its beginning.
    let shownFrom = { video: 0, windows: 0 }, server = { camera: 0, windows: 0 }, born = firstBorn;
    for (; Date.now() - mendedAt < 30000 && Object.values(arrived).includes(null); await sleep(150)) {
      const shown = await call.run('status', shownFrom.video, 0, shownFrom.windows);
      shownFrom = { video: shownFrom.video + shown.pictures.video.length, windows: shownFrom.windows + shown.windows.length };
      arrived[`HPD to ${Name} picture`] ??= shown.pictures.video.find(p => p[0] > mendedAt)?.[0] ?? null;
      arrived[`HPD to ${Name} voice`] ??= shown.windows.find(w => w[0] > mendedAt + 200 && w[2] > 1000)?.[0] ?? null;
      call.pcId = (await call.run('life')).pcId;
      const status = await statusOf(server.camera, server.windows);
      if (!status?.camera) continue;
      if (status.born !== born) {
        born = status.born;
        server = { camera: 0, windows: 0 };
        continue;
      }
      // HPD writes its camera on a new call once it is there.
      if (status.state === 'Connected' && status.cameraWritten === 0) await post(`/video/control?id=${call.pcId}&command=camera&value=1`);
      server = { camera: server.camera + status.camera.pictures.length, windows: server.windows + status.audio.windows.length };
      arrived[`${Name} to HPD picture`] ??= status.camera.pictures.find(p => p[0] > mendedAt)?.[0] ?? null;
      arrived[`${Name} to HPD voice`] ??= status.audio.windows.find(w => w[0] > mendedAt + 200 && w[2] > 1000)?.[0] ?? null;
    }
    const each = Object.fromEntries(Object.entries(arrived).map(([what, at]) => [what, at === null ? null : round(at - mendedAt, 0)]));
    const backMs = Object.values(each).includes(null) ? null : Math.max(...Object.values(each));
    const life = await call.run('life');
    const restarted = life.marks.filter(([, what]) => what === 'restarted').length;
    const last = await statusOf(1e9, 1e9);
    const sameCall = last.born === firstBorn;
    const measured = { backMs, each, sameCall, restartedEvents: restarted, page: life.state, callAtHpd: last.state, failureAtHpd: last.failure };
    const times = `within ${limit / 1000} s of the mend`;
    if (seconds < 60) {
      bar(`${label}: the same call goes on, media both ways`, times, measured, backMs !== null && backMs <= limit && sameCall && restarted === 0);
      // Looked for from when the media is back, each second.
      let previous = await bytes(), best = { upKbps: 0, downKbps: 0 }, atMs = { up: null, down: null };
      const after = [];
      for (const from = Date.now(); backMs !== null && Date.now() - from < 10000 && (atMs.up === null || atMs.down === null);) {
        await sleep(1000);
        const now = await bytes();
        after.push([rate(previous, now, 'up'), rate(previous, now, 'down')]);
        for (const way of ['up', 'down']) {
          const kbps = rate(previous, now, way);
          best[`${way}Kbps`] = Math.max(best[`${way}Kbps`], kbps);
          if (atMs[way] === null && kbps >= 0.9 * baseline[`${way}Kbps`]) atMs[way] = now.at - from;
        }
        previous = now;
      }
      bar(`${label}: the camera is at its bitrate again, both ways`, '90 % of what it was, within 10 s more', { baseline, best, afterMs: atMs },
        atMs.up !== null && atMs.down !== null);
      note(`${label}: kbit/s up and down, each second`, { before, after });
      note(`${label}: the camera as sent`, { before: sentBefore, after: await sent() });
    } else {
      bar(`${label}: a new call, media both ways, and the page is told`, times, measured, backMs !== null && backMs <= limit && !sameCall && restarted === 1);
    }
    note(`${label}: the page's life`, life.marks.map(([at, what]) => [round((at - mendedAt) / 1000, 1), what]));
  } finally {
    await cut(false, false);
    await call.close();
  }
}

// ---- the sound of a shared screen (V-S8 design 7, rows 1 to 3) ----

/**
 * The two tones of a shared screen's sound, left on 700 or 800 Hz and right on 1100 or 1300, in the windows of one end: the
 * median of each side's SNR against its own tone, and of how far its own tone lies above the other side's. The window's
 * layout is the same at both ends: [arrival, SNR, own, other] of the left, and [SNR, own, other] of the right.
 */
function sidesOf(windows, from = 0, to = Infinity) {
  const present = windows.filter(w => w[0] >= from && w[0] < to && w[2] > 1000 && w[5] > 1000);
  const apart = (own, other) => 20 * Math.log10(own / Math.max(1, other));
  const of = value => present.length === 0 ? null : round(median(present.map(value)), 1);
  return { windows: present.length, leftSnrDb: of(w => w[1]), rightSnrDb: of(w => w[4]),
    leftOverRightDb: of(w => apart(w[2], w[3])), rightOverLeftDb: of(w => apart(w[5], w[6])) };
}
function sidesBars(what, measured) {
  bar(`${what}: each side's tone`, 'median SNR >= 25 dB, left and right', measured, measured.windows > 40 && measured.leftSnrDb >= 25 && measured.rightSnrDb >= 25);
  bar(`${what}: left and right apart`, 'each side\'s tone at least 25 dB above the other\'s', measured,
    measured.windows > 40 && measured.leftOverRightDb >= 25 && measured.rightOverLeftDb >= 25);
}
/** The first picture of each flash against the beep nearest to it: `offset` of the two. */
function offsetsOf(pictures, beeps, pictureAt, offset) {
  return pictures.filter((p, i) => p[5] === 1 && pictures[i - 1]?.[5] === 0 && p[pictureAt] !== null).map(p => {
    const nearest = beeps.reduce((best, b) => best === null || Math.abs(p[pictureAt] - b) < Math.abs(p[pictureAt] - best) ? b : best, null);
    return nearest !== null && Math.abs(p[pictureAt] - nearest) < 500 ? offset(p[pictureAt], nearest) : null;
  }).filter(value => value !== null);
}
function syncBar(what, values) {
  const result = { samples: values.length, medianMs: round(median(values), 0), medianAbsoluteMs: round(median(values.map(Math.abs)), 0),
    minMs: values.length ? round(Math.min(...values), 0) : null, maxMs: values.length ? round(Math.max(...values), 0) : null };
  bar(`${what}: sound and picture in step`, 'median offset <= 80 ms', result, values.length >= 8 && result.medianAbsoluteMs <= 80);
}
const statusOfCall = call => ({ missingMs: call.server.status.audio.missingMs, lost: call.server.status.audioLost });

/** What HPD hears of a shared screen that the page already sends: its sound on call.ScreenAudio, and none of it in the voice. */
async function heardByHpd(call, what, microphone) {
  await call.during(3000);
  const from = Date.now();
  const before = statusOfCall(call);
  await call.during(12000);
  const heard = sidesOf(call.server.sides, from);
  sidesBars(`${what}, ${Name} to HPD`, heard);
  note(`${what}: call.ScreenAudio`, { channels: call.server.status.screenAudio.channels, state: call.server.status.screenAudio.state });
  syncBar(`${what}, ${Name} to HPD (CaptureTime of flash and beep)`, offsetsOf(call.server.screen.filter(p => p[0] >= from), call.server.sideBeeps.map(b => b[0]), 4, (p, b) => p - b));
  // The voice, measured apart from it: the tones of the screen are not in it, and it is as clean as ever.
  const windows = call.server.windows.filter(w => w[0] >= from);
  const loudest = Math.max(0, ...windows.map(w => w[5]));
  if (microphone) {
    const voice = serverSnr(call, from);
    const measured = { ...voice, loudestScreenToneInTheVoice: loudest, missingMs: round(call.server.status.audio.missingMs - before.missingMs),
      lostPackets: call.server.status.audioLost - before.lost };
    bar(`${what}: the voice on call.Audio stays the voice`, 'SNR >= 30 dB, no tone of the screen above 100 of 32768, no gap', measured,
      voice.medianDb >= 30 && voice.withTone > 40 && loudest < 100 && measured.missingMs === 0 && measured.lostPackets === 0);
  } else {
    const measured = { voiceWindows: windows.length, voiceFrames: call.server.status.audio.frames, loudestScreenToneInTheVoice: loudest };
    bar(`${what}: nothing of it on call.Audio`, 'no tone of the screen above 100 of 32768', measured, loudest < 100);
  }
}

async function screenSoundIn() {
  await network();
  for (const microphone of ['tone', false]) {
    const what = microphone ? 'with a microphone' : 'without a microphone';
    const call = await open();
    try {
      await call.connect({ endpoint: '/video/sharp/offer', microphone, maintainResolution: true });
      await call.run('shareSound');
      await heardByHpd(call, what, microphone);
      note(`${what}: audio sections of the answer`, sectionsOf(await call.run('sdp'), 'audio'));
    } finally {
      await call.close();
    }
  }
}

async function screenSoundOut() {
  await network();
  for (const microphone of ['tone', false]) {
    const what = microphone ? 'with a microphone' : 'without a microphone';
    const call = await open();
    try {
      await call.connect({ endpoint: '/video/sharp/offer', microphone, maintainResolution: true });
      await call.during(2000);
      await call.control('screenPlay', 24);
      await call.during(4000);
      const from = Date.now();
      const concealed = inbound(await call.report(), 'audio').concealedSamples;
      await call.during(14000);
      sidesBars(`${what}, HPD to ${Name}`, sidesOf(call.shown.sides, from));
      syncBar(`${what}, HPD to ${Name} (as both leave the page's tracks)`,
        offsetsOf(call.shown.screen.filter(p => p[0] >= from), call.shown.screenBeeps, 0, (p, b) => b - p));
      const voice = pageSnr(call, from);
      const loudest = Math.max(0, ...call.shown.windows.filter(w => w[0] >= from).map(w => w[4]));
      // Counted on the first audio section, which is the voice's.
      const after = inbound(await call.report(), 'audio').concealedSamples;
      bar(`${what}, HPD to ${Name}: the voice stays the voice`, 'SNR >= 30 dB, no tone of the screen above 100 of 32768',
        { ...voice, loudestScreenToneInTheVoice: loudest }, voice.medianDb >= 30 && voice.withTone > 40 && loudest < 100);
      bar(`no gap in the voice, HPD to ${Name}, beside the screen's sound, ${what}`, 'concealedSamples 0', { concealedSamples: after - concealed }, after === concealed);
    } finally {
      await call.close();
    }
  }
}

/** Waits for both of the screen's tracks to have ended at HPD and at the page, and says how long it took from `at`. */
async function shareEnded(call, at) {
  const took = { hpd: null, page: null };
  while (Date.now() - at < 5000 && (took.hpd === null || took.page === null)) {
    await call.collect();
    const status = call.server.status;
    if (took.hpd === null && status.screenAudio.state.canReceive === false && status.screen.state.canReceive === false) took.hpd = Date.now() - at;
    const shared = await call.run('shared');
    if (took.page === null && !shared.screen && shared.sending.filter(kind => kind === 'video').length === 0) took.page = Date.now() - at;
    await sleep(50);
  }
  return took;
}

/** The voice goes on through the end of a share: what the page sends and what it gets. */
async function endsBoth(call, what, end) {
  await call.during(2000);
  const before = statusOfCall(call);
  const frames = call.server.status.audio.frames;
  const concealed = inbound(await call.report(), 'audio').concealedSamples;
  const at = Date.now();
  await end();
  const took = await shareEnded(call, at);
  await call.during(3000);
  bar(`${what}: the screen and its sound end`, 'both within 1000 ms, at HPD and at the page', { ms: took, sending: (await call.run('shared')).sending },
    took.hpd !== null && took.hpd <= 1000 && took.page !== null && took.page <= 1000);
  const voice = { framesSince: call.server.status.audio.frames - frames, missingMs: round(call.server.status.audio.missingMs - before.missingMs),
    lostPackets: call.server.status.audioLost - before.lost };
  // Read every 20 ms: the three seconds after the end are 150 frames and more.
  bar(`${what}: the voice goes on, ${Name} to HPD`, 'its frames go on, no time without one, no packet lost', voice, voice.framesSince >= 150 && voice.missingMs === 0 && voice.lostPackets === 0);
  const after = inbound(await call.report(), 'audio').concealedSamples;
  bar(`no gap in the voice, HPD to ${Name}, when ${what}`, 'concealedSamples 0', { concealedSamples: after - concealed }, after === concealed);
}

async function shareEnds() {
  await network();
  const call = await open();
  try {
    await call.connect({ endpoint: '/video/sharp/offer', maintainResolution: true });
    await call.run('shareSound');
    await endsBoth(call, 'the page stops the share', () => call.run('stopShare'));
  } finally {
    await call.close();
  }
}

/** A real tab with sound through getDisplayMedia, where the browser can be made to share one under WebDriver. */
async function sharedTab() {
  await network();
  // A browser of its own for Chrome: the flag that grants the camera without asking also shares a made-up screen in place of
  // any tab, and --mute-audio is left out so that the tab has sound to share. What it shares is named instead.
  const shared = browser;
  if (name === 'chrome') {
    browser = await launch(name, { ...launchOptions, args: ['--auto-select-tab-capture-source-by-title=hpd-shared-tab'],
      without: ['--use-fake-ui-for-media-stream', '--mute-audio'] });
  }
  let tab = null;
  let call = null;
  try {
    tab = await openPage('/video/shared-tab');
    call = await open();
    await call.connect({ endpoint: '/video/sharp/offer', tab: true });
    await call.page.click('#share');
    let shared = await call.run('shared');
    for (const end = Date.now() + 10000; Date.now() < end && !(shared.screen && shared.sending.length > 2); await sleep(200)) shared = await call.run('shared');
    // The microphone's track and the screen's: the third is the screen's sound.
    const both = shared.screen && shared.sending.filter(kind => kind === 'audio').length === 2;
    // Chrome has it: finding none there is a miss.
    features.tabSound = both || name === 'chrome';
    bar('a shared tab gives its picture and its sound', 'getDisplayMedia gives both, and both are sent', { ...shared, events: (await call.run('status')).events }, both);
    if (!both) return;
    await heardByHpd(call, 'a shared tab', 'tone');
    await endsBoth(call, 'a shared tab is closed', async () => {
      await tab.close();
      tab = null;
    });
  } finally {
    await call?.close();
    await tab?.close();
    if (browser !== shared) {
      await browser.quit().catch(() => {});
      browser = shared;
    }
  }
}

const all = [
  ['1', 'clean', clean], ['2', '5 % random loss', randomLoss], ['3', '100 ms and 500 kbit/s', narrowPath], ['4', 'camera off and on', offAndOn],
  ['5', 'camera and screen', cameraAndScreen], ['6', 'ICE restart', iceRestart], ['7', 'lip sync', async () => { await lipSync(); await avatar(); }], ['8', 'a server without video', serverWithoutVideo],
  ['9', 'video only, then the microphone', videoOnly],
  ['10', 'receive requests', async () => { await nobodyReads(); await receiveLater(); await endedPictureAndPeerRequest(); }],
  ['own', 'the browser\'s own camera and microphone', ownDevices], ['11', 'a device ends', lostDevices],
  ['12', 'a permission is taken away', permissionTaken], ['13', 'the page is hidden', hiddenPage],
  ['s1', 'the screen\'s sound to HPD', screenSoundIn], ['s2', 'the screen\'s sound from HPD', screenSoundOut],
  ['s3', 'a share ends', shareEnds], ['s4', 'a real tab with sound', sharedTab],
  ['14', '25 s without a network', async () => {
    for (const [signaling, said] of [[false, true], [false, false], [true, true], [true, false]]) await outageCase(25, signaling, said);
  }],
  // Past the 30 s a connection lives without an answer: the call waits for its page (V-S9 design 3.1), for 60 s.
  ['16', '45 s without a network', async () => {
    for (const said of [true, false]) await outageCase(45, true, said);
  }],
  ['15', '75 s without a network', async () => {
    for (const said of [true, false]) await outageCase(75, true, said);
  }],
  // Past the two minutes for which the page tries by itself: the browser's online event starts it anew.
  ['17', '3 minutes without a network', () => outageCase(180, true, true)],
  ...bridgePaths({ Name, WIDTH, HEIGHT, network, open, base: () => base, browser: () => browser })];

const started = Date.now();
let version = null;
let fatal = null;
let harness = null;
const run = async (id, title, path) => {
  if (only && !only.includes(id) || without.includes(id)) return;
  const before = new Set(shotsIn(outDir));
  await runPath(id, title, path);
  // The pictures of its pages are kept when it missed something.
  if (!currentPath()?.bars.some(b => !b.pass)) for (const file of shotsIn(outDir).filter(f => !before.has(f))) rmSync(join(outDir, file));
};
try {
  await run('shaper', 'the relay, without WebRTC', async () => {
    const test = await new Promise(done => execFile('dotnet', [harnessDll, '--shaper-test'], { cwd: dirname(harnessDll), timeout: 90000 }, (error, stdout, stderr) => done({ error, stdout, stderr })));
    if (!test.stdout.trim()) throw new Error(`the shaper test wrote nothing (${test.error?.message ?? 'exit 0'}): ${test.stderr.slice(-300)}`);
    const report = JSON.parse(test.stdout.trim().split('\n').at(-1));
    for (const check of report.checks) bar(check.name, 'rate 500 +/- 10 kbit/s; delay as stated +/- 5 ms (30 ms with a full queue); loss 5 +/- 0.5 %', check.measured, check.pass);
  });
  // --send-queue <ms> tries another MaxSendQueue than the default (bridge paths, M6).
  const sendQueue = option('send-queue', undefined, undefined);
  harness = await startHarness(['--size', size, ...(sendQueue ? ['--send-queue', sendQueue] : [])]);
  base = harness.base;
  browser = await launch(name, launchOptions);
  version = browser.version;
  console.log(`      ${version}, pictures of ${size}`);
  const probe = await openPage('/video');
  await probe.click('#go');
  Object.assign(features, await probe.evaluate(() => window.harness.features()));
  await probe.close();
  console.log(`      features: ${JSON.stringify(features)}`);
  // Chrome has all of it: a probe that finds less there is at fault, and would leave bars out unseen.
  if (name === 'chrome' && !['trackProcessor', 'freezeCount', 'totalFreezesDuration', 'estimatedPlayoutTimestamp', 'concealedSamples'].every(f => features[f])) {
    throw new Error(`Chrome reports less than the paths need: ${JSON.stringify(features)}`);
  }
  for (const [id, title, path] of all) await run(id, title, path);
} catch (error) {
  fatal = String(error.message ?? error);
  console.log('ERROR ' + (error?.stack ?? error));
} finally {
  await browser?.quit().catch(() => {});
}

const code = summarise(`browser-video-${name}`, `Browser video acceptance, ${Name}`, { browser: version, started, fatal,
  extra: { size, features, driver: fatal ? driverLog.slice(-30) : undefined } });
harness?.stop();
process.exit(code);
