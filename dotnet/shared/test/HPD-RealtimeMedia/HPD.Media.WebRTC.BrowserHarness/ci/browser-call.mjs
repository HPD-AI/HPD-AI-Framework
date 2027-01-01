// One call with a browser that Playwright's Chrome does not stand for: the harness's /browser page, driven through the
// browser's own WebDriver, with its own camera and microphone (the fake ones of a test run).
//
//   node browser-call.mjs --browser firefox|safari|chrome [--driver path] [--binary path] [--out dir]
//
// The driver is --driver, else GECKOWEBDRIVER/geckodriver (GitHub's runners), safaridriver or chromedriver on the PATH. Safari
// needs `sudo safaridriver --enable` once. A browser that does not start is a failure.

import { spawn } from 'node:child_process';
import { join } from 'node:path';
import { bar, currentPath, freePort, note, option, post, round, runPath, sleep, startHarness, summarise, timeUntil } from './common.mjs';

const name = option('browser', 'BROWSER_NAME', 'firefox');
const binary = option('binary', 'BROWSER_BINARY', undefined);
const drivers = {
  firefox: () => [process.env.GECKOWEBDRIVER ? join(process.env.GECKOWEBDRIVER, 'geckodriver') : 'geckodriver', port => ['--port', String(port)]],
  safari: () => ['safaridriver', port => ['-p', String(port)]],
  chrome: () => ['chromedriver', port => [`--port=${port}`, '--disable-build-check']],
};
const capabilities = {
  firefox: {
    'moz:firefoxOptions': {
      args: ['-headless'],
      ...binary ? { binary } : {},
      // The fake camera and microphone without asking, and host addresses as they are, loopback included.
      prefs: {
        'media.navigator.streams.fake': true, 'media.navigator.permission.disabled': true, 'media.autoplay.default': 0,
        'media.peerconnection.ice.obfuscate_host_addresses': false, 'media.peerconnection.ice.loopback': true,
      },
    },
  },
  safari: { 'webkit:WebRTC': { DisableInsecureMediaCapture: true, DisableICECandidateFiltering: true } },
  chrome: {
    'goog:chromeOptions': {
      binary: binary ?? '/usr/bin/google-chrome',
      args: ['--headless=new', '--no-sandbox', '--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream', '--autoplay-policy=no-user-gesture-required'],
    },
  },
};
if (!drivers[name]) throw new Error(`unknown browser ${name}`);

let driver = null, base = null, session = null;
const driverLog = [];
process.on('exit', () => { try { driver?.kill('SIGKILL'); } catch { /* gone */ } });

async function webdriver(method, path, body) {
  const response = await fetch(base + path, { method, headers: { 'content-type': 'application/json' }, body: body && JSON.stringify(body), signal: AbortSignal.timeout(60000) });
  const { value } = await response.json();
  if (!response.ok) throw new Error(`${method} ${path}: ${value?.error}: ${value?.message?.split('\n')[0]}`);
  return value;
}
const script = (source, ...args) => webdriver('POST', `/session/${session}/execute/sync`, { script: source, args });
const page = (method, ...args) => script(`return window.page.${method}(...arguments)`, ...args);

async function startBrowser() {
  const [command, args] = drivers[name]();
  const port = await freePort();
  base = `http://127.0.0.1:${port}`;
  driver = spawn(command, args(port), { stdio: ['ignore', 'pipe', 'pipe'] });
  let failed = null;
  driver.on('error', error => failed = error.message);
  for (const stream of [driver.stdout, driver.stderr]) stream?.on('data', chunk => driverLog.push(...chunk.toString().split('\n').filter(Boolean).slice(-200)));
  const up = await timeUntil(async () => {
    if (failed || driver.exitCode !== null) return true;
    try { return (await webdriver('GET', '/status')) !== undefined; } catch { return false; }
  }, 20000, 100);
  if (failed || driver.exitCode !== null || up.ms === null) throw new Error(`the driver ${command} did not start: ${failed ?? driverLog.slice(-5).join(' | ')}`);
  const created = await webdriver('POST', '/session', { capabilities: { alwaysMatch: { browserName: name, ...capabilities[name] } } });
  session = created.sessionId;
  return `${created.capabilities.browserName} ${created.capabilities.browserVersion}`;
}

