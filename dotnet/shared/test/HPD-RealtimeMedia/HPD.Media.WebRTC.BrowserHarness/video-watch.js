// Reads what the server sends, track by track: every picture the browser decodes, compared with the one it says it is, and
// the tone in windows. A worker of video.html.

import { WIDTH, HEIGHT, TOP, render } from './source.js';

const now = () => performance.timeOrigin + performance.now();

function fit(samples, rate, frequency) {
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

async function read(readable, take) {
  const reader = readable.getReader();
  for (;;) {
    const { value, done } = await reader.read();
    if (done) return;
    try {
      await take(value);
    } finally {
      value.close();
    }
  }
}

// [arrival, number, PSNR, width, source, flash]
function watchVideo(kind, readable) {
  const expected = new Uint8Array(WIDTH * HEIGHT);
  let buffer = new Uint8Array(0);
  return read(readable, async frame => {
    const at = now();
    const size = frame.allocationSize();
    if (buffer.length < size) buffer = new Uint8Array(size);
    const [plane] = await frame.copyTo(buffer);
    const width = frame.visibleRect.width, height = frame.visibleRect.height;
    const sample = (x, y) => buffer[plane.offset + y * plane.stride + x];
    let bits = 0;
    for (let block = 0; block < 20; block++) bits = (bits << 1) | (sample(((2 * block + 1) * width / 40) | 0, height >> 3) > 128 ? 1 : 0);
    const source = bits >> 16, number = bits & 0xffff;
    let psnr = null;
    if (width === WIDTH && height === HEIGHT) {
      render(expected, source, number);
      // The levels as received, from the black and white of the number blocks (as Source.Psnr).
      let black = 0, white = 0, blacks = 0, whites = 0;
      for (let block = 0; block < 20; block++) {
        const x = (2 * block + 1) * 32;
        if (expected[(TOP / 2) * WIDTH + x] === 235) { white += sample(x, TOP / 2); whites++; }
        else { black += sample(x, TOP / 2); blacks++; }
      }
      const low = blacks ? black / blacks : 16, high = whites ? white / whites : 235;
      const level = Int16Array.from({ length: 256 }, (_, v) => Math.round(low + (v - 16) * (high - low) / 219));
      // Every third pixel of every third row, which does not line up with the 8- and 16-pixel blocks.
      let sum = 0, count = 0;
      for (let y = 0; y < HEIGHT; y += 3) {
        const from = plane.offset + y * plane.stride;
        for (let x = 0; x < WIDTH; x += 3, count++) {
          const difference = buffer[from + x] - level[expected[y * WIDTH + x]];
          sum += difference * difference;
        }
      }
      psnr = sum === 0 ? 99 : Math.round(1000 * Math.log10(255 * 255 * count / sum)) / 100;
    }
    const flash = sample((width * 1088 / WIDTH) | 0, (height * 450 / HEIGHT) | 0) > 128 ? 1 : 0;
    postMessage({ kind, record: [at, number, psnr, width, source, flash] });
  });
}

// 200 ms windows 100 ms apart: [arrival, SNR of 600 Hz, amplitude]; and when each sound that follows 300 ms of quiet begins.
function watchAudio(readable, beepsOnly) {
  let held = [], quiet = 0;
  return read(readable, data => {
    const at = now();
    const samples = new Float32Array(data.numberOfFrames);
    data.copyTo(samples, { planeIndex: 0, format: 'f32-planar' });
    const rate = data.sampleRate;
    samples.forEach((s, i) => {
      held.push(s);
      if (Math.abs(s) <= 0.1) { quiet++; return; }
      if (quiet > rate * 0.3) postMessage({ kind: beepsOnly ? 'ownBeep' : 'beep', record: at - (samples.length - i) * 1000 / rate });
      quiet = 0;
    });
    if (beepsOnly) {
      held = [];
      return;
    }
    while (held.length >= rate / 5) {
      const { snr, amplitude } = fit(held.slice(0, rate / 5), rate, 600);
      held = held.slice(rate / 10);
      postMessage({ kind: 'audio', record: [now(), Math.round(snr * 100) / 100, Math.round(amplitude * 32768)] });
    }
  });
}

onmessage = ({ data: { kind, readable } }) => {
  (kind === 'audio' || kind === 'ownAudio' ? watchAudio(readable, kind === 'ownAudio') : watchVideo(kind, readable)).catch(error => postMessage({ kind, error: String(error) }));
};
