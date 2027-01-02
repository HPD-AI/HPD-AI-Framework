// Reads what the server sends, track by track: every picture the browser decodes, compared with the one it says it is, and
// the tone in windows, the voice's and each side of the screen's sound. A worker of video.html. Where the browser gives a track's frames (MediaStreamTrackProcessor) they are
// read here; where it does not, the page sends what its element shows and what Web Audio hears.

import { WIDTH, HEIGHT, TOP, FLASH_X, FLASH_WIDTH, FLASH_HEIGHT, SERVER_SOUND, fit, render } from './source.js';

const now = () => performance.timeOrigin + performance.now();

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

// [arrival, number, PSNR, width, source, flash] of one picture, from its luma. `converted`: it went through the browser's colours,
// which may bend the greys between black and white (Safari's do); one curve through both, the same over the whole picture, is
// taken out. What a codec or a loss does to a picture is no such curve.
function videoJudge(kind, converted = false) {
  const expected = new Uint8Array(WIDTH * HEIGHT);
  return (at, buffer, offset, stride, width, height) => {
    const sample = (x, y) => buffer[offset + y * stride + x];
    let bits = 0;
    for (let block = 0; block < 20; block++) bits = (bits << 1) | (sample(((2 * block + 1) * width / 40) | 0, height >> 3) > 128 ? 1 : 0);
    const source = bits >> 16, number = bits & 0xffff;
    let psnr = null;
    if (width === WIDTH && height === HEIGHT) {
      render(expected, source, number);
      // The levels as received, from the black and white of the number blocks (as Source.Psnr).
      let black = 0, white = 0, blacks = 0, whites = 0;
      for (let block = 0; block < 20; block++) {
        const x = (2 * block + 1) * WIDTH / 40;
        if (expected[(TOP / 2) * WIDTH + x] === 235) { white += sample(x, TOP / 2); whites++; }
        else { black += sample(x, TOP / 2); blacks++; }
      }
      const low = blacks ? black / blacks : 16, high = whites ? white / whites : 235;
      const range = high - low;
      const share = v => (v - 16) / 219;
      let bend = 0;
      if (converted && range > 0) {
        let up = 0, down = 0;
        for (let y = TOP + 1; y < HEIGHT; y += 5) {
          for (let x = 1; x < WIDTH; x += 5) {
            const u = share(expected[y * WIDTH + x]), arch = u * (1 - u);
            up += arch * ((sample(x, y) - low) / range - u);
            down += arch * arch;
          }
        }
        bend = up / down;
      }
      const level = Int16Array.from({ length: 256 }, (_, v) => Math.round(low + range * (share(v) + bend * share(v) * (1 - share(v)))));
      // Every third pixel of every third row, which does not line up with the 8- and 16-pixel blocks.
      let sum = 0, count = 0;
      for (let y = 0; y < HEIGHT; y += 3) {
        const from = offset + y * stride;
        for (let x = 0; x < WIDTH; x += 3, count++) {
          const difference = buffer[from + x] - level[expected[y * WIDTH + x]];
          sum += difference * difference;
        }
      }
      psnr = sum === 0 ? 99 : Math.round(1000 * Math.log10(255 * 255 * count / sum)) / 100;
    }
    const flash = sample((width * (FLASH_X + FLASH_WIDTH / 2) / WIDTH) | 0, (height * (FLASH_HEIGHT * 2.5) / HEIGHT) | 0) > 128 ? 1 : 0;
    postMessage({ kind, record: [at, number, psnr, width, source, flash] });
  };
}

function watchVideo(kind, readable) {
  const judge = videoJudge(kind);
  let buffer = new Uint8Array(0);
  return read(readable, async frame => {
    const at = now();
    const size = frame.allocationSize();
    if (buffer.length < size) buffer = new Uint8Array(size);
    const [plane] = await frame.copyTo(buffer);
    judge(at, buffer, plane.offset, plane.stride, frame.visibleRect.width, frame.visibleRect.height);
  });
}

// A picture as an element showed it: its luma is computed from its colours; the levels are calibrated as any capture's are.
function pictureJudge(kind) {
  const judge = videoJudge(kind, true);
  let luma = new Uint8Array(0);
  return (at, { data, width, height }) => {
    if (luma.length < width * height) luma = new Uint8Array(width * height);
    for (let i = 0; i < width * height; i++) luma[i] = (77 * data[4 * i] + 150 * data[4 * i + 1] + 29 * data[4 * i + 2]) >> 8;
    judge(at, luma, 0, width, width, height);
  };
}

