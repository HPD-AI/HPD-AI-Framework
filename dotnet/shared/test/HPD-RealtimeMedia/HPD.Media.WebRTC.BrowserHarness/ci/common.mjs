// What the harness's acceptance scripts share: the harness process, the bars and the summary, and what the machine did meanwhile
// (its load, the stalls of HPD's process and of the browser's page, and the wait for a quiet machine).

import { execFile, spawn } from 'node:child_process';
import { createServer } from 'node:net';
import { appendFileSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { cpus, loadavg, networkInterfaces } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

export const here = dirname(fileURLToPath(import.meta.url));
export const option = (name, env, fallback) => {
  const i = process.argv.indexOf('--' + name);
  return i >= 0 && process.argv[i + 1] !== undefined ? process.argv[i + 1] : (env && process.env[env]) || fallback;
};
export const outDir = resolve(option('out', 'INTEROP_OUT', join(here, 'out')));
export const lan = Object.values(networkInterfaces()).flat().find(i => i.family === 'IPv4' && !i.internal)?.address;
export const address = option('address', undefined, lan ?? '127.0.0.1');
export const harnessDll = option('harness-dll', 'HARNESS_DLL', join(here, '..', 'bin', 'Release', 'net10.0', 'HPD.Media.WebRTC.BrowserHarness.dll'));

export const sleep = ms => new Promise(r => setTimeout(r, ms));
export const round = (v, d = 1) => (typeof v === 'number' && Number.isFinite(v)) ? Math.round(v * 10 ** d) / 10 ** d : v ?? null;
export const median = values => { const s = [...values].sort((a, b) => a - b); return s.length ? s[s.length >> 1] : null; };
export const freePort = () => new Promise((res, rej) => {
  const s = createServer();
  s.once('error', rej);
  s.listen(0, '127.0.0.1', () => { const { port } = s.address(); s.close(() => res(port)); });
});

/** Polls until `check` says something, and returns it with the milliseconds it took; null after `limitMs`. */
export async function timeUntil(check, limitMs = 5000, everyMs = 50) {
  const started = Date.now();
  while (Date.now() - started < limitMs) {
    const value = await check();
    if (value) return { ms: Date.now() - started, value };
    await sleep(everyMs);
  }
  return { ms: null, value: null };
}

// ---- the machine ----
const cpuTimes = () => cpus().reduce((sum, c) => ({ idle: sum.idle + c.times.idle, all: sum.all + Object.values(c.times).reduce((a, b) => a + b, 0) }), { idle: 0, all: 0 });
function loadSince(before) {
  const after = cpuTimes();
  return { cpus: cpus().length, loadAverage1m: round(loadavg()[0], 2), busyPercent: round(100 * (1 - (after.idle - before.idle) / Math.max(1, after.all - before.all)), 0) };
}
// The processor time of every program so far, in seconds, by process ID: Mac prints m:ss.cc, Linux [d-]hh:mm:ss.
const programs = () => new Promise(done => execFile('ps', ['-Ao', 'pid=,time=,args='], { maxBuffer: 1 << 24 }, (error, lines) => done(new Map(error ? [] : lines.split('\n').flatMap(line => {
  const [, pid, days, time, args] = /^\s*(\d+)\s+(?:(\d+)-)?([\d:.]+)\s+(.*)$/.exec(line) ?? [];
  if (!pid) return [];
  // Its name, and which of a browser's or of dotnet's programs it is; never its arguments, which may hold a token.
  const kind = / --type=([\w-]+)/.exec(args)?.[1] ?? /([\w.-]+)\.dll\b/.exec(args)?.[1] ?? '';
  const name = args.replace(/ -.*$/, '').split('/').at(-1).split(' ')[0];
  return [[pid, { name: kind ? `${name} ${kind}` : name, seconds: time.split(':').reduce((sum, part) => sum * 60 + Number(part), 0) + 86400 * Number(days ?? 0) }]];
})))));
// What each program used between two looks, in percent of one processor, the busiest first; the same kinds together.
const busiest = (before, after, seconds) => {
  const used = new Map();
  for (const [pid, { name, seconds: total }] of after) used.set(name, (used.get(name) ?? 0) + total - (before.get(pid)?.seconds ?? 0));
  return [...used].filter(([, s]) => s > 0).sort((a, b) => b[1] - a[1]).slice(0, 10).map(([name, s]) => `${round(100 * s / seconds, 0)} ${name}`).join(', ');
};
// What the machine under a virtual one took from it (Linux only), in ticks of all processors.
const stolen = () => { try { return Number(readFileSync('/proc/stat', 'utf8').split('\n')[0].split(/\s+/)[8]); } catch { return null; } };

// A Mac runner is often busy with programs of its own when a path starts. Each path waits, up to this limit, for two seconds in
// which the processors are no more than a quarter busy; what it found is printed either way, and no bar depends on it.
const QUIET_BUSY_PERCENT = 25;
const quietLimit = Number(option('quiet-wait', 'QUIET_WAIT', process.platform === 'darwin' ? '60' : '0'));
export async function waitForQuiet(limitSeconds = quietLimit) {
  if (!(limitSeconds > 0)) return null;
  const started = Date.now();
  let load, was, is;
  do {
    const before = cpuTimes();
    was = await programs();
    await sleep(2000);
    is = await programs();
    load = loadSince(before);
  } while (load.busyPercent > QUIET_BUSY_PERCENT && Date.now() - started < limitSeconds * 1000);
  const result = { waitedSeconds: round((Date.now() - started) / 1000, 0), quiet: load.busyPercent <= QUIET_BUSY_PERCENT, ...load };
  if (!result.quiet) result.busiest = busiest(was, is, 2);
  console.log(`      machine ${result.quiet ? 'quiet' : 'still busy'}: ${JSON.stringify(result)}`);
  return result;
}

// ---- stalls of the browser's page ----

// A worker that sleeps 5 ms at a time and says when it woke 20 ms late or more, as Stalls.cs does in HPD's process.
export const watchStalls = `(() => {
  if (window.__stalls) return;
  window.__stalls = [];
  const code = 'let last = performance.now(); const tick = () => { const now = performance.now(); if (now - last >= 25) postMessage([Math.round(performance.timeOrigin + now), Math.round(now - last)]); last = now; setTimeout(tick, 5); }; tick();';
  new Worker(URL.createObjectURL(new Blob([code], { type: 'text/javascript' }))).onmessage = e => window.__stalls.push(e.data);
})()`;

// ---- results ----
export const paths = [];
let current = null;
export const currentPath = () => current;
// Why a path, or a bar of it, cannot run here, or null: asked with the path's id and the bar's name (none for the whole path).
let cannotRun = () => null;
export const setCannotRun = why => cannotRun = why;
/** A number against its bar. One that cannot run here is reported as not run, with what was measured, and never as passed. */
export function bar(name, limit, measured, pass) {
  const why = cannotRun(current.id, name);
  if (why) {
    current.notRun.push({ name, bar: limit, measured, reason: why });
    console.log(`SKIP  ${current.id}  ${name}: not run, ${why}`);
    return;
  }
  current.bars.push({ name, bar: limit, measured, pass: !!pass });
  console.log(`${pass ? 'PASS' : 'MISS'}  ${current.id}  ${name}: ${JSON.stringify(measured)}  (bar: ${limit})`);
}
/** A number without a bar. */
export function note(name, value) {
  current.numbers[name] = value;
  console.log(`      ${current.id}  ${name}: ${JSON.stringify(value)}`);
}
/** Stalls of a page that is about to close: [Unix ms, how long] each. */
export function pageStalls(stalls) {
  current?.browserStalls.push(...stalls ?? []);
}

const summarised = (stalls, from) => ({ count: stalls.length, longestMs: Math.max(0, ...stalls.map(s => s[1])),
  // [seconds into the path, ms] of the longest ones.
  longest: [...stalls].sort((a, b) => b[1] - a[1]).slice(0, 12).sort((a, b) => a[0] - b[0]).map(([at, ms]) => [round((at - from) / 1000, 1), ms]) });

/** Runs one path: its bars and numbers, the load, and the stalls of HPD's process and of the browser's page beside them. */
export async function runPath(id, title, path) {
  const why = cannotRun(id);
  if (why) {
    paths.push({ id, title, bars: [], notRun: [{ name: 'the whole path', reason: why }], numbers: {}, seconds: 0 });
    console.log(`SKIP  ${id}  ${title}: not run, ${why}`);
    return;
  }
  const quiet = await waitForQuiet();
  current = { id, title, bars: [], notRun: [], numbers: {}, browserStalls: [] };
  paths.push(current);
  if (quiet) current.numbers['wait for a quiet machine'] = quiet;
  const before = cpuTimes(), programsBefore = await programs(), stolenBefore = stolen();
  const started = Date.now();
  current.startedAt = started;
  // Which programs the processor goes to, for reading a miss: it may be none of ours. Every 5 s, because a program that has ended
  // is not listed any more: what it used until the last look counts.
  const seen = new Map();
  const look = async () => { for (const [pid, program] of await programs()) seen.set(pid, program); };
  const looking = setInterval(look, 5000);
  try {
    await path();
  } catch (error) {
    bar('the path ran', 'no error', { error: String(error.message ?? error).slice(0, 400) }, false);
  }
  clearInterval(looking);
  await look();
  const stalls = harness ? await (await fetch(`${harness.base}/stalls?from=${started}`)).json().catch(() => null) : null;
  const hpd = summarised(stalls ?? [], started), browser = summarised(current.browserStalls, started);
  note('stalls of the HPD process', stalls === null ? null : hpd);
  note('stalls of the browser page', browser);
  delete current.browserStalls;
  // A miss beside a stall says so; it is still a miss. 40 ms of standing still is enough to conceal sound.
  if (Math.max(hpd.longestMs, browser.longestMs) >= 40) {
    for (const miss of current.bars.filter(b => !b.pass)) {
      miss.stalls = `HPD stood still ${hpd.count} times (longest ${hpd.longestMs} ms), the page ${browser.count} times (longest ${browser.longestMs} ms)`;
    }
  }
  current.seconds = round((Date.now() - started) / 1000, 0);
  current.load = { ...loadSince(before), busiest: busiest(programsBefore, seen, (Date.now() - started) / 1000) };
  // 100 ticks a second on each processor.
  if (stolenBefore !== null) current.load.stolenPercent = round((stolen() - stolenBefore) / ((Date.now() - started) / 1000) / cpus().length, 1);
  console.log(`      ${id}  load ${JSON.stringify(current.load)}, ${current.seconds} s`);
}

/** Writes `name`.json and `name`.md, appends the Markdown to the step summary, and returns the exit code. */
export function summarise(name, title, { browser, started, fatal, extra = {} }) {
  const bars = paths.flatMap(p => p.bars);
  const missed = bars.filter(b => !b.pass).length;
  const notRun = paths.reduce((count, p) => count + p.notRun.length, 0);
  const summary = { when: new Date().toISOString(), browser, address, ...extra, seconds: round((Date.now() - started) / 1000, 0), fatal,
    passed: bars.length - missed, missed, notRun, paths, harnessLogTail: fatal ? harness?.log.slice(-20) : undefined };
  mkdirSync(outDir, { recursive: true });
  writeFileSync(join(outDir, `${name}.json`), JSON.stringify(summary, null, 1));
  if (harness) writeFileSync(join(outDir, `${name}.harness.log`), harness.log.join('\n') + '\n');
  const cell = value => JSON.stringify(value ?? null).replace(/\|/g, '/');
  const markdown = [`## ${title} (${browser ?? 'no browser'}): ${summary.passed} bars passed, ${missed} missed, ${notRun} not run, ${summary.seconds} s`,
    ...(extra.size ? ['', `Pictures of ${extra.size}. What the page found the browser to have: \`${JSON.stringify(extra.features)}\``] : []),
    ...paths.flatMap(p => ['', `### Path ${p.id}: ${p.title}${p.load ? ` (load ${p.load.loadAverage1m}, CPU ${p.load.busyPercent} % of ${p.load.cpus}, ${p.seconds} s)` : ''}`, '',
      '| what | bar | measured | result |', '|---|---|---|---|',
      ...p.bars.map(b => `| ${b.name} | ${b.bar} | \`${cell(b.measured)}\` | ${b.pass ? 'pass' : `**MISS**${b.stalls ? ` (${b.stalls})` : ''}`} |`),
      ...p.notRun.map(b => `| ${b.name} | ${b.bar ?? ''} | ${b.measured === undefined ? '' : `\`${cell(b.measured)}\``} | not run: ${b.reason} |`),
      ...Object.entries(p.numbers).map(([key, value]) => `| ${key} | | \`${cell(value)}\` | |`)]),
    ...(fatal ? ['', `**Run error:** ${fatal}`] : [])].join('\n');
  writeFileSync(join(outDir, `${name}.md`), markdown + '\n');
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, markdown + '\n');
  console.log(`\n${summary.passed} bars passed, ${missed} missed, ${notRun} not run${fatal ? ', run error' : ''}; ${summary.seconds} s; summary in ${outDir}`);
  return missed > 0 || fatal || bars.length === 0 ? 1 : 0;
}

