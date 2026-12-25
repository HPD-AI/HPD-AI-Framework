#!/usr/bin/env node
// Video between HPD and a browser: starts the BrowserHarness, loads /video (the built TypeScript client) in Chromium, runs
// the scenarios below against /video/offer, and writes what both ends measured to chrome-video.json in the output directory.
// It reports numbers and judges only that media arrived where it should, on the right member; it exits 1 when that fails.
//
//   node chrome-video.mjs [--channel chrome] [--libopus PATH] [--out DIR] [--address 127.0.0.1] [--seconds 10]
//
// Environment: HPD_LIBOPUS_PATH, CHROME_CHANNEL, PLAYWRIGHT_DIR, HARNESS_DLL, INTEROP_OUT, as chrome-interop.mjs reads them.
// The harness must be built with libvpx staged (HPD-Video.Codecs.Vpx.Native) and the client built (dist/).

import { spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import { createServer } from 'node:net';
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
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
const address = option('address', undefined, '127.0.0.1');
const seconds = Number(option('seconds', undefined, '10'));
const harnessDll = option('harness-dll', 'HARNESS_DLL', join(here, '..', 'bin', 'Release', 'net10.0', 'HPD.Media.WebRTC.BrowserHarness.dll'));

function loadPlaywright() {
  for (const root of [process.env.PLAYWRIGHT_DIR, process.cwd(), here].filter(Boolean)) {
    try { return createRequire(join(resolve(root), 'noop.js'))('playwright'); } catch { /* try the next root */ }
  }
  return createRequire(import.meta.url)('playwright');
}

const sleep = ms => new Promise(r => setTimeout(r, ms));
const freePort = () => new Promise((res, rej) => {
  const s = createServer();
  s.once('error', rej);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => res(port)); });
});

