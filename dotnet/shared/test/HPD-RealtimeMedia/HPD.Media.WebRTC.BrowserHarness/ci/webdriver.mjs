// Plain WebDriver over HTTP, with no package, for Chrome, Firefox and Safari: the driver program, one session, and its tabs.
//
// The driver is --driver, else GECKOWEBDRIVER/geckodriver or CHROMEWEBDRIVER/chromedriver (GitHub's runners), else geckodriver,
// safaridriver or chromedriver on the PATH. The browser is --binary (BROWSER_BINARY), else the one the driver finds. Safari needs
// `sudo safaridriver --enable` once. The driver runs in a process group of its own, which is killed with everything it started.

import { spawn } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { dirname, join } from 'node:path';

const sleep = ms => new Promise(r => setTimeout(r, ms));
const freePort = () => new Promise((res, rej) => {
  const s = createServer();
  s.once('error', rej);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => res(port)); });
});

export const BROWSERS = ['chrome', 'firefox', 'safari'];
// The key under which WebDriver hands out a found element.
const ELEMENT = 'element-6066-11e4-a52e-4f735466cecf';

const drivers = {
  chrome: { command: () => process.env.CHROMEWEBDRIVER ? join(process.env.CHROMEWEBDRIVER, 'chromedriver') : 'chromedriver',
    args: port => [`--port=${port}`, '--disable-build-check'] },
  firefox: { command: () => process.env.GECKOWEBDRIVER ? join(process.env.GECKOWEBDRIVER, 'geckodriver') : 'geckodriver',
    args: port => ['--port', String(port)] },
  safari: { command: () => 'safaridriver', args: port => ['-p', String(port)] },
};

const capabilities = {
  chrome: ({ binary, args, without }) => ({
    'goog:chromeOptions': {
      ...binary ? { binary } : {},
      // The driver starts Chrome with these, which keep a page that is away as busy as one in front. A window behind another is
      // not away here: macOS says it is covered, and a bridge has a page in each of two windows.
      excludeSwitches: ['disable-background-timer-throttling', 'disable-renderer-backgrounding'],
      // The fake camera and microphone without asking, sound without a click and into no device.
      args: ['--headless=new', '--no-sandbox', '--no-first-run', '--window-size=1280,720', '--mute-audio', '--disable-backgrounding-occluded-windows',
        '--use-fake-device-for-media-stream', '--use-fake-ui-for-media-stream', '--autoplay-policy=no-user-gesture-required', ...args].filter(arg => !without.includes(arg)),
    },
  }),
  firefox: ({ binary }) => ({
    'moz:firefoxOptions': {
      args: ['-headless', '-width=1280', '-height=720'],
      ...binary ? { binary } : {},
      // The fake camera and microphone without asking, and host addresses as they are, loopback included.
      prefs: {
        'media.navigator.streams.fake': true, 'media.navigator.permission.disabled': true, 'media.autoplay.default': 0,
        'media.peerconnection.ice.obfuscate_host_addresses': false, 'media.peerconnection.ice.loopback': true,
      },
    },
  }),
  safari: () => ({ 'webkit:WebRTC': { DisableInsecureMediaCapture: true, DisableICECandidateFiltering: true } }),
};

/** The last lines the driver said, for a run that failed. */
export const driverLog = [];

