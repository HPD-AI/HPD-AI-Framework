// The pictures of the video harness, as Source.cs makes them: a change here is a change there. The page draws them, and
// video-watch.js compares what it receives with them.

export const WIDTH = 1280, HEIGHT = 720, TOP = HEIGHT / 4;

const hash = (a, b, c, d) => {
  let x = Math.imul(a, 0x9E3779B1) ^ Math.imul(b, 0x85EBCA77) ^ Math.imul(c, 0xC2B2AE3D) ^ Math.imul(d, 0x27D4EB2F);
  x ^= x >>> 15; x = Math.imul(x, 0x2C1B3C6D); x ^= x >>> 12; x = Math.imul(x, 0x297A2D39); x ^= x >>> 15;
  return x >>> 0;
};
const row = new Uint8Array(WIDTH);
const noise = new Uint8Array(320);

/** Writes the luma of picture `number` of video `source`. */
export function render(luma, source, number) {
  const bits = (source << 16) | (number & 0xffff);
  for (let block = 0; block < 20; block++) row.fill(bits & (1 << (19 - block)) ? 235 : 16, block * 64, (block + 1) * 64);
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
  for (let by = 0; by < 40; by++) {
    for (let bx = 0; bx < 40; bx++) noise.fill(60 + (hash(source, number, bx, by) % 137), bx * 8, bx * 8 + 8);
    for (let y = 0; y < 8; y++) luma.set(noise, (360 + by * 8 + y) * WIDTH);
  }
  const flash = number % 30 < 3 ? 235 : 16;
  for (let y = 360; y < 540; y++) luma.fill(flash, y * WIDTH + 960, y * WIDTH + 1216);
}