let harness = null;
const harnessLog = [];
async function startHarness(port) {
  if (!existsSync(harnessDll)) throw new Error(`harness not built: ${harnessDll}`);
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

const results = {};
const failures = [];
const expect = (scenario, what, ok) => { if (!ok) failures.push(`${scenario}: ${what}`); };

mkdirSync(outDir, { recursive: true });
const port = await freePort();
const base = `http://localhost:${port}`;
let browser;
try {
  await startHarness(port);
  const { chromium } = loadPlaywright();
  browser = await chromium.launch({
    channel, args: ['--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream', '--autoplay-policy=no-user-gesture-required'],
  });
  results.browser = browser.version();

  const server = async pcId => (await fetch(`${base}/video/status?id=${pcId}`)).json();
  async function open() {
    const context = await browser.newContext();
    await context.grantPermissions(['microphone'], { origin: base });
    const page = await context.newPage();
    const console_ = [];
    page.on('console', m => console_.push(m.text()));
    page.on('pageerror', e => console_.push('pageerror ' + e.message));
    await page.goto(`${base}/video`);
    await page.waitForFunction(() => window.ready);
    return {
      page, console: console_,
      run: (name, ...args) => page.evaluate(([n, a]) => window.harness[n](...a), [name, args]),
      close: async () => { await page.evaluate(() => window.harness.close()).catch(() => {}); await context.close(); },
    };
  }
  async function until(what, check, ms = 15000) {
    const end = Date.now() + ms;
    for (;;) {
      const value = await check();
      if (value) return value;
      if (Date.now() > end) return null;
      await sleep(100);
    }
  }
  const snapshot = async (p, pcId) => ({ server: await server(pcId), page: await p.run('report'), shown: await p.run('shown') });
  const inbound = (report, kind, mid) => report.rows.find(r => r.type === 'inbound-rtp' && r.kind === kind && (mid === undefined || r.mid === mid));
  const outbound = (report, kind, mid) => report.rows.find(r => r.type === 'outbound-rtp' && r.kind === kind && (mid === undefined || r.mid === mid));

  // 1 and 5: the camera both ways beside the voice, and lip sync.
  async function cameraBothWays() {
    const p = await open();
    try {
      const started = Date.now();
      const connected = await p.run('connect', { camera: true });
      // Lip sync out: when the browser first states what it plays of each stream, and how far apart.
      const playout = [];
      const appeared = {};
      while (Date.now() - started < seconds * 1000) {
        const report = await p.run('report');
        const audio = inbound(report, 'audio'), video = inbound(report, 'video', '1');
        const at = Date.now() - started;
        if (audio?.estimatedPlayoutTimestamp !== undefined) appeared.audioMs ??= at;
        if (video?.estimatedPlayoutTimestamp !== undefined) appeared.videoMs ??= at;
        if (audio?.estimatedPlayoutTimestamp !== undefined && video?.estimatedPlayoutTimestamp !== undefined) {
          playout.push(Math.round(audio.estimatedPlayoutTimestamp - video.estimatedPlayoutTimestamp));
        }
        await sleep(250);
      }
      const first = await snapshot(p, connected.pcId);
      await sleep(5000);
      const later = await snapshot(p, connected.pcId);
      const sorted = [...playout].sort((a, b) => a - b);
      results.camera = {
        connected, seconds: (Date.now() - started) / 1000,
        sdp: await p.run('sdp'),
        frameRates: {
          serverReceived: (later.server.camera.frames - first.server.camera.frames) / 5,
          serverWrote: (later.server.cameraWritten - first.server.cameraWritten) / 5,
          pageShown: (later.shown.video.frames - first.shown.video.frames) / 5,
          pageDecoded: (inbound(later.page, 'video', '1').framesDecoded - inbound(first.page, 'video', '1').framesDecoded) / 5,
          pageEncoded: (outbound(later.page, 'video', '1').framesEncoded - outbound(first.page, 'video', '1').framesEncoded) / 5,
        },
        ...later,
        lipSyncOut: { ...appeared, samples: playout.length, medianAudioMinusVideoMs: sorted[sorted.length >> 1], minMs: sorted[0], maxMs: sorted.at(-1) },
        lipSyncIn: { audio: later.server.audio.capture, video: later.server.camera.capture },
        events: await p.page.evaluate(() => window.harness.events),
        console: p.console,
      };
      expect('camera', 'server received the page camera', later.server.camera.distinct > 30 && later.server.camera.wrongSource === 0);
      // Loopback has room for far more: an estimate that stays at its start (300 kbit/s) means the page's feedback is not read.
      expect('camera', 'the estimate found the path', later.server.bandwidth.targetBitrate > 1_000_000);
      expect('camera', 'page showed the server camera', (later.shown.video.sources[3] ?? 0) > 30 && Object.keys(later.shown.video.sources).length === 1);
      expect('camera', 'page showed the server screen', (later.shown.screen.sources[4] ?? 0) > 30 && Object.keys(later.shown.screen.sources).length === 1);

      // 2: off, on again, then the screen beside it.
      await p.run('cameraOff');
      await sleep(3000);
      const off = await snapshot(p, connected.pcId);
      await sleep(1000);
      const stillOff = await snapshot(p, connected.pcId);
      await p.run('cameraOn');
      const resumed = await until('camera again', async () => (await server(connected.pcId)).camera.frames > stillOff.server.camera.frames + 30);
      const on = await snapshot(p, connected.pcId);
      await p.run('shareScreen');
      const shared = await until('screen', async () => (await server(connected.pcId)).screen.frames > 30);
      await sleep(3000);
      const both = await snapshot(p, connected.pcId);
      results.offOn = { off, stillOff, on, sdp: await p.run('sdp') };
      results.screen = { both, console: p.console, events: await p.page.evaluate(() => window.harness.events) };
      expect('off', 'nothing arrives while the camera is off', stillOff.server.camera.frames === off.server.camera.frames);
      expect('off', 'the camera comes back', !!resumed);
      expect('screen', 'the screen is on call.Screen and the camera on call.Video', !!shared && both.server.screen.wrongSource === 0 &&
        both.server.camera.wrongSource === 0 && both.server.camera.frames > on.server.camera.frames + 30);
    } finally {
      await p.close();
    }
  }

  // 3: receiveVideo against a server without video.
  async function serverWithoutVideo() {
    const p = await open();
    try {
      const connected = await p.run('connect', { endpoint: '/offer', camera: true });
      await sleep(5000);
      const report = await p.run('report');
      const status = await (await fetch(`${base}/status`)).json();
      results.withoutVideo = { connected, sdp: await p.run('sdp'), page: report, serverStatus: status,
        events: await p.page.evaluate(() => window.harness.events), console: p.console };
      expect('without video', 'video refused and audio flows', connected.videoRefused && !connected.audioRefused && inbound(report, 'audio')?.packetsReceived > 100);
    } finally {
      await p.close();
    }
  }

  // 4: video only, then the microphone.
  async function videoOnly() {
    const p = await open();
    try {
      const connected = await p.run('connect', { camera: true, microphone: false, receiveAudio: false });
      await sleep(5000);
      const before = await snapshot(p, connected.pcId);
      const sdpBefore = await p.run('sdp');
      await p.run('microphoneOn');
      const heard = await until('voice', async () => (await server(connected.pcId)).audio.frames > 100);
      await sleep(2000);
      const after = await snapshot(p, connected.pcId);
      results.videoOnly = { connected, before, sdpBefore, after, sdpAfter: await p.run('sdp'),
        events: await p.page.evaluate(() => window.harness.events), console: p.console };
      expect('video only', 'video both ways without audio', before.server.camera.frames > 30 && (before.shown.video.sources[3] ?? 0) > 30);
      expect('video only', 'the voice arrives once the microphone is on', !!heard);
    } finally {
      await p.close();
    }
  }

  // 6: an ICE restart that also changes the camera, off and then on.
  async function restart() {
    const p = await open();
    try {
      const connected = await p.run('connect', { camera: true });
      await sleep(4000);
      const steps = { before: await snapshot(p, connected.pcId) };
      for (const [name, on] of [['restartOff', false], ['restartOn', true]]) {
        const restarted = await p.run('restartWithCamera', on);
        expect(name, 'ICE restarted', restarted);
        await sleep(4000);
        const first = await snapshot(p, connected.pcId);
        await sleep(2000);
        steps[name] = { restarted, first, later: await snapshot(p, connected.pcId) };
        const s = steps[name];
        expect(name, 'the server voice and camera still arrive at the page',
          inbound(s.later.page, 'audio').packetsReceived > inbound(s.first.page, 'audio').packetsReceived &&
          s.later.shown.video.frames > s.first.shown.video.frames + 20);
        expect(name, 'the page camera is as asked', (s.later.server.camera.frames > s.first.server.camera.frames + 20) === on);
        expect(name, 'the page voice still arrives', s.later.server.audio.frames > s.first.server.audio.frames + 20);
      }
      results.restart = { ...steps, events: await p.page.evaluate(() => window.harness.events), console: p.console };
    } finally {
      await p.close();
    }
  }

  for (const [name, scenario] of [['camera', cameraBothWays], ['withoutVideo', serverWithoutVideo], ['videoOnly', videoOnly], ['restart', restart]]) {
    try {
      await scenario();
    } catch (error) {
      failures.push(`${name}: ${error.message}`);
    }
  }
} catch (error) {
  failures.push(String(error.message ?? error));
} finally {
  await browser?.close();
  harness?.kill('SIGTERM');
}

results.failures = failures;
writeFileSync(join(outDir, 'chrome-video.json'), JSON.stringify(results, null, 1));
console.log(failures.length === 0 ? `ok; numbers in ${join(outDir, 'chrome-video.json')}` : `failed:\n${failures.join('\n')}`);
process.exit(failures.length === 0 ? 0 : 1);