// ---- the harness process ----
let harness = null;
process.on('exit', () => { try { harness?.process.kill('SIGKILL'); } catch { /* gone */ } });

/** Starts the harness on a free port and waits for it; its output is kept, the last 2000 lines, and written beside the summary. */
export async function startHarness(extra = []) {
  if (!existsSync(harnessDll)) throw new Error(`harness not built: ${harnessDll}`);
  const port = await freePort();
  const libopus = option('libopus', 'HPD_LIBOPUS_PATH', undefined);
  const args = [harnessDll, '--port', String(port), '--address', address, '--Logging:LogLevel:Microsoft.AspNetCore=Warning', ...libopus ? ['--libopus', libopus] : [], ...extra];
  const child = spawn('dotnet', args, { stdio: ['ignore', 'pipe', 'pipe'], cwd: dirname(harnessDll) });
  const log = [];
  const keep = chunk => { log.push(...chunk.toString().split('\n').filter(Boolean)); if (log.length > 2000) log.splice(0, log.length - 2000); };
  child.stdout.on('data', keep);
  child.stderr.on('data', keep);
  // By address: from the second page or so that Firefox 161 opens at `localhost`, it offers no candidate.
  harness = { process: child, log, base: `http://127.0.0.1:${port}`, stop: () => child.kill('SIGTERM') };
  for (let i = 0; i < 300; i++) {
    if (child.exitCode !== null) throw new Error(`harness exited with ${child.exitCode}: ${log.slice(-5).join(' | ')}`);
    try { if ((await fetch(`${harness.base}/status`)).ok) return harness; } catch { /* not listening yet */ }
    await sleep(100);
  }
  throw new Error('harness did not start listening');
}

export async function post(url) {
  const response = await fetch(harness.base + url, { method: 'POST' });
  if (!response.ok) throw new Error(`POST ${url}: ${response.status}`);
  return response.json();
}

// server pictures: [at, number, psnr, width, captureMs, flash, source]; page pictures: [at, number, psnr, width, source, flash].
export const psnrOf = pictures => {
  const all = pictures.map(p => p[2]).filter(v => v !== null).sort((a, b) => a - b);
  return { pictures: pictures.length, compared: all.length, otherSize: pictures.length - all.length, min: all[0] ?? null, p5: all[Math.floor(all.length / 20)] ?? null, median: median(all) };
};
export const longestGap = times => times.slice(1).reduce((most, t, i) => Math.max(most, t - times[i]), 0);