// What both sides have received so far, collected as it comes.
const hpd = { pictures: [], windows: [], status: null };
const browser = { pictures: [], windows: [], status: null };
let harness = null, id = null;
async function collect() {
  const response = await fetch(`${harness.base}/video/status?id=${encodeURIComponent(id)}&camera=${hpd.pictures.length}&windows=${hpd.windows.length}`);
  if (!response.ok) throw new Error(`GET /video/status: ${response.status}`);
  hpd.status = await response.json();
  hpd.pictures.push(...hpd.status.camera.pictures);
  hpd.windows.push(...hpd.status.audio.windows);
  browser.status = await page('status', browser.pictures.length, browser.windows.length);
  browser.pictures.push(...browser.status.pictures);
  browser.windows.push(...browser.status.windows);
}
async function until(check, limitMs) {
  return timeUntil(async () => { await collect(); return check(); }, limitMs, 100);
}
async function during(ms) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    await collect();
    await sleep(100);
  }
}

// The harness's pictures: [at, number, psnr, width, ...]; the page's: [at, number, width]; windows: the harness's
// [at, snr440, amplitude440, amplitude1500, loudness], the page's [at, SNR of its tone, amplitude, loudness, the tone's frequency].
const seenSince = (side, at) => side.pictures.filter(p => p[0] > at);
const last = side => side.pictures.at(-1);
const hpdWidth = () => last(hpd)?.[3], pageWidth = () => last(browser)?.[2];

