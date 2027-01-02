// The paths of a bridge (V-S8 design 7, rows 5, 7 to 10 and the bridge half of 14): two pages of one browser, each in a window
// of its own so that neither is hidden, call HPD, which joins them with CallBridge (BridgeHarness.cs). Everything is measured
// at the pages, beside what the harness says of the bridge. Used by browser-video.mjs.

import { bar, median, note, post, round, sleep, timeUntil } from './common.mjs';
import { join } from 'node:path';
import { currentPath, outDir, pageStalls, watchStalls } from './common.mjs';

const VOICE = 440, SCREEN_SOUND = 523, MESSAGE = 700, PHONE = 600;

// Runs in the page: every 50 ms, how loud each tone is in the voice and in the screen's sound. [at, amplitude per tone ...]
function listen(tones) {
  const heard = window.__heard = { remote: [], screen: [] };
  const context = window.__context = new AudioContext({ sampleRate: 48000 });
  void context.resume();
  const taps = {};
  const tracks = window.__tracks = [];
  setInterval(() => {
    const count = document.getElementById('remote').srcObject?.getVideoTracks().length ?? 0;
    if (tracks.at(-1)?.[1] !== count) tracks.push([Date.now(), count]);
  }, 20);
  setInterval(() => {
    for (const id of Object.keys(heard)) {
      const track = (id === 'screen' ? window.harness.screenSound() : document.getElementById(id).srcObject)?.getAudioTracks()[0];
      if (!track) continue;
      if (taps[id]?.track !== track) {
        const analyser = new AnalyserNode(context, { fftSize: 4096 });
        context.createMediaStreamSource(new MediaStream([track])).connect(analyser);
        taps[id] = { track, analyser, samples: new Float32Array(4096) };
      }
      const { analyser, samples } = taps[id];
      analyser.getFloatTimeDomainData(samples);
      heard[id].push([Date.now(), ...tones.map(hertz => {
        // A Hann window, so that one tone does not show at another's frequency.
        const c = 2 * Math.cos(2 * Math.PI * hertz / context.sampleRate);
        let one = 0, two = 0;
        for (let i = 0; i < samples.length; i++) {
          const next = samples[i] * (0.5 - 0.5 * Math.cos(2 * Math.PI * i / samples.length)) + c * one - two;
          two = one;
          one = next;
        }
        return Math.round(32768 * 4 * Math.sqrt(Math.max(0, one * one + two * two - c * one * two)) / samples.length);
      })]);
    }
  }, 50);
}
const TONES = [VOICE, SCREEN_SOUND, MESSAGE, PHONE];
const toneAt = hertz => 1 + TONES.indexOf(hertz);

// Runs in the page: a call with the camera; `screen` also offers a screen with sound to share.
async function connectPage(options, screen) {
  const { pattern } = await import('/video/source.js');
  if (screen) {
    options.getDisplayMedia = async () => {
      const shared = pattern(2).stream;
      // The one that already runs (`listen`): Safari often leaves one that is made now, with no click, suspended, and the page
      // then sends no sound at all.
      const context = window.__context;
      const oscillator = new OscillatorNode(context, { frequency: screen });
      const destination = new MediaStreamAudioDestinationNode(context, { channelCount: 2 });
      oscillator.connect(new GainNode(context, { gain: 0.25 })).connect(destination);
      oscillator.start();
      shared.addTrack(destination.stream.getAudioTracks()[0]);
      return shared;
    };
  }
  return window.harness.connect(options);
}