// A browser that keeps the sound in step with its sound card plays it a little faster or slower, unheard; against exactly
// 600 Hz that would count as noise (0.3 Hz is 19 dB). So a tone is looked for within 0.5 % of its frequency, to 0.05 Hz.
function tone(samples, rate, around = 600) {
  let low = around * 0.995, high = around * 1.005;
  while (high - low > 0.05) {
    const third = (high - low) / 3;
    if (fit(samples, rate, low + third).snr < fit(samples, rate, high - third).snr) low += third;
    else high -= third;
  }
  return { frequency: (low + high) / 2, ...fit(samples, rate, (low + high) / 2) };
}

// 200 ms windows 100 ms apart: [arrival, SNR of the 600 Hz tone, amplitude, frequency]; and when each sound that follows 300 ms of quiet begins.
function soundJudge(beepsOnly) {
  let held = [], quiet = 0;
  return (at, samples, rate) => {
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
      const window = held.slice(0, rate / 5);
      const { snr, amplitude, frequency } = tone(window, rate);
      held = held.slice(rate / 10);
      // And how much of the screen's sound is in the voice.
      const shared = Math.max(...SERVER_SOUND.map(hertz => fit(window, rate, hertz).amplitude));
      postMessage({ kind: 'audio', record: [now(), Math.round(snr * 100) / 100, Math.round(amplitude * 32768), Math.round(frequency * 100) / 100,
        Math.round(shared * 32768)] });
    }
  };
}

// The screen's sound, side by side: [arrival, SNR left, amplitude left, amplitude of the right's tone in the left, and the
// same of the right]; and when each louder stretch begins.
function sidesJudge() {
  const held = [[], []];
  let quiet = 0;
  return (at, channels, rate) => {
    for (let i = 0; i < channels[0].length; i++) {
      held[0].push(channels[0][i]);
      held[1].push(channels[1][i]);
      // Between the two levels, 0.15 and 0.45 of full.
      if (Math.max(Math.abs(channels[0][i]), Math.abs(channels[1][i])) <= 0.3) { quiet++; continue; }
      if (quiet > rate * 0.3) postMessage({ kind: 'screenBeep', record: at - (channels[0].length - i) * 1000 / rate });
      quiet = 0;
    }
    while (held[0].length >= rate / 5) {
      const record = [now()];
      for (const side of [0, 1]) {
        const window = held[side].slice(0, rate / 5);
        held[side] = held[side].slice(rate / 10);
        const own = tone(window, rate, SERVER_SOUND[side]);
        record.push(Math.round(own.snr * 100) / 100, Math.round(own.amplitude * 32768), Math.round(fit(window, rate, SERVER_SOUND[1 - side]).amplitude * 32768));
      }
      postMessage({ kind: 'screenAudio', record });
    }
  };
}

const judgeOf = kind => kind === 'screenAudio' ? sidesJudge() : soundJudge(kind === 'ownAudio');

/** One plane of a piece of sound; a sound with one channel has it on both sides. */
function channel(data, index) {
  const samples = new Float32Array(data.numberOfFrames);
  data.copyTo(samples, { planeIndex: Math.min(index, data.numberOfChannels - 1), format: 'f32-planar' });
  return samples;
}

function watchAudio(readable, kind) {
  const judge = judgeOf(kind);
  return read(readable, data => {
    const at = now();
    judge(at, kind === 'screenAudio' ? [channel(data, 0), channel(data, 1)] : channel(data, 0), data.sampleRate);
  });
}

const judges = new Map();

onmessage = ({ data: { kind, readable, picture, samples, rate, at } }) => {
  const isAudio = kind === 'audio' || kind === 'ownAudio' || kind === 'screenAudio';
  const failed = error => postMessage({ kind, error: String(error) });
  if (readable) {
    (isAudio ? watchAudio(readable, kind) : watchVideo(kind, readable)).catch(failed);
    return;
  }
  try {
    if (!judges.has(kind)) judges.set(kind, isAudio ? judgeOf(kind) : pictureJudge(kind));
    judges.get(kind)(at, isAudio ? samples : picture, rate);
  } catch (error) {
    failed(error);
  }
};
