// The pictures of the video harness, as Source.cs makes them: a change here is a change there. The pages draw them, and
// video-watch.js compares what it receives with them. Below them, what the pages share to send and to listen.

// The size is the harness's (--size), which makes its own pictures at it.
import { WIDTH, HEIGHT } from './size.js';

export { WIDTH, HEIGHT };
export const TOP = HEIGHT / 4;
// Where the noise field and the flash square lie, by the size of the picture: the same share of it at every size.
const SCALE = WIDTH / 1280;
const FIELD = 320 * SCALE, FIELD_TOP = 360 * SCALE;
export const FLASH_X = 960 * SCALE, FLASH_WIDTH = 256 * SCALE, FLASH_HEIGHT = 180 * SCALE;

const hash = (a, b, c, d) => {
  let x = Math.imul(a, 0x9E3779B1) ^ Math.imul(b, 0x85EBCA77) ^ Math.imul(c, 0xC2B2AE3D) ^ Math.imul(d, 0x27D4EB2F);
  x ^= x >>> 15; x = Math.imul(x, 0x2C1B3C6D); x ^= x >>> 12; x = Math.imul(x, 0x297A2D39); x ^= x >>> 15;
  return x >>> 0;
};
const row = new Uint8Array(WIDTH);
const noise = new Uint8Array(FIELD);

/** Writes the luma of picture `number` of video `source`. */
export function render(luma, source, number) {
  const bits = (source << 16) | (number & 0xffff);
  for (let block = 0; block < 20; block++) row.fill(bits & (1 << (19 - block)) ? 235 : 16, block * WIDTH / 20, (block + 1) * WIDTH / 20);
  for (let y = 0; y < TOP; y++) luma.set(row, y * WIDTH);
  let tileRow = -1;
  for (let y = TOP; y < HEIGHT; y++) {
    const ty = ((y + number) >> 4) & 127;
    if (ty !== tileRow) {
      tileRow = ty;
      for (let x = 0; x < WIDTH;) {
        const shifted = x + 3 * number;
        const run = Math.min(16 - (shifted & 15), WIDTH - x);
        row.fill(70 + (hash(7, source, (shifted >> 4) & 127, ty) % 111), x, x + run);
        x += run;
      }
    }
    luma.set(row, y * WIDTH);
  }
  for (let by = 0; by < FIELD / 8; by++) {
    for (let bx = 0; bx < FIELD / 8; bx++) noise.fill(60 + (hash(source, number, bx, by) % 137), bx * 8, bx * 8 + 8);
    for (let y = 0; y < 8; y++) luma.set(noise, (FIELD_TOP + by * 8 + y) * WIDTH);
  }
  const flash = number % 30 < 3 ? 235 : 16;
  for (let y = FIELD_TOP; y < FIELD_TOP + FLASH_HEIGHT; y++) luma.fill(flash, y * WIDTH + FLASH_X, y * WIDTH + FLASH_X + FLASH_WIDTH);
}

// The tones of a shared screen's sound, left and right, as the page sends it and as HPD plays it (VideoProbe.cs: a change
// here is a change there). Apart from each other and from the voices (440 and 600 Hz).
export const PAGE_SOUND = [700, 1100], SERVER_SOUND = [800, 1300];

/**
 * The two tones, one on each side, into `to`, at 0.15 of full; `beep()` has them at 0.45 for the next 100 ms, which is what a
 * flash of the picture is measured against.
 */
export function sides(context, [left, right], to) {
  const merger = new ChannelMergerNode(context, { numberOfInputs: 2 });
  const volume = new GainNode(context, { gain: 0.15 });
  [left, right].forEach((frequency, side) => {
    const oscillator = new OscillatorNode(context, { frequency });
    oscillator.connect(merger, 0, side);
    oscillator.start();
  });
  merger.connect(volume).connect(to);
  return {
    beep() {
      volume.gain.setValueAtTime(0.45, context.currentTime);
      volume.gain.setValueAtTime(0.15, context.currentTime + 0.1);
    },
  };
}

// A source that is stopped and made again goes on counting, so that a number going back is a fault.
const numbers = {};

/**
 * Notes, for each connection this page makes from now on, why it is not there 6 s after it knows the other side: its states, its
 * candidates and what became of their pairs. No credentials.
 */
