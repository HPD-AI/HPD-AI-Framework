#!/usr/bin/env node
// HPD in a LiveKit room with Chrome and LiveKit's own client, the livekit-client package (V-S6 design 9: rows 1, 3, 6 and 7, video
// both ways, and a client as applications set it up). Starts a LiveKit server and the BrowserHarness, which joins a room as the
// agent; the page /livekit is the participant. Every number, passed or not, goes to livekit-chrome.json and livekit-chrome.md in
// the output directory; exits 1 when a bar is missed. See README.md beside this file.
//
//   npm ci && node livekit-chrome.mjs [--channel chrome] [--livekit-server PATH] [--paths 1,3,6,both,adaptive,7] [--out DIR]
//
// Without --livekit-server (or LIVEKIT_SERVER) the server is livekit/livekit-server:v1.14.1 in Docker on the host's network.

import { execFileSync, spawn } from 'node:child_process';
import { createHmac } from 'node:crypto';
import { createSocket } from 'node:dgram';
import { createWriteStream, existsSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { address, bar, freePort, here, loadPlaywright, longestGap, note, option, outDir, pageStalls, post, psnrOf, round, runPath,
  sleep, startHarness, summarise, timeUntil, watchStalls } from './common.mjs';

const channel = option('channel', 'CHROME_CHANNEL', undefined);
const only = option('paths', undefined, undefined)?.split(',');
const serverBinary = option('livekit-server', 'LIVEKIT_SERVER', undefined);
const client = join(here, 'node_modules', 'livekit-client', 'dist');
const IMAGE = 'livekit/livekit-server:v1.14.1';
const SIZES = { LOW: 320, MEDIUM: 640, HIGH: 1280 };

let browser, harness, url;

// ---- the server ----

// The STUN server the LiveKit server hands to its clients, so that none outside is asked and no client waits for one: it answers
// a binding request with the address it came from (RFC 8489, XOR-MAPPED-ADDRESS).
async function startStun() {
  const socket = createSocket('udp4');
  socket.on('message', (request, from) => {
    if (request.length < 20 || request.readUInt16BE(0) !== 0x0001) return;
    const response = Buffer.alloc(32);
    response.writeUInt16BE(0x0101, 0);
    response.writeUInt16BE(12, 2);
    request.copy(response, 4, 4, 20);
    response.writeUInt16BE(0x0020, 20);
    response.writeUInt16BE(8, 22);
    response.writeUInt16BE(1, 24);
    response.writeUInt16BE(from.port ^ 0x2112, 26);
    from.address.split('.').forEach((part, i) => response[28 + i] = Number(part) ^ [0x21, 0x12, 0xa4, 0x42][i]);
    socket.send(response, from.port, from.address);
  });
  await new Promise(done => socket.bind(0, address, done));
  socket.unref();
  return socket.address().port;
}

async function startServer() {
  const stun = await startStun();
  const [port, udp, tcp] = [await freePort(), await freePort(), await freePort()];
  const config = ['port: ' + port, 'rtc:', '  udp_port: ' + udp, '  tcp_port: ' + tcp, '  use_external_ip: false', '  node_ip: ' + address,
    '  ips:', '    includes:', '      - ' + address + '/32',
    '  stun_servers:', '    - ' + address + ':' + stun].join('\n');
  const flags = ['--dev', '--bind', '127.0.0.1'];
  const container = 'hpd-livekit-chrome-' + process.pid;
  const child = serverBinary
    ? spawn(serverBinary, flags, { env: { ...process.env, LIVEKIT_CONFIG: config }, stdio: ['ignore', 'pipe', 'pipe'] })
    : spawn('docker', ['run', '--rm', '--name', container, '--network', 'host', '-e', 'LIVEKIT_CONFIG=' + config, IMAGE, ...flags], { stdio: ['ignore', 'pipe', 'pipe'] });
  mkdirSync(outDir, { recursive: true });
  const log = createWriteStream(join(outDir, 'livekit-server.log'));
  child.stdout.pipe(log);
  child.stderr.pipe(log, { end: false });
  let failed = null;
  child.on('error', error => failed = error);
  process.on('exit', () => {
    if (!serverBinary) try { execFileSync('docker', ['stop', '-t', '1', container], { stdio: 'ignore' }); } catch { /* gone */ }
    child.kill('SIGKILL');
  });
  // The first run pulls the image.
  const ready = await timeUntil(async () => {
    if (failed || child.exitCode !== null) throw new Error(`the LiveKit server did not start: ${failed?.message ?? 'exit ' + child.exitCode}; see livekit-server.log`);
    return fetch(`http://127.0.0.1:${port}`).then(r => r.ok, () => false);
  }, serverBinary ? 30000 : 600000, 200);
  if (ready.ms === null) throw new Error('the LiveKit server did not answer');
  url = `ws://127.0.0.1:${port}`;
}

// The key and secret of a server started with --dev.
function token(identity, room) {
  const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
  const nbf = Math.floor(Date.now() / 1000) - 10;
  const body = encode({ alg: 'HS256', typ: 'JWT' }) + '.' + encode({ iss: 'devkey', sub: identity, name: identity, nbf, exp: nbf + 3600,
    video: { roomJoin: true, room, canPublish: true, canSubscribe: true, canPublishData: true } });
  return body + '.' + createHmac('sha256', 'secret').update(body).digest('base64url');
}

// ---- a room: the agent in it, and a page ----
async function open(name) {
  const room = `hpd-${name}-${Date.now().toString(36)}`;
  await post(`/livekit/join?room=${room}`);
  const context = await browser.newContext();
  await context.addInitScript(watchStalls);
  const page = await context.newPage();
  const messages = [];
  page.on('console', m => messages.push(m.text()));
  page.on('pageerror', e => messages.push('pageerror ' + e.message));
  await page.goto(`${harness.base}/livekit`);
  await page.waitForFunction(() => window.ready);
  const id = `lk:${room}:page`;
  const session = {
    room, page, id, messages,
    server: { camera: [], screen: [], windows: [], status: null },
    shown: { video: [], screen: [], windows: [], events: [], written: {} },
    run: (method, ...args) => page.evaluate(([n, a]) => window.lk[n](...a), [method, args]),
    join: (identity = 'page', options = {}) => session.run('join', { url, token: token(identity, room), ...options }),
    control: (command, value = 0) => post(`/video/control?id=${id}&command=${command}&value=${value}`),
    agent: async () => (await (await fetch(`${harness.base}/livekit/status?room=${room}`)).json()),
    stats: (i = 0) => session.run('stats', i),
    /** What the agent has of its call with the page, and what the page has of the agent. */
    async collect({ call = true } = {}) {
      const s = session.server;
      if (call) {
        const response = await fetch(`${harness.base}/video/status?id=${id}&camera=${s.camera.length}&screen=${s.screen.length}&windows=${s.windows.length}`);
        if (!response.ok) throw new Error(`status: ${response.status}`);
        s.status = await response.json();
        if (s.status.error) throw new Error(`the harness's call failed: ${s.status.error}`);
        s.camera.push(...s.status.camera.pictures);
        s.screen.push(...s.status.screen.pictures);
        s.windows.push(...s.status.audio.windows);
      }
      const p = session.shown;
      const shown = await session.run('status', p.video.length, p.screen.length, p.windows.length);
      p.video.push(...shown.pictures.video);
      p.screen.push(...shown.pictures.screen);
      p.windows.push(...shown.windows);
      p.events = shown.events;
      p.written = shown.written;
      return session;
    },
    async during(ms, how) {
      const end = Date.now() + ms;
      while (Date.now() < end) {
        await sleep(Math.min(500, Math.max(0, end - Date.now())));
        await session.collect(how);
      }
    },
    /** Waits until `check` of what has been collected says something. */
    until: (check, limitMs, how) => timeUntil(async () => { await session.collect(how); return check(); }, limitMs, 50),
    /** The first picture of this width that arrived at the page after `at`. */
    arrived: (at, width, kind = 'video') => session.shown[kind].find(p => p[0] > at && p[3] === width),
    close: async () => {
      pageStalls(await page.evaluate(() => window.__stalls).catch(() => []));
      await session.run('close').catch(() => {});
      await context.close();
      if (messages.some(m => m.startsWith('pageerror'))) note('page errors', messages.filter(m => m.startsWith('pageerror')).slice(0, 5));
    },
  };
  return session;
}

const width = pictures => pictures.at(-1)?.[3];
const activeSizes = status => status.camera.sizes.filter(s => s.active).length;
const failures = session => session.shown.events.filter(e => ['disconnected', 'error', 'watch', 'subscriptionFailed'].includes(e[1])).map(e => e.slice(1).join(' '));

// ---- the paths ----

// Row 1.
async function bothSee() {
  const session = await open('both-see');
  try {
    await session.join();
    for (const source of ['microphone', 'camera', 'screen']) await session.run('publish', 0, source);
    await session.control('camera', 1);
    // 15 pictures a second, as LiveKit's client sends a screen of this size and as the page does.
    await session.control('screen', 2);
    // Long enough for a size that a busy machine turned off at the start: HPD tries it again after 40 s, and the server watches a size
    // that came back for 10 s before it forwards it.
    const full = await session.until(() => [session.server.camera, session.server.screen, session.shown.video, session.shown.screen].every(p => width(p) === 1280), 90000);
    note('every picture 1280 wide after, ms', full.ms);
    if (full.ms === null) note('widths after 90 s', [session.server.camera, session.server.screen, session.shown.video, session.shown.screen].map(p => width(p) ?? null));
    // The counters and pictures of 15 s, once every picture is there in full.
    await session.during(1000);
    const look = async () => ({ at: Date.now(), page: await session.stats(), hpd: (await session.collect()).server.status });
    const first = await look();
    await session.during(15000);
    const last = await look();
    const seconds = (last.at - first.at) / 1000;
    const sent = (at, source) => at.page.outbound.filter(o => o.source === source).sort((a, b) => b.width - a.width)[0] ?? { framesEncoded: 0 };
    const shown = (at, source) => at.page.inbound.find(i => i.source === source) ?? { framesDecoded: 0, freezeCount: -1 };
    note('the page\'s sizes', last.page.outbound);
    note('HPD\'s screen and camera send pause', { camera: last.hpd.camera.state.sendPause, screen: last.hpd.screen.state.sendPause });
    note('HPD\'s sizes', { camera: last.hpd.camera.sizes.map(s => ({ width: s.width, active: s.active, frames: s.frames, limit: s.qualityLimitation })),
      screen: last.hpd.screen.sizes.map(s => ({ width: s.width, active: s.active, frames: s.frames, limit: s.qualityLimitation })) });
    for (const [what, lkSource, hpd, pageKind] of [['camera', 'camera', 'camera', 'video'], ['screen', 'screen_share', 'screen', 'screen']]) {
      // The size the client was shown at the end: the largest, unless it was turned off (the bar on every picture's size says so).
      const shownSize = Math.max(0, last.hpd[hpd].sizes.findIndex(s => s.width === width(session.shown[pageKind])));
      const out = { width: last.hpd[hpd].sizes[shownSize].width, encoded: last.hpd[hpd].sizes[shownSize].frames - first.hpd[hpd].sizes[shownSize].frames, decoded: shown(last, lkSource).framesDecoded - shown(first, lkSource).framesDecoded };
      const back = { encoded: sent(last, what).framesEncoded - sent(first, what).framesEncoded, decoded: last.hpd[hpd].inbound.frames - first.hpd[hpd].inbound.frames };
      for (const [direction, frames] of [['HPD to the client', out], ['the client to HPD', back]]) {
        bar(`${what}: frames decoded of encoded, ${direction}`, '>= 95 %, and more than 10 a second', { ...frames, seconds: round(seconds), percent: round(100 * frames.decoded / frames.encoded, 2) },
          frames.encoded > 0 && frames.decoded >= 0.95 * frames.encoded && frames.decoded > 10 * seconds);
      }
      const freezes = { count: shown(last, lkSource).freezeCount - shown(first, lkSource).freezeCount, seconds: round(shown(last, lkSource).frozenSeconds - shown(first, lkSource).frozenSeconds, 2) };
      bar(`${what}: no freeze, HPD to the client`, 'freezeCount 0', freezes, freezes.count === 0);
      const within = pictures => pictures.filter(p => p[0] >= first.at && p[0] < last.at);
      // A gap between pictures that were also captured that far apart was in what Chrome sent (as chrome-video.mjs counts it). A
      // room without sync_streams gives the received picture no capture time, so its RTP time (90 kHz) says how far apart.
      const hpdPictures = within(session.server[hpd]);
      const gaps = hpdPictures.slice(1).map((p, i) => [hpdPictures[i], p]).filter(([a, b]) => b[0] - a[0] > 150)
        .map(([a, b]) => ({ arrivalMs: round(b[0] - a[0], 0), captureMs: a[4] === null || b[4] === null ? round(((b[7] - a[7]) >>> 0) / 90, 0) : round(b[4] - a[4], 0) }));
      const count = last.hpd[hpd].inbound.freezeCount - first.hpd[hpd].inbound.freezeCount;
      bar(`${what}: no freeze, the client to HPD`, 'FreezeCount 0, but for gaps Chrome captured', { count, gaps }, count <= gaps.filter(g => g.captureMs > 150).length);
      for (const [direction, pictures] of [['HPD to the client', within(session.shown[pageKind])], ['the client to HPD', hpdPictures]]) {
        const psnr = psnrOf(pictures);
        bar(`${what}: PSNR of every picture, ${direction}`, '>= 30 dB, all 1280x720', psnr, psnr.compared > 100 && psnr.otherSize === 0 && psnr.min >= 30);
      }
    }
    bar('no error', 'the client stayed in the room', { failures: failures(session) }, failures(session).length === 0);
  } finally {
    await session.close();
  }
}

// Row 3.
async function qualities() {
  const session = await open('qualities');
  try {
    await session.join();
    await session.run('publish', 0, 'microphone');
    await session.control('camera', 1);
    const full = await session.until(() => width(session.shown.video) === 1280, 30000);
    bar('the largest size arrives', 'within 30 s', { ms: full.ms }, full.ms !== null);
    await session.during(2000);
    for (const quality of ['LOW', 'MEDIUM', 'HIGH', 'MEDIUM', 'LOW', 'HIGH']) {
      const at = Date.now();
      await session.run('quality', 0, 'camera', quality);
      const size = SIZES[quality], sizes = ['LOW', 'MEDIUM', 'HIGH'].indexOf(quality) + 1;
      const came = await session.until(() => session.arrived(at, size), 15000);
      const sent = await session.until(() => activeSizes(session.server.status) === sizes, 15000);
      const numbers = { arrivedMs: came.value ? round(came.value[0] - at, 0) : null, sizesSentAfterMs: sent.ms === null ? null : Date.now() - at };
      bar(`${quality} asked: ${size} wide arrives, and HPD sends ${sizes} size(s)`, 'arrives within 2 s; larger sizes stop within 10 s', numbers,
        numbers.arrivedMs !== null && numbers.arrivedMs <= 2000 && numbers.sizesSentAfterMs !== null && numbers.sizesSentAfterMs <= 10000);
    }
    const stopping = Date.now();
    await session.run('setSubscribed', 0, 'camera', false);
    const stopped = await session.until(() => activeSizes(session.server.status) === 0 && session.server.status.camera.state.sendPause === 'NotWatched', 15000);
    bar('nobody watches: every size stops', 'within 10 s, SendPause NotWatched', { ms: stopped.ms === null ? null : Date.now() - stopping, sendPause: session.server.status.camera.state.sendPause },
      stopped.ms !== null && Date.now() - stopping <= 10000);
    await session.during(2000);
    const again = Date.now();
    await session.run('setSubscribed', 0, 'camera', true);
    const back = await session.until(() => session.shown.video.find(p => p[0] > again), 10000);
    bar('watched again: a picture', 'within 2 s', { ms: back.value ? round(back.value[0] - again, 0) : null }, back.value && back.value[0] - again <= 2000);
    bar('no error', 'the client stayed in the room', { failures: failures(session) }, failures(session).length === 0);
  } finally {
    await session.close();
  }
}

// Row 6.
async function broadcast() {
  const session = await open('broadcast');
  try {
    const before = (await session.agent()).encoders;
    await post(`/livekit/broadcast?room=${session.room}`);
    await post('/livekit/broadcast/camera?value=1');
    const asked = ['LOW', 'MEDIUM', 'HIGH', 'LOW', 'MEDIUM'];
    for (let i = 0; i < 5; i++) {
      await session.join(`viewer-${i}`, { autoSubscribe: false, watch: false });
      let publications = [];
      const found = await timeUntil(async () => {
        publications = await session.run('publications', i);
        return ['camera', 'microphone'].every(source => publications.some(p => p.name === 'hpd-broadcast' && p.source === source));
      }, 10000);
      if (i === 0) note('the agent\'s tracks as the client lists them', publications.map(p => `${p.source} ${p.name}`));
      bar(`viewer ${i} finds the broadcast by name`, 'a camera and a microphone named hpd-broadcast, within 10 s', { ms: found.ms }, found.ms !== null);
      await session.run('subscribe', i, 'microphone', 'hpd-broadcast');
      await session.run('subscribe', i, 'camera', 'hpd-broadcast');
      await timeUntil(async () => (await session.stats(i)).inbound.length > 0, 10000);
      await session.run('quality', i, 'camera', asked[i]);
    }
    const camera = async i => (await session.stats(i)).inbound.find(r => r.source === 'camera') ?? { framesDecoded: 0, width: 0 };
    const sized = await timeUntil(async () => {
      for (let i = 0; i < 5; i++) if ((await camera(i)).width !== SIZES[asked[i]]) return false;
      return true;
    }, 20000, 200);
    await sleep(2000);
    const first = [];
    for (let i = 0; i < 5; i++) first.push(await camera(i));
    await sleep(10000);
    const viewers = [];
    for (let i = 0; i < 5; i++) {
      const now = await camera(i);
      viewers.push({ asked: asked[i], width: now.width, framesIn10s: now.framesDecoded - first[i].framesDecoded, freezes: now.freezeCount - first[i].freezeCount });
    }
    bar('five viewers each get the size asked for', 'the width, and more than 10 pictures a second', { sizedAfterMs: sized.ms, viewers },
      viewers.every(v => v.width === SIZES[v.asked] && v.framesIn10s > 100));
    const agent = await session.agent();
    const counted = { encodersMade: agent.encoders - before, sizesSent: agent.broadcast.sizes.filter(s => s.active).length, calls: agent.calls.length };
    bar('one encoder a size, whatever the number of viewers', '3 encoders for 5 viewers', counted, counted.encodersMade === 3 && counted.sizesSent === 3 && counted.calls === 5);
  } finally {
    await post('/livekit/broadcast/camera?value=0');
    await session.close();
  }
}

// A page that adds and removes its camera while HPD sends: video both ways, where LiveKit's feedback differs by direction.
async function cameraOffAndOn() {
  const session = await open('off-and-on');
  try {
    await session.join();
    await session.run('publish', 0, 'microphone');
    await session.control('camera', 1);
    const full = await session.until(() => width(session.shown.video) === 1280, 30000);
    bar('HPD\'s picture arrives', 'within 30 s', { ms: full.ms }, full.ms !== null);
    await session.during(2000);
    const from = Date.now();
    const freezes = (await session.stats()).inbound.find(r => r.source === 'camera').freezeCount;
    const times = [];
    for (let cycle = 0; cycle < 5; cycle++) {
      // Back is a picture of this publication: its number is above every one drawn before.
      const before = session.server.camera.at(-1)?.[1] ?? 0;
      const at = Date.now();
      await session.run('publish', 0, 'camera');
      const came = await session.until(() => session.server.camera.find(p => p[0] > at && p[1] > before), 10000);
      times.push(came.value ? round(came.value[0] - at, 0) : null);
      await session.during(3000);
      await session.run('unpublish', 0, 'camera');
      await session.during(2000);
    }
    bar('the client\'s camera reaches HPD, five times', 'each within 2 s of publishing', { ms: times }, times.every(t => t !== null && t <= 2000));
    const arrivals = session.shown.video.filter(p => p[0] >= from).map(p => p[0]);
    const after = (await session.stats()).inbound.find(r => r.source === 'camera');
    const goesOn = { pictures: arrivals.length, longestGapMs: round(longestGap(arrivals), 0), freezes: after.freezeCount - freezes };
    bar('HPD\'s picture goes on meanwhile', 'no gap over 1 s', goesOn, goesOn.pictures > 300 && goesOn.longestGapMs <= 1000);
    const agent = await session.agent();
    bar('no error', 'the call goes on, and the client stays in the room', { failures: failures(session), calls: agent.calls },
      failures(session).length === 0 && agent.calls.length === 1 && !agent.calls[0].end);
  } finally {
    await session.close();
  }
}

// adaptiveStream and dynacast on, as applications use the client: the size follows the element, and what nobody sees is not sent.
async function adaptive() {
  const session = await open('adaptive');
  try {
    await session.join('page', { adaptiveStream: true, dynacast: true });
    for (const source of ['microphone', 'camera']) await session.run('publish', 0, source);
    await session.control('camera', 1);
    await session.collect();
    await timeUntil(async () => (await session.run('publications', 0)).some(p => p.source === 'camera' && p.subscribed), 10000);
    await sleep(1000);
    let at = Date.now();
    await session.run('attach', 0, 'camera', 320);
    // The first element: the client has asked for nothing before it, and the sizes start to be sent.
    let came = await session.until(() => session.arrived(at, 320), 15000);
    bar('an element 320 wide gets 320', 'within 2 s', { ms: came.value ? round(came.value[0] - at, 0) : null }, came.value && came.value[0] - at <= 2000);
    await session.during(3000);
    for (const size of [1280, 640]) {
      at = Date.now();
      await session.run('size', 0, 'camera', size);
      came = await session.until(() => session.arrived(at, size), 40000);
      bar(`the element made ${size} wide gets ${size}`, 'within 2 s', { ms: came.value ? round(came.value[0] - at, 0) : null }, came.value && came.value[0] - at <= 2000);
      await session.during(3000);
    }
    at = Date.now();
    await session.run('size', 0, 'camera', 0);
    const stopped = await session.until(() => activeSizes(session.server.status) === 0, 15000);
    bar('the element hidden: HPD stops sending', 'within 10 s', { ms: stopped.ms === null ? null : Date.now() - at, sendPause: session.server.status.camera.state.sendPause },
      stopped.ms !== null && Date.now() - at <= 10000);
    await session.during(2000);
    at = Date.now();
    await session.run('size', 0, 'camera', 640);
    const back = await session.until(() => session.shown.video.find(p => p[0] > at), 10000);
    bar('the element shown again: a picture', 'within 2 s', { ms: back.value ? round(back.value[0] - at, 0) : null }, back.value && back.value[0] - at <= 2000);
    // The other way, with dynacast: HPD reads the camera, so the client sends it in full.
    const full = await session.until(() => width(session.server.camera) === 1280, 30000);
    await session.during(3000);
    const recent = psnrOf(session.server.camera.filter(p => p[0] > Date.now() - 2500));
    bar('HPD reads the client\'s camera in full', '1280 wide, PSNR >= 30 dB', { fullAfterMs: full.ms, ...recent }, recent.compared > 30 && recent.otherSize === 0 && recent.min >= 30);
    note('the client\'s sizes', (await session.stats()).outbound);
    bar('no error', 'the client stayed in the room', { failures: failures(session) }, failures(session).length === 0);
  } finally {
    await session.close();
  }
}

// Row 7, a rejoin, with LiveKit's client watching.
async function rejoin() {
  const session = await open('rejoin');
  try {
    await session.join();
    for (const source of ['microphone', 'camera']) await session.run('publish', 0, source);
    await session.control('camera', 1);
    // What HPD wants of the client's camera: kept through the rejoin.
    await session.control('want', 320);
    const before = await session.until(() => width(session.shown.video) === 1280 && width(session.server.camera) === 320, 45000);
    bar('both pictures before', 'the client has 1280, HPD the 320 it wants', { ms: before.ms }, before.ms !== null);
    await session.during(10000);
    const cut = Date.now();
    await post(`/livekit/leave?room=${session.room}`);
    await session.during(12000);
    // The pause of the leave is one that begins with it: the old connections close at once. The client's picture at HPD, asked for
    // at 10 a second, also pauses for up to most of a second without any leave, which the numbers of the 10 s before show.
    const resumed = pictures => {
      const times = [cut, ...pictures.filter(p => p[0] > cut).map(p => p[0])];
      const i = times.findIndex((t, k) => k > 0 && t - times[k - 1] > 500 && times[k - 1] - cut < 2000);
      return { stoppedForMs: i < 0 ? 0 : round(times[i] - times[i - 1], 0), backAfterMs: i < 0 ? (times.length > 30 ? 0 : null) : round(times[i] - cut, 0), picturesSince: times.length - 1 };
    };
    for (const [name, pictures] of [['HPD\'s picture at the client', session.shown.video], ['the client\'s picture at HPD', session.server.camera]]) {
      const numbers = resumed(pictures);
      const last = pictures.at(-1);
      note(`${name}: longest pause in the 10 s before the leave, and in the 12 s after, ms`,
        [pictures.filter(p => p[0] > cut - 10000 && p[0] <= cut), pictures.filter(p => p[0] > cut)].map(part => round(longestGap(part.map(p => p[0])), 0)));
      bar(`${name} is back`, 'within 5 s of the leave, and goes on', { ...numbers, lastMsAgo: round(Date.now() - last[0], 0) },
        numbers.backAfterMs !== null && numbers.backAfterMs <= 5000 && Date.now() - last[0] < 2000);
    }
    const widths = [...new Set(session.server.camera.filter(p => p[0] > Date.now() - 2000).map(p => p[3]))];
    bar('the receive request is kept', 'HPD gets 320 wide again', { widths }, widths.join() === '320');
    note('what the client saw', session.shown.events.filter(e => e[0] > cut).map(e => [round(e[0] - cut, 0), ...e.slice(1)]));
    const agent = await session.agent();
    bar('no error', 'the call goes on, and the client stays in the room', { failures: failures(session), room: agent.state, calls: agent.calls },
      failures(session).length === 0 && agent.state === 'Joined' && agent.calls.length === 1 && !agent.calls[0].end);
  } finally {
    await session.close();
  }
}

const all = [
  ['1', 'both see camera and screen (row 1)', bothSee], ['3', 'each quality asked for (row 3)', qualities],
  ['6', 'a broadcast with five viewers (row 6)', broadcast], ['both', 'the camera added and removed while HPD sends', cameraOffAndOn],
  ['adaptive', 'adaptiveStream and dynacast', adaptive], ['7', 'a rejoin (row 7)', rejoin]];

const started = Date.now();
let version = null;
let fatal = null;
let clientVersion = null;
try {
  if (!existsSync(client)) throw new Error('livekit-client is not installed: npm ci in ' + here);
  clientVersion = (await import('node:fs')).readFileSync(join(client, '..', 'package.json'), 'utf8').match(/"version":\s*"([^"]+)"/)[1];
  await startServer();
  harness = await startHarness(['--livekit', url, '--livekit-client', client]);
  const { chromium } = loadPlaywright();
  browser = await chromium.launch({ channel, args: ['--autoplay-policy=no-user-gesture-required'] });
  version = `${channel ?? 'chromium'} ${browser.version()}`;
  for (const [id, title, path] of all) if (!only || only.includes(id)) await runPath(id, title, path);
} catch (error) {
  fatal = String(error.message ?? error);
  console.log('ERROR ' + (error?.stack ?? error));
} finally {
  await browser?.close().catch(() => {});
}

const code = summarise('livekit-chrome', `LiveKit with Chrome and livekit-client ${clientVersion}`, { browser: version, started, fatal });
harness?.stop();
process.exit(code);