/** Starts the driver of `name` and a session in it. `args` are added to Chrome's, and those in `without` left out of them. */
export async function launch(name, { driver, binary, args = [], without = [] } = {}) {
  if (!drivers[name]) throw new Error(`unknown browser ${name}`);
  const command = driver ?? drivers[name].command();
  const port = await freePort();
  const base = `http://127.0.0.1:${port}`;
  // In a group of its own: a driver that is a wrapper (npm's chromedriver) leaves its child behind when only it is killed.
  const child = spawn(command, drivers[name].args(port), { stdio: ['ignore', 'pipe', 'pipe'], detached: process.platform !== 'win32' });
  let failed = null;
  child.on('error', error => failed = error.message);
  for (const stream of [child.stdout, child.stderr]) {
    stream?.on('data', chunk => { driverLog.push(...chunk.toString().split('\n').filter(Boolean)); driverLog.splice(0, driverLog.length - 100); });
  }
  const kill = signal => { try { process.kill(-child.pid, signal); } catch { child.kill(signal); } };
  const onExit = () => kill('SIGKILL');
  process.on('exit', onExit);
  // Heard every time: `timeout` signals the script and then its group, and a signal without a listener ends it with the driver left.
  for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => process.exit(130));

  async function send(method, path, body) {
    const response = await fetch(base + path, { method, headers: { 'content-type': 'application/json' }, body: body && JSON.stringify(body), signal: AbortSignal.timeout(150000) });
    const { value } = await response.json();
    if (!response.ok) throw new Error(`${method} ${path.replace(/^\/session\/[^/]+/, '')}: ${value?.error}: ${value?.message?.split('\n')[0]}`);
    return value;
  }

  for (let i = 0; ; i++) {
    if (failed || child.exitCode !== null || i > 200) throw new Error(`the driver ${command} did not start: ${failed ?? driverLog.slice(-5).join(' | ')}`);
    try { await send('GET', '/status'); break; } catch { await sleep(100); }
  }
  const created = await send('POST', '/session', { capabilities: { alwaysMatch: { browserName: name, ...capabilities[name]({ binary, args, without }) } } });
  const session = `/session/${created.sessionId}`;
  await send('POST', `${session}/timeouts`, { script: 120000, pageLoad: 60000 });
  const home = await send('GET', `${session}/window`);

  // WebDriver's commands go to the window in front, so each one first brings its own there.
  let front = home;
  let queue = Promise.resolve();
  const exclusive = work => {
    const result = queue.then(work);
    queue = result.catch(() => {});
    return result;
  };
  const on = (handle, work) => exclusive(async () => {
    if (front !== handle) {
      await send('POST', `${session}/window`, { handle });
      front = handle;
    }
    return work();
  });
  const script = (source, args) => send('POST', `${session}/execute/sync`, { script: source, args });

  // JSON has no undefined, and a null would not be taken as a parameter left out: the arguments of a list end before those.
  const trimmed = value => Array.isArray(value) ? value.slice(0, value.findLastIndex(item => item !== undefined) + 1) : value;

  function page(handle) {
    let closed = false;
    const self = {
      goto: url => on(handle, () => send('POST', `${session}/url`, { url })),
      /** Brings the tab to the front, which hides the others. */
      front: () => on(handle, () => {}),
      /** Runs `fn` in the page and returns what it returns or resolves to, as JSON carries it. */
      async evaluate(fn, ...args) {
        const source = typeof fn === 'string' ? fn : `return (${fn}).apply(null, arguments)`;
        const wrapped = `const run = function () { ${source} };
          return Promise.resolve(run.apply(null, arguments)).then(value => value === undefined ? null : JSON.stringify(value));`;
        const value = await on(handle, () => script(wrapped, args.map(trimmed)));
        return value === null ? undefined : JSON.parse(value);
      },
      async waitForFunction(fn, limitMs = 30000, ...args) {
        for (const end = Date.now() + limitMs; ; await sleep(100)) {
          const value = await self.evaluate(fn, ...args).catch(error => { if (Date.now() > end) throw error; });
          if (value) return value;
          if (Date.now() > end) throw new Error(`timed out after ${limitMs} ms waiting for ${fn}`);
        }
      },
      /** A click as a user's: what a browser asks of one, sound and playback, is allowed after it. */
      click: selector => on(handle, async () => {
        const element = await send('POST', `${session}/element`, { using: 'css selector', value: selector });
        await send('POST', `${session}/element/${element[ELEMENT]}/click`, {});
      }),
      screenshot: path => on(handle, async () => {
        const png = await send('GET', `${session}/screenshot`);
        mkdirSync(dirname(path), { recursive: true });
        writeFileSync(path, Buffer.from(png, 'base64'));
      }),
      /** Closes the tab, which raises `pagehide` in its page. */
      async close() {
        if (closed) return;
        closed = true;
        await on(handle, async () => {
          await send('DELETE', `${session}/window`);
          front = null;
        });
      },
    };
    return self;
  }

  return {
    version: `${created.capabilities.browserName} ${created.capabilities.browserVersion}`,
    /** A new tab, in front; or a window of its own, in which a page is not hidden by the others. */
    async newPage(type = 'tab') {
      const handle = await exclusive(async () => {
        if (front !== home) {
          await send('POST', `${session}/window`, { handle: home });
          front = home;
        }
        return (await send('POST', `${session}/window/new`, { type })).handle;
      });
      const made = page(handle);
      await made.front();
      return made;
    },
    async quit() {
      await send('DELETE', session).catch(() => {});
      kill('SIGTERM');
      process.off('exit', onExit);
      for (let i = 0; i < 50 && child.exitCode === null && child.signalCode === null; i++) await sleep(100);
      kill('SIGKILL');
    },
  };
}