export function explainConnections() {
  const notes = window.__connections = [];
  window.RTCPeerConnection = class extends RTCPeerConnection {
    constructor(...args) {
      super(...args);
      const states = [];
      const said = () => states.push(`${Math.round(performance.now())} ${this.iceGatheringState}/${this.iceConnectionState}/${this.connectionState}`);
      for (const type of ['icegatheringstatechange', 'iceconnectionstatechange', 'connectionstatechange']) this.addEventListener(type, said);
      this.addEventListener('signalingstatechange', () => {
        if (this.signalingState === 'stable') setTimeout(() => explain().catch(error => notes.push(String(error))), 6000);
      });
      const explain = async () => {
        if (['connected', 'closed'].includes(this.connectionState)) return;
        const all = [...(await this.getStats()).values()];
        const named = new Map(all.filter(r => /-candidate$/.test(r.type)).map(r => [r.id, `${r.candidateType} ${r.protocol} ${r.address}:${r.port}`]));
        notes.push({
          states, candidates: [...named.values()],
          pairs: all.filter(r => r.type === 'candidate-pair').map(r => [named.get(r.localCandidateId), named.get(r.remoteCandidateId), r.state,
            { sent: r.requestsSent, answered: r.responsesReceived, bytesSent: r.bytesSent, bytesReceived: r.bytesReceived }]),
          dtls: all.filter(r => r.type === 'transport').map(r => r.dtlsState),
          remote: (this.remoteDescription?.sdp ?? '').split('\r\n').filter(line => /^a=(candidate|setup|ice-options|ice-lite)/.test(line)),
        });
      };
    }
  };
}

/** A canvas stream of video `source`, thirty pictures a second; `drawn` hears each number as it is drawn. */
export function pattern(source, drawn = () => {}) {
  const canvas = document.createElement('canvas');
  canvas.width = WIDTH;
  canvas.height = HEIGHT;
  // Kept in memory: of a canvas that the graphics process draws, Safari sends no picture.
  const context = canvas.getContext('2d', { willReadFrequently: true });
  const image = context.createImageData(WIDTH, HEIGHT);
  const pixels = new Uint32Array(image.data.buffer);
  const luma = new Uint8Array(WIDTH * HEIGHT);
  // A picture is taken when one has been drawn, where the browser can be told so (on the track, or on the stream).
  let stream = canvas.captureStream(0);
  let track = stream.getVideoTracks()[0];
  const taker = track.requestFrame ? track : stream.requestFrame ? stream : null;
  if (!taker) {
    stream = canvas.captureStream(30);
    track = stream.getVideoTracks()[0];
  }
  let timer, running = true;
  const start = performance.now();
  let count = 0;
  const draw = () => {
    const number = numbers[source] = (numbers[source] ?? 0) + 1;
    render(luma, source, number);
    for (let i = 0; i < pixels.length; i++) pixels[i] = 0xff000000 | (luma[i] * 0x10101);
    context.putImageData(image, 0, 0);
    taker?.requestFrame();
    drawn(number);
    // Thirty a second by the clock; a picture that is late is not made up for.
    count = Math.max(count + 1, Math.floor((performance.now() - start) * 30 / 1000) + 1);
    if (running) timer = setTimeout(draw, Math.max(0, start + count * 1000 / 30 - performance.now()));
  };
  draw();
  return { stream, canvas, written: () => numbers[source], stop: () => { running = false; clearTimeout(timer); } };
}

/** The SNR (dB) of the samples against their best sine at `frequency` plus DC, and its amplitude (as SipBridge.SineSnr). */
export function fit(samples, rate, frequency) {
  let ss = 0, cc = 0, sc = 0, s1 = 0, c1 = 0, ys = 0, yc = 0, y1 = 0;
  const n = samples.length, w = 2 * Math.PI * frequency / rate;
  for (let i = 0; i < n; i++) {
    const s = Math.sin(w * i), c = Math.cos(w * i), y = samples[i];
    ss += s * s; cc += c * c; sc += s * c; s1 += s; c1 += c; ys += y * s; yc += y * c; y1 += y;
  }
  const m = [[ss, sc, s1, ys], [sc, cc, c1, yc], [s1, c1, n, y1]];
  for (let col = 0; col < 3; col++) {
    for (let r = col + 1; r < 3; r++) {
      const factor = m[r][col] / m[col][col];
      for (let k = col; k < 4; k++) m[r][k] -= factor * m[col][k];
    }
  }
  const x = [0, 0, 0];
  for (let r = 2; r >= 0; r--) {
    let sum = m[r][3];
    for (let k = r + 1; k < 3; k++) sum -= m[r][k] * x[k];
    x[r] = sum / m[r][r];
  }
  let signal = 0, noise = 0;
  for (let i = 0; i < n; i++) {
    const value = x[0] * Math.sin(w * i) + x[1] * Math.cos(w * i);
    signal += value * value;
    noise += (samples[i] - value - x[2]) ** 2;
  }
  return { snr: 10 * Math.log10(signal / Math.max(noise, 1e-18)), amplitude: Math.hypot(x[0], x[1]) };
}