/** The bridge paths, for browser-video.mjs: `tools` are its own way to a page, a browser and the harness. */
export function bridgePaths(tools) {
  const { Name, WIDTH, HEIGHT, network, open } = tools;
  const status = async (from = { handed: 0, heard: 0 }) => {
    const response = await fetch(`${tools.base()}/bridge/status?handed=${from.handed}&heard=${from.heard}`);
    if (!response.ok) throw new Error(`bridge status: ${response.status}`);
    const now = await response.json();
    if (now.error || now.failure) throw new Error(`the bridge failed: ${now.error ?? now.failure}`);
    return now;
  };

  /** One side of a bridge: a page in a window of its own, calling. */
  async function side({ endpoint = '/video/offer', screen = null, microphone = 'tone', phone = false } = {}) {
    await post(`/bridge/arm?phone=${phone}`);
    const page = await tools.browser().newPage('window');
    await page.goto(`${tools.base()}/video`);
    await page.waitForFunction(() => window.ready);
    await page.evaluate(watchStalls);
    await page.click('#go');
    await page.evaluate(listen, TONES);
    const one = {
      page, shown: { video: [], screen: [], windows: [], beeps: [], own: null },
      run: (method, ...args) => page.evaluate((n, a) => window.harness[n](...a), method, args),
      async collect() {
        const p = one.shown;
        const shown = await one.run('status', p.video.length, p.screen.length, p.windows.length);
        p.video.push(...shown.pictures.video);
        p.screen.push(...shown.pictures.screen);
        p.windows.push(...shown.windows);
        p.beeps = shown.beeps;
        p.own = shown.own;
        return one;
      },
      // When the voice's and camera's element came to hold `count` pictures' tracks, after `from`.
      trackedAt: (count, from) => page.evaluate((n, f) => window.__tracks.find(t => t[0] >= f && t[1] === n)?.[0] ?? null, count, from),
      heard: (element = 'remote', from = 0) => page.evaluate((e, f) => window.__heard[e].filter(h => h[0] >= f), element, from),
      report: () => one.run('report'),
      async close() {
        await page.screenshot(join(outDir, `bridge-path-${currentPath().id}-${one.pcId}.png`)).catch(() => {});
        const errors = await page.evaluate(() => window.__errors).catch(() => []);
        if (errors?.length) note('page errors', errors.slice(0, 5));
        pageStalls(await page.evaluate(() => window.__stalls).catch(() => []));
        await one.run('close').catch(() => {});
        await page.close();
      },
    };
    const connected = await page.evaluate(connectPage, { endpoint, camera: true, maintainResolution: true, microphone }, screen);
    one.pcId = connected.pcId;
    // HPD runs a call's handler after it has answered: the next arm waits until this call has been taken.
    const taken = await timeUntil(async () => { const now = await status(); return now.first?.id === one.pcId || now.second?.id === one.pcId; }, 30000, 100);
    if (taken.ms === null) throw new Error('HPD did not take the call for the bridge');
    return one;
  }

  /** Two pages joined, their cameras arriving at each other. */
  async function pair(first = {}, second = {}) {
    const a = await side(first);
    let b = null;
    try {
      b = await side(second);
      const both = { a, b, close: async () => { await a.close(); await b.close(); } };
      const seen = await timeUntil(async () => { await a.collect(); await b.collect(); return a.shown.video.length > 30 && b.shown.video.length > 30; }, 30000, 500);
      if (seen.ms === null) {
        note('why', { status: await status(), a: (await a.run('status')).events, b: (await b.run('status')).events });
        throw new Error(`no pictures through the bridge: ${a.shown.video.length} and ${b.shown.video.length}`);
      }
      return both;
    } catch (error) {
      await a.close();
      await b?.close();
      throw error;
    }
  }

  const video = (report, type, index = 0) => report.rows.filter(r => r.type === type && r.kind === 'video').sort((x, y) => Number(x.mid) - Number(y.mid))[index] ?? {};
  const loud = (heard, hertz) => median(heard.map(h => h[toneAt(hertz)])) ?? 0;

  // Row 5.
  async function allFour() {
    await network();
    // One leg without a bridge first: how long a picture takes from its page to HPD.
    const direct = await open();
    let upMs = null;
    try {
      await direct.connect({ endpoint: '/video/sharp/offer', camera: true, maintainResolution: true });
      await direct.control('camera', 1);
      await direct.during(10000);
      const drawn = direct.shown.own.flashes;
      upMs = median(direct.server.camera.filter(p => p[1] % 30 === 0 && drawn[p[1] / 30 - 1] !== undefined).map(p => p[0] - drawn[p[1] / 30 - 1]));
    } finally {
      await direct.close();
    }
    const { a, b, close } = await pair({ endpoint: '/video/sharp/offer', screen: SCREEN_SOUND, microphone: 'beep' },
      { endpoint: '/video/sharp/offer', screen: SCREEN_SOUND });
    try {
      await a.run('shareScreen');
      await b.run('shareScreen');
      const both = async ms => { for (const end = Date.now() + ms; Date.now() < end;) { await sleep(500); await a.collect(); await b.collect(); } };
      await both(8000);
      const early = { a: await a.report(), b: await b.report(), at: Date.now(), status: await status() };
      await both(20000);
      const late = { a: await a.report(), b: await b.report(), at: Date.now(), status: await status() };
      // Where a shared sound that is missing at the other page got lost: at its page, on the way to HPD, or in the bridge.
      const shares = one => one.page.evaluate(() => ({ context: window.__context.state, track: window.harness.sharing() }));
      const sent = report => report.rows.filter(r => r.type === 'outbound-rtp' && r.kind === 'audio').map(r => [r.mid, r.packetsSent]);
      note('the shared sound at its page', { first: { ...await shares(a), sent: sent(late.a) }, second: { ...await shares(b), sent: sent(late.b) } });
      for (const leg of ['first', 'second']) {
        const diff = f => f(late.status[leg]) - f(early.status[leg]);
        note(`pictures of the ${leg} call that its sender skipped`, { camera: diff(c => c.camera.skippedFrames), screen: diff(c => c.screen.skippedFrames) });
      }
      for (const [direction, from, to] of [['first to second', 'a', 'b'], ['second to first', 'b', 'a']]) {
        for (const [what, index] of [['camera', 0], ['screen', 1]]) {
          const encoded = video(late[from], 'outbound-rtp', index).framesEncoded - video(early[from], 'outbound-rtp', index).framesEncoded;
          const decoded = video(late[to], 'inbound-rtp', index).framesDecoded - video(early[to], 'inbound-rtp', index).framesDecoded;
          bar(`pictures decoded of encoded, ${what}, ${direction}`, '>= 95 %', { encoded, decoded, percent: round(100 * decoded / encoded, 1),
            dropped: video(late[to], 'inbound-rtp', index).framesDropped - video(early[to], 'inbound-rtp', index).framesDropped,
            width: video(late[to], 'inbound-rtp', index).frameWidth }, encoded > 100 && decoded >= 0.95 * encoded);
          const freezes = video(late[to], 'inbound-rtp', index).freezeCount;
          bar(`no freeze, ${what}, ${direction}`, 'freezeCount 0 after the first 8 s', { count: freezes === undefined ? null : freezes - (video(early[to], 'inbound-rtp', index).freezeCount ?? 0) },
            freezes === undefined || freezes - (video(early[to], 'inbound-rtp', index).freezeCount ?? 0) === 0);
        }
        const other = to === 'a' ? a : b;
        const voice = await other.heard('remote', early.at), sound = await other.heard('screen', early.at);
        if (from === 'b') {
          bar(`the voice arrives, ${direction}`, 'its tone, louder than 300', { amplitude: loud(voice, VOICE), samples: voice.length }, loud(voice, VOICE) > 300);
        } else {
          const beeps = other.shown.beeps.filter(at => at >= early.at);
          // A page that draws slower beeps less often: its beeps are at its pictures. One may be on its way at either end.
          const made = a.shown.own.beeps.filter(at => at >= early.at && at < late.at).length;
          bar(`the voice arrives, ${direction}`, 'every beep made, but for one at each end', { beeps: beeps.length, made }, made >= 8 && beeps.length >= made - 2);
        }
        bar(`the screen's sound arrives, ${direction}`, 'its tone, louder than 300', { amplitude: loud(sound, SCREEN_SOUND), samples: sound.length }, loud(sound, SCREEN_SOUND) > 300);
      }
      // Lip sync at the viewer: when the second page gets a flash against when it gets the beep of it, less what the first page's
      // own sources were apart.
      const flashes = b.shown.video.filter((p, i, all) => p[5] === 1 && all[i - 1]?.[5] === 0 && p[0] >= early.at);
      const nearest = (times, to) => times.reduce((best, t) => best === null || Math.abs(to - t) < Math.abs(to - best) ? t : best, null);
      const apart = (pictures, sounds) => pictures.map(at => at - nearest(sounds, at)).filter(v => Number.isFinite(v) && Math.abs(v) < 500);
      const own = median(apart(a.shown.own.flashes, a.shown.own.beeps)) ?? 0;
      const offsets = apart(flashes.map(p => p[0]), b.shown.beeps).map(v => v - own);
      const result = { samples: offsets.length, medianMs: round(median(offsets), 0), medianAbsoluteMs: round(median(offsets.map(Math.abs)), 0),
        minMs: offsets.length ? round(Math.min(...offsets), 0) : null, maxMs: offsets.length ? round(Math.max(...offsets), 0) : null, sourcesApartMs: round(own, 0) };
      bar('lip sync at the viewer, first to second', 'median offset <= 80 ms', result, offsets.length >= 5 && result.medianAbsoluteMs <= 80);
      const playout = (report) => {
        const audio = report.rows.find(r => r.type === 'inbound-rtp' && r.kind === 'audio')?.estimatedPlayoutTimestamp;
        const picture = video(report, 'inbound-rtp').estimatedPlayoutTimestamp;
        return audio === undefined || picture === undefined ? null : round(audio - picture, 0);
      };
      note('estimatedPlayoutTimestamp, voice less picture, ms', { first: playout(late.a), second: playout(late.b) });
      // Delay: a picture that is numbered at the flashes, from when it was drawn, to HPD handing it on, to the other page.
      const drawn = n => a.shown.own.flashes[n / 30 - 1];
      const handed = late.status.handed.filter(h => h[1] === 'first' && h[2] === 'Camera')
        .filter(h => h[4] % 30 === 0 && h[3] === 1 && drawn(h[4]) !== undefined && h[0] >= early.at);
      const shownAt = new Map(b.shown.video.map(p => [p[1], p[0]]));
      note('delay of a picture, ms (medians)', {
        pageToHpdWithoutABridge: round(upMs, 0),
        pageToHandedOn: round(median(handed.map(h => h[0] - drawn(h[4]))), 0),
        addedByTheBridge: round(median(handed.map(h => h[0] - drawn(h[4]))) - upMs, 0),
        handedOnToShown: round(median(handed.filter(h => shownAt.has(h[4])).map(h => shownAt.get(h[4]) - h[0])), 0),
        pageToPage: round(median(handed.filter(h => shownAt.has(h[4])).map(h => shownAt.get(h[4]) - drawn(h[4]))), 0),
        longestHandedOnToShown: round(Math.max(...handed.filter(h => shownAt.has(h[4])).map(h => shownAt.get(h[4]) - h[0])), 0),
        samples: handed.length,
      });
      note('delay of a beep, page to page, ms (median)', round(median(apart(b.shown.beeps.filter(at => at >= early.at), a.shown.own.beeps)), 0));
      note('HPD process, percent of one processor, camera, screen and sound both ways',
        round(100 * (late.status.processorSeconds - early.status.processorSeconds) * 1000 / (late.status.at - early.status.at), 0));
      note('the bridge', late.status.statistics);
    } finally {
      await close();
    }
  }

  // Row 7.
  async function phone() {
    await network();
    const a = await side({ phone: true });
    try {
      await timeUntil(async () => (await status()).bridged, 20000, 200);
      await sleep(8000);
      await a.collect();
      const now = await status();
      const heard = now.phoneHeard.slice(-20);
      bar('the voice passes, browser to phone', '440 Hz at >= 15 dB', { medianSnrDb: round(median(heard.map(h => h[1])), 1), amplitude: round(median(heard.map(h => h[2])), 0) },
        heard.length >= 10 && median(heard.map(h => h[1])) >= 15);
      note('the voice of the last 4 s, from the page and at the phone', { page: now.pageVoice, phone: now.phoneVoice });
      note('the bridge', now.statistics);
      const page = await a.heard('remote', Date.now() - 3000);
      bar('the voice passes, phone to browser', '600 Hz, louder than 300', { amplitude: loud(page, PHONE) }, loud(page, PHONE) > 300);
      const sent = video(await a.report(), 'outbound-rtp');
      bar('no picture is decoded', '0 pictures decoded, 0 handed on', { decoded: now.first.camera.inboundDecoded.frames, handedOn: now.handed.length,
        pageEncoded: sent.framesEncoded ?? null }, now.first.camera.inboundDecoded.frames === 0 && now.handed.length === 0);
    } finally {
      await a.close();
    }
  }

  // Row 8, but for a room.
  async function wishes() {
    await network();
    const { a, b, close } = await pair();
    try {
      await sleep(5000);
      const sending = () => a.run('sending');
      const shownWidth = async () => { await b.collect(); return b.shown.video.at(-1)?.[3]; };
      const full = (await sending()).width;
      await b.run('wish', 'camera', { maxWidth: WIDTH / 4, maxHeight: HEIGHT / 4 });
      const smaller = await timeUntil(async () => (await sending()).width <= WIDTH / 2, 8000, 100);
      bar('the sending page follows a smaller picture', 'within 2 s', { ms: smaller.ms, widthBefore: full, widthAfter: (await sending()).width }, smaller.ms !== null && smaller.ms <= 2000);
      await sleep(3000);
      await b.run('wish', 'camera', {});
      const again = await timeUntil(async () => (await sending()).width === WIDTH, 30000, 100);
      bar('the sending page is back at full size', `${WIDTH} wide`, { ms: again.ms }, again.ms !== null);
      const viewer = await timeUntil(async () => await shownWidth() === WIDTH, 10000, 100);
      bar('the viewer sees full size again', `${WIDTH} wide`, { ms: viewer.ms }, viewer.ms !== null);
      const askedAt = Date.now();
      await b.run('wish', 'camera', { paused: true });
      let last = await sending(), quiet = Date.now();
      const stopped = await timeUntil(async () => {
        const now = await sending();
        if (now.frames !== last.frames) quiet = Date.now();
        last = now;
        return Date.now() - quiet >= 1000;
      }, 10000, 100);
      const stoppedMs = stopped.ms === null ? null : quiet - askedAt;
      bar('the sending page stops for a viewer that paused', 'within 2 s', { ms: stoppedMs }, stoppedMs !== null && stoppedMs <= 2000);
      const before = (await status()).first.camera.inboundDecoded.frames;
      await sleep(5000);
      const after = (await status()).first.camera.inboundDecoded.frames;
      bar('nothing is decoded while paused', '0 pictures in 5 s', { pictures: after - before }, after === before);
      await b.collect();
      const count = b.shown.video.length, resumedAt = Date.now();
      await b.run('wish', 'camera', {});
      const resumed = await timeUntil(async () => { await b.collect(); return b.shown.video.length > count + 5; }, 10000, 100);
      const resumedMs = resumed.ms === null ? null : b.shown.video[count][0] - resumedAt;
      bar('pictures again after the pause', 'within 2 s', { ms: resumedMs }, resumedMs !== null && resumedMs <= 2000);
    } finally {
      await close();
    }
  }

  // Row 9.
  async function offAndOn() {
    await network();
    const { a, b, close } = await pair();
    try {
      await sleep(5000);
      const concealed = async () => (await b.report()).rows.find(r => r.type === 'inbound-rtp' && r.kind === 'audio')?.concealedSamples;
      const from = Date.now(), concealedBefore = await concealed();
      for (const round_ of [1, 2]) {
        const offAt = Date.now();
        await a.run('cameraOff');
        const gone = await timeUntil(() => b.trackedAt(0, offAt), 8000, 100);
        const goneMs = gone.ms === null ? null : gone.value - offAt;
        bar(`camera off ${round_}: gone at the viewer`, 'within 2 s, not frozen', { ms: goneMs }, goneMs !== null && goneMs <= 2000);
        await sleep(2000);
        await b.collect();
        const count = b.shown.video.length, onAt = Date.now();
        await a.run('cameraOn');
        const seen = await timeUntil(async () => { await b.collect(); return b.shown.video.length > count && await b.run('shownPictures') === 1; }, 10000, 100);
        bar(`camera on ${round_}: seen again`, 'within 2 s', { ms: seen.ms === null ? null : b.shown.video[count][0] - onAt }, seen.ms !== null && b.shown.video[count][0] - onAt <= 2000);
        await sleep(2000);
      }
      const voice = await b.heard('remote', from);
      const usual = loud(voice, VOICE);
      const quiet = voice.filter(h => h[toneAt(VOICE)] < usual / 2).length;
      const lost = concealedBefore === undefined ? null : await concealed() - concealedBefore;
      bar('no gap in the voice', 'no look at it without the tone; concealed <= 100 ms', { looks: voice.length, without: quiet, concealedSamples: lost, amplitude: usual },
        usual > 300 && quiet === 0 && (lost === null || lost <= 4800));
    } finally {
      await close();
    }
  }

  // Row 10.
  async function message() {
    await network();
    const { a, b, close } = await pair();
    try {
      await sleep(3000);
      const from = Date.now();
      await post(`/bridge/play?side=second&hertz=${MESSAGE}&milliseconds=3000`);
      await sleep(6000);
      const heard = await b.heard('remote', from), other = await a.heard('remote', from);
      const playing = heard.filter(h => h[toneAt(MESSAGE)] > 300);
      // The middle of the message: a look at it is 85 ms long, and the other's voice is in the jitter buffer as it begins.
      const start = playing[0]?.[0] ?? 0, end = playing.at(-1)?.[0] ?? 0;
      const during = heard.filter(h => h[0] >= start + 300 && h[0] <= end - 300);
      const after = heard.filter(h => h[0] >= end + 500);
      bar('the side it is played to hears the message', '700 Hz for about 3 s', { ms: end - start, amplitude: loud(during, MESSAGE) }, end - start >= 2500 && end - start <= 3600);
      bar('and hears it alone', 'none of the other\'s tone in it', { voice: loud(during, VOICE), most: during.length ? Math.max(...during.map(h => h[toneAt(VOICE)])) : null },
        during.length >= 20 && during.every(h => h[toneAt(VOICE)] < 100));
      bar('then the other again', '440 Hz after it', { amplitude: loud(after, VOICE) }, after.length >= 20 && loud(after, VOICE) > 300);
      bar('the other side hears no message and no gap', '440 Hz throughout', { message: Math.max(0, ...other.map(h => h[toneAt(MESSAGE)])), voice: loud(other, VOICE) },
        other.every(h => h[toneAt(MESSAGE)] < 100) && other.every(h => h[toneAt(VOICE)] > loud(other, VOICE) / 2));
    } finally {
      await close();
    }
  }

  // Row 14, in a bridge: the first page's call goes through the relay, whose network is cut.
  async function outage() {
    for (const [seconds, said] of [[25, true], [45, false]]) {
      const label = `${seconds} s, media only, ${said ? 'with' : 'without'} the online event`;
      try {
        await outageCase(seconds, said, label);
      } catch (error) {
        bar(`${label}: ran`, 'no error', { error: String(error.message ?? error).slice(0, 400) }, false);
      }
    }
  }

  async function outageCase(seconds, said, label) {
    await network();
    await post('/net/cut?media=false&signaling=false');
    const { a, b, close } = await pair({ endpoint: '/shaped/video/sharp/offer' }, { endpoint: '/video/sharp/offer' });
    try {
      const bytes = async () => {
        const report = await a.report(), other = await b.report();
        return { at: Date.now(), up: video(report, 'outbound-rtp').bytesSent ?? 0, down: video(report, 'inbound-rtp').bytesReceived ?? 0,
          across: video(other, 'inbound-rtp').bytesReceived ?? 0 };
      };
      const rate = (x, y, way) => round((y[way] - x[way]) * 8 / (y.at - x.at), 0);
      // How a connection begins, second by second: what a page that comes back with a new one is compared with.
      const begun = [];
      const began = Date.now();
      for (let last = await bytes(); Date.now() - began < 7500;) {
        await sleep(1000);
        const next = await bytes();
        begun.push(rate(last, next, 'up'));
        last = next;
      }
      const first = await bytes();
      await sleep(5000);
      const second = await bytes();
      const baseline = { upKbps: rate(first, second, 'up'), downKbps: rate(first, second, 'down'), acrossKbps: rate(first, second, 'across') };

      await post('/net/cut?media=true&signaling=false');
      const cutAt = Date.now();
      if (said) await a.run('network', false);
      await sleep(5000);
      const dark = await bytes();
      await sleep((seconds - 5) * 1000);
      await a.collect();
      await b.collect();
      const stillDark = await bytes();
      // A page that already tries with a new connection counts from nothing again.
      const arrivedInTheDark = stillDark.down >= dark.down ? stillDark.down - dark.down : stillDark.down;
      const goneAt = await b.trackedAt(0, cutAt);
      bar(`${label}: the other person does not go on looking at a frozen picture`, 'gone within 10 s', { ms: goneAt === null ? null : goneAt - cutAt }, goneAt !== null && goneAt - cutAt <= 10000);
      bar(`${label}: nothing reaches the page while it is cut`, '0 bytes of pictures from 5 s on', { down: arrivedInTheDark, toTheOther: stillDark.across - dark.across },
        arrivedInTheDark === 0);
      await post('/net/cut?media=false&signaling=false');
      const mendedAt = Date.now();
      if (said) await a.run('network', true);

      const limit = said ? 5000 : 10000;
      const arrived = { pictureAtFirst: null, voiceAtFirst: null, pictureAtSecond: null, voiceAtSecond: null };
      for (; Date.now() - mendedAt < 30000 && Object.values(arrived).includes(null); await sleep(150)) {
        for (const [one, which] of [[a, 'First'], [b, 'Second']]) {
          await one.collect();
          arrived[`pictureAt${which}`] ??= one.shown.video.find(p => p[0] > mendedAt)?.[0] ?? null;
          arrived[`voiceAt${which}`] ??= (await one.heard('remote', mendedAt + 200)).find(h => h[toneAt(VOICE)] > 300)?.[0] ?? null;
        }
      }
      const each = Object.fromEntries(Object.entries(arrived).map(([what, at]) => [what, at === null ? null : round(at - mendedAt, 0)]));
      const backMs = Object.values(each).includes(null) ? null : Math.max(...Object.values(each));
      const life = await a.run('life'), now = await status();
      const sameCall = now.first.id === life.pcId && now.completed === false && !life.marks.some(([, what]) => what === 'restarted');
      bar(`${label}: the same call goes on in the bridge, media both ways`, `within ${limit / 1000} s of the mend`,
        { backMs, each, sameCall, page: life.state, bridgeStopped: now.completed }, backMs !== null && backMs <= limit && sameCall);
      let previous = await bytes();
      const best = { up: 0, down: 0, across: 0 }, atMs = { up: null, down: null, across: null };
      const since = [];
      // Looked at for 20 s, so that a miss says whether the bitrate is late or stays away; what begins in the first 10 s counts.
      for (const from = Date.now(); backMs !== null && Date.now() - from < 20000;) {
        const counts = Date.now() - from < 10000;
        await sleep(1000);
        const next = await bytes();
        since.push(rate(previous, next, 'up'));
        for (const way of counts ? ['up', 'down', 'across'] : []) {
          const kbps = rate(previous, next, way);
          best[way] = Math.max(best[way], kbps);
          if (atMs[way] === null && kbps >= 0.9 * baseline[`${way}Kbps`]) atMs[way] = next.at - from;
        }
        previous = next;
      }
      bar(`${label}: the camera is at its bitrate again, through the bridge`, '90 % of what it was, within 10 s more', { baseline, best, afterMs: atMs },
        Object.values(atMs).every(v => v !== null));
      note(`${label}: kbit/s from the page, each second`, { begun, since });
    } finally {
      await post('/net/cut?media=false&signaling=false');
      await close();
    }
  }

  // A page that is away for 45 s from a bridge with a phone.
  async function phoneOutage() {
    await network();
    await post('/net/cut?media=false&signaling=false');
    const a = await side({ phone: true, endpoint: '/shaped/video/sharp/offer' });
    try {
      await timeUntil(async () => (await status()).bridged, 20000, 200);
      await sleep(5000);
      await post('/net/cut?media=true&signaling=true');
      await sleep(45000);
      const away = await status();
      bar('the phone is not hung up while the page is away', 'its call connected, the bridge running', { phone: away.second?.state, bridgeStopped: away.completed },
        away.second?.state === 'Connected' && away.completed === false);
      await post('/net/cut?media=false&signaling=false');
      const mendedAt = Date.now();
      await a.run('network', true);
      const atPhone = await timeUntil(async () => (await status()).phoneHeard.some(h => h[0] > mendedAt + 200 && h[1] >= 15 && h[2] > 1000), 20000, 150);
      const atPage = await timeUntil(async () => (await a.heard('remote', mendedAt + 200)).some(h => h[toneAt(PHONE)] > 300), 20000, 150);
      const ms = atPhone.ms === null || atPage.ms === null ? null : Date.now() - mendedAt;
      bar('the same call goes on with the phone, the voice both ways', 'within 5 s of the mend', { ms, page: (await a.run('life')).state }, ms !== null && ms <= 5000);
      await sleep(4000);
      const now = await status(), heard = now.phoneHeard.filter(h => h[0] > Date.now() - 3000);
      bar('the phone hears the page as before', '440 Hz at >= 15 dB', { medianSnrDb: round(median(heard.map(h => h[1])), 1), windows: heard.length },
        heard.length >= 5 && median(heard.map(h => h[1])) >= 15);
    } finally {
      await post('/net/cut?media=false&signaling=false');
      await a.close();
    }
  }

  return [
    ['b5', `bridge: ${Name} and ${Name}, all four media`, allFour],
    ['b7', `bridge: ${Name} with camera and a SIP phone`, phone],
    ['b8', 'bridge: the viewer asks for less, pauses, returns', wishes],
    ['b9', 'bridge: a camera off and on', offAndOn],
    ['b10', 'bridge: a message to one side', message],
    ['16b', '45 s without a network, in a bridge with a phone', phoneOutage],
    ['14b', '25 and 45 s without a network, in a bridge', outage],
  ];
}