async function call() {
  await script('document.getElementById("start").click()');
  const started = await page('started');
  if (!started || started.failed) throw new Error(`the call did not start: ${started?.failed ?? 'the click did nothing'}`);
  id = started.pcId;
  const connected = await timeUntil(async () => (await page('status', 1e9, 1e9)).state === 'connected', 30000, 100);
  bar('connects', 'connected within 30 s, no section refused', { ms: connected.ms, ...started, pcId: undefined },
    connected.ms !== null && !started.videoRefused && !started.audioRefused);
  await post(`/video/control?id=${encodeURIComponent(id)}&command=camera&value=1`);

  const own = await until(() => hpd.pictures.length > 0, 30000);
  bar('HPD sees the camera', 'a picture within 30 s', { ms: own.ms }, own.ms !== null);
  let from = Date.now();
  await during(5000);
  const sees = seenSince(hpd, from).length;
  const loud = hpd.windows.filter(w => w[0] > from && w[4] > 100).length;
  bar('HPD goes on seeing the camera', 'at least 30 pictures in 5 s', { pictures: sees, width: hpdWidth() }, sees >= 30);
  // A fake microphone beeps in one browser and hums in another, so loudness is all that is asked of it.
  bar('HPD hears the microphone', 'at least 5 windows of sound in 5 s', { loudWindows: loud, of: hpd.windows.filter(w => w[0] > from).length }, loud >= 5);
  const heard = browser.windows.filter(w => w[0] > from);
  // A browser that catches up plays faster for a while, and the tone is higher then: Safari on GitHub's Mac at 633 Hz for 5 s, clean and as
  // loud as before. So its frequency may be 10 % off; how clean it is has no such room.
  const tone = heard.filter(w => w[1] >= 20 && w[2] > 300 && Math.abs(w[4] - 600) <= 60).length;
  bar('the page hears HPD\'s tone', 'within 10 % of 600 Hz, SNR >= 20 dB, in 80 % of the windows of 5 s',
    { windows: heard.length, tone, frequency: [Math.min(...heard.map(w => w[4])), Math.max(...heard.map(w => w[4]))], medianSnr: heard.map(w => w[1]).sort((a, b) => a - b)[heard.length >> 1] ?? null, audio: browser.status.audio }, heard.length >= 20 && tone >= heard.length * 0.8);
  bar('no picture before it is asked for', 'none', { pictures: browser.pictures.length }, browser.pictures.length === 0);

  from = Date.now();
  await page('receiveVideo', true);
  const shown = await until(() => browser.pictures.length > 0, 10000);
  bar('setReceiveVideo(true): HPD\'s picture arrives', 'within 10 s', { ms: shown.ms }, shown.ms !== null);
  from = Date.now();
  await during(5000);
  bar('the page goes on seeing HPD', 'at least 30 pictures in 5 s', { pictures: seenSince(browser, from).length, width: pageWidth() }, seenSince(browser, from).length >= 30);
  const full = pageWidth();

  await page('camera', false);
  await during(2000);
  from = Date.now();
  await during(2000);
  bar('camera off: no more pictures at HPD', 'none for 2 s, from 2 s after', { pictures: seenSince(hpd, from).length }, seenSince(hpd, from).length === 0);
  from = Date.now();
  await page('camera', true);
  const again = await until(() => seenSince(hpd, from).length > 0, 10000);
  bar('camera on again: a picture at HPD', 'within 10 s', { ms: again.ms }, again.ms !== null);
  await during(3000);
  const before = hpdWidth();

  await post(`/video/control?id=${encodeURIComponent(id)}&command=want&value=320`);
  const small = await until(() => hpdWidth() <= 320, 10000);
  bar('HPD asks for 320 wide, and gets it', 'within 10 s', { ms: small.ms, before, width: hpdWidth() }, small.ms !== null && before > 320);
  await post(`/video/control?id=${encodeURIComponent(id)}&command=want&value=0`);
  const whole = await until(() => hpdWidth() >= before, 10000);
  bar('HPD asks for all of it, and gets it', 'within 10 s', { ms: whole.ms, width: hpdWidth() }, whole.ms !== null);

  await page('wish', { maxWidth: 320 });
  const narrow = await until(() => pageWidth() <= 320, 10000);
  bar('the page asks for 320 wide, and gets it', 'within 10 s', { ms: narrow.ms, before: full, width: pageWidth() }, narrow.ms !== null && full > 320);
  await page('wish', {});
  const wide = await until(() => pageWidth() >= full, 10000);
  bar('the page asks for all of it, and gets it', 'within 10 s', { ms: wide.ms, width: pageWidth() }, wide.ms !== null);

  // Read here, while both directions have been flowing for a while.
  const report = await page('report');
  note('the page\'s streams', report);
  const video = report.filter(r => r.kind === 'video' && r.codec);
  bar('video is VP8 both ways', 'video/VP8', video.map(r => `${r.type} ${r.codec}`),
    video.some(r => r.type === 'inbound-rtp') && video.some(r => r.type === 'outbound-rtp') && video.every(r => /vp8/i.test(r.codec)));

  await page('receiveVideo', false);
  await during(2000);
  from = Date.now();
  await during(2000);
  bar('setReceiveVideo(false): no more pictures', 'none for 2 s, from 2 s after', { pictures: seenSince(browser, from).length }, seenSince(browser, from).length === 0);
  from = Date.now();
  await page('receiveVideo', true);
  const back = await until(() => seenSince(browser, from).length > 0, 10000);
  bar('setReceiveVideo(true) again: HPD\'s picture', 'within 10 s', { ms: back.ms }, back.ms !== null);

  await collect();
  const { errors, events } = browser.status;
  note('the page\'s events', events.slice(0, 30));
  const heardFrom = browser.windows[0]?.[0] ?? 0, seconds = Map.groupBy(browser.windows, w => Math.floor((w[0] - heardFrom) / 1000));
  const middle = values => values.sort((a, b) => a - b)[values.length >> 1];
  note('the page\'s sound, a line a second: second, windows, median SNR of its tone, amplitude, loudness, frequency',
    [...seconds].map(([second, all]) => [second, all.length, ...[1, 2, 3, 4].map(i => middle(all.map(w => w[i])))]));
  note('HPD\'s call', { state: hpd.status.state, failure: hpd.status.failure, error: hpd.status.error, loudness: round(Math.max(...hpd.windows.map(w => w[4])), 0) });
  bar('no error', 'none at the page or at HPD, and the call goes on', { errors, failure: hpd.status.failure, error: hpd.status.error, page: browser.status.state, hpd: hpd.status.state },
    errors.length === 0 && !hpd.status.failure && !hpd.status.error && browser.status.state === 'connected' && hpd.status.state === 'Connected');
}

const started = Date.now();
let browserName, fatal;
try {
  harness = await startHarness();
  browserName = await startBrowser();
  console.log(`      ${browserName}`);
  await webdriver('POST', `/session/${session}/url`, { url: `${harness.base}/browser` });
  const ready = await timeUntil(() => script('return window.ready === true'), 20000, 100);
  if (ready.ms === null) throw new Error('the page did not load');
  await runPath('10', `one call with ${name}`, call);
} catch (error) {
  fatal = String(error.message ?? error).slice(0, 600);
  console.log(`ERROR ${fatal}`);
} finally {
  if (session) await webdriver('DELETE', `/session/${session}`).catch(() => {});
  driver?.kill('SIGTERM');
}
const code = summarise(`browser-${name}`, `A call with ${name}`, { browser: browserName, started, fatal, extra: { driver: driverLog.slice(-30) } });
harness?.stop();
process.exit(code);
