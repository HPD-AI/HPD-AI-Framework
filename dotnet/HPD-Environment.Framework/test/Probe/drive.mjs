// Temporary: runs outside, as the one who owns the machine. node drive.mjs tools|browsers
import { spawn } from 'node:child_process'; import http from 'node:http'; import net from 'node:net'; import fs from 'node:fs'; import { setTimeout as sleep } from 'node:timers/promises';
const probe = 'C:\\Program Files\\probe\\probe.exe', password = process.env.PROBE_PASSWORD;
const allowed = ['example.com', 'registry.npmjs.org', 'github.com', 'pypi.org', 'files.pythonhosted.org', 'api.nuget.org'];
const serve = () => http.createServer(async (q, r) => {
  const u = new URL(q.url, 'http://x'); if (!allowed.includes(u.hostname)) { r.writeHead(403); return r.end('refused'); }
  http.get(q.url, { headers: q.headers }, a => { r.writeHead(a.statusCode, a.headers); a.pipe(r); }).on('error', () => r.destroy());
}).on('connect', (q, s) => {
  const [h, p] = q.url.split(':'); s.on('error', () => {}); if (!allowed.includes(h)) return s.end('HTTP/1.1 403 Forbidden\r\n\r\n');
  s.on('close', () => o.destroy()); const o = net.connect(+p, h, () => { s.write('HTTP/1.1 200 OK\r\n\r\n'); o.pipe(s); s.pipe(o); }).on('error', () => s.destroy());
});
serve().listen(18080, '127.0.0.1'); serve().listen(60080, '127.0.0.1');
const other = net.createServer(s => { s.on('error', () => {}); s.end('secret'); }).listen(18099, '127.0.0.1'); // another program of this machine
let n = 0, srt;
const where = process.argv[3] ?? '', kind = where.split(' ')[0]; // srt, srt+loopback, mxc
const ours = /^(drive|narrow|home|parents)$/.test(kind), base = kind === 'home' || kind === 'parents' ? 'C:\\Users\\runneradmin\\probe-work' : 'C:\\probe-work';
if (/^(srt|mxc)/.test(kind)) {
  const config = { network: { allowedDomains: allowed, deniedDomains: [], ...(kind.includes('loopback') && { allowLocalBinding: true }), ...(process.argv[2] !== 'tools' && { httpProxyPort: 60080 }) }, filesystem: { denyRead: [], allowWrite: ['C:\\probe-work'], denyWrite: [] }, windows: { backend: kind === 'mxc' ? 'mxc' : 'srt-win', ...(kind !== 'mxc' && { srtWin: { path: 'C:\\srt\\node_modules\\@anthropic-ai\\sandbox-runtime\\vendor\\srt-win\\x64\\srt-win.exe' } }) } };
  fs.mkdirSync('C:\\probe-work', { recursive: true });
  try { srt = (await import('file:///C:/srt/node_modules/@anthropic-ai/sandbox-runtime/dist/index.js')).SandboxManager; await srt.initialize(config); console.log('RESULT ' + kind + ' initialized'); }
  catch (e) { console.log(`RESULT ${kind} DOES NOT START HERE: ${e.code ?? ''} ${e.message}`.replace(/\r?\n/g, ' | ').slice(0, 900)); process.exit(0); }
}
async function runSrt(f, program, args) {
  const line = `"${program}" ` + args.map(a => /[ &]/.test(a) ? `"${a}"` : a).join(' '); let c;
  if (kind === 'mxc') { const p = await srt.spawnSandboxed(line, { cwd: f }); c = { said: '', folder: f, kill: () => p.kill() }; for (const s of [p.stdout, p.stderr]) s?.on('data', d => c.said += d); p.wait().then(x => c.code = x.exitCode, e => { c.said += e.message; c.code = -1; }); return c; }
  const { argv, env } = await srt.wrapWithSandboxArgv(line, undefined, undefined, undefined, f);
  c = spawn(argv[0], argv.slice(1), { env, cwd: f, stdio: ['ignore', 'pipe', 'pipe'] }); c.said = ''; c.folder = f; for (const s of [c.stdout, c.stderr]) s.on('data', d => c.said += d); c.on('exit', x => c.code = x); return c;
}
function folder(account) { const f = `${base}\\${account}-${n++}`; fs.mkdirSync(f, { recursive: true }); return f; }
const grant = (f, account) => new Promise(ok => spawn('cmd', ['/d', '/c', `icacls ${f} /grant ${account}:(OI)(CI)M /q & icacls ${f} /setintegritylevel (OI)(CI)low /t /q`], { stdio: 'ignore' }).on('exit', ok));
async function run(account, token, program, args, at = 0) {
  if (ours) { const f = folder(account), c = spawn(probe, ['mxc', kind === 'home' ? 'drive' : kind, f, at, program, ...args], { stdio: ['ignore', 'pipe', 'pipe'] }); c.said = ''; c.folder = f; for (const s of [c.stdout, c.stderr]) s.on('data', d => c.said += d); c.on('exit', x => c.code = x); return c; }
  if (account === 'self') { const f = folder(account), c = spawn(program, args, { stdio: ['ignore', 'pipe', 'pipe'] }); c.said = ''; for (const s of [c.stdout, c.stderr]) s.on('data', d => c.said += d); c.on('exit', x => c.code = x); return c; }
  const f = folder(account); if (srt) return runSrt(f, program, args); await grant(f, account);
  const c = spawn(probe, ['as', account, password, f, token, program, ...args], { stdio: ['ignore', 'pipe', 'pipe'] }); c.said = ''; c.folder = f;
  for (const s of [c.stdout, c.stderr]) s.on('data', d => c.said += d);
  c.on('exit', x => c.code = x); return c;
}
const stop = c => new Promise(ok => c.code !== undefined ? ok() : !c.pid ? (c.kill?.(), ok()) : spawn('taskkill', ['/pid', c.pid, '/t', '/f'], { stdio: 'ignore' }).on('exit', ok));
globalThis.setTimeout(() => { console.log('RESULT stopped: out of time'); process.exit(0); }, 420000);
const part = process.argv[3]?.split(',');
const tail = s => s.replace(/\r?\n/g, ' | ').slice(-330);

if (process.argv[2] !== 'browsers') {
  const names = fs.readdirSync('C:\\Program Files\\probe').filter(x => x.endsWith('.cmd') && x.startsWith('page-') === (process.argv[2] === 'pages')).sort();
  const jobs = []; for (const [where, account] of [[kind, srt || ours ? kind : null], ['control', null], ['account', 'hpdstrict'], ['account+token', 'hpdstrict'], ['account+loopback', 'hpdloop']]) if (!part || part.includes(where)) for (const t of names) jobs.push([where, account, t]);
  await Promise.all((ours ? [0, 1] : [0, 1, 2, 3]).map(async () => { for (let j; j = jobs.shift();) {
    const [where, account, t] = j, file = 'C:\\Program Files\\probe\\' + t, from = Date.now(); let c;
    if (account) c = await run(account, where.includes('token') ? 'medium' : 'plain', 'C:\\Windows\\System32\\cmd.exe', ['/d', '/c', file]);
    else { c = spawn('cmd.exe', ['/d', '/c', file], { env: { ...process.env, TEMP: folder('control') } }); c.said = ''; for (const s of [c.stdout, c.stderr]) s.on('data', d => c.said += d); c.on('exit', x => c.code = x); }
    while (c.code === undefined && Date.now() - from < 30000) await sleep(100);
    const hangs = c.code === undefined; await stop(c); await sleep(100);
    console.log(`RESULT ${where} ${t.slice(0, -4)}: ${c.said.includes('PROBE-OK') ? 'works' : 'FAILS'}${hangs ? ' HANGS' : ''} (${Date.now() - from} ms) ${t.startsWith('dotnet') && !c.said.includes('PROBE-OK') ? c.said.replace(/\r?\n/g, ' | ').slice(0, 1000) : tail(c.said.replace('PROBE-OK', ''))}`);
  } }));
} else {
  const files = { shell: 'C:\\Program Files\\shell\\chrome-headless-shell.exe', chrome: 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', firefox: 'C:\\Program Files\\Mozilla Firefox\\firefox.exe', edge: 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe' };
  let port = 19200;
  async function one(name, window, account, token, own) {
    const label = `${name}${window ? ' window' : ''} ${account}/${token}${own ? '/own sandbox' : ''}`, at = port++, from = Date.now();
    const fox = name === 'firefox', f = `${base}\\${account}-${n}`, flags = [];
    if (fox) {
      const wait = run; var prefs = `user_pref("network.proxy.type",1);user_pref("network.proxy.http","127.0.0.1");user_pref("network.proxy.http_port",${srt ? 60080 : ours ? 28080 : 18080});user_pref("network.proxy.ssl","127.0.0.1");user_pref("network.proxy.ssl_port",${srt ? 60080 : ours ? 28080 : 18080});user_pref("network.trr.mode",5);user_pref("browser.startup.page",0);user_pref("browser.aboutwelcome.enabled",false);user_pref("browser.launcherProcess.enabled",false);user_pref("layers.gpu-process.enabled",false);user_pref("media.rdd-process.enabled",false);user_pref("network.process.enabled",false);user_pref("app.update.disabledForTesting",true);` + (own ? '' : 'user_pref("security.sandbox.content.level",0);user_pref("security.sandbox.gpu.level",0);user_pref("security.sandbox.socket.process.level",0);');
      fs.mkdirSync(f + '\\p', { recursive: true }); fs.writeFileSync(f + '\\p\\user.js', prefs);
      flags.push('--remote-debugging-port', ours ? at + 1000 : at, '--profile', f + '\\p', '--no-remote', ...(ours ? ['--remote-allow-hosts', '127.0.0.1'] : []), ...(window ? [] : ['--headless']));
    } else flags.push(`--remote-debugging-port=${ours ? at + 1000 : at}`, `--user-data-dir=${f}\\p`, '--proxy-server=http://127.0.0.1:' + (srt ? 60080 : ours ? 28080 : 18080), '--no-first-run', '--no-default-browser-check', '--disable-background-networking', '--disable-component-update', '--disable-sync', '--disable-breakpad', '--enable-logging=stderr', '--do-not-de-elevate', '--disable-features=DevToolsDebuggingRestrictions', ...(window ? [] : ['--headless=new', '--disable-gpu']), ...(own ? [] : ['--no-sandbox']));
    const c = await run(account, token, files[name], flags.map(String), at); let ws, out = [];
    try {
      let url = fox ? `ws://127.0.0.1:${at}/session` : null;
      for (;;) { if (Date.now() - from > 30000) throw new Error('never listened'); try { if (fox) { ws = new WebSocket(url); await new Promise((y, z) => { ws.onopen = y; ws.onerror = ws.onclose = z; }); } else url = (await (await fetch(`http://127.0.0.1:${at}/json/version`)).json()).webSocketDebuggerUrl; break; } catch { if (c.code !== undefined) throw new Error('ended with ' + c.code); await sleep(150); } }
      if (!fox) ws = new WebSocket(url); if (!fox) await new Promise((y, z) => { ws.onopen = y; ws.onerror = () => z(new Error('no websocket')); });
      let id = 0; const open = new Map(); ws.onmessage = m => { m = JSON.parse(m.data); const o = open.get(m.id); if (o) { open.delete(m.id); m.error ? o[1](new Error(JSON.stringify(m.error).slice(0, 200) + (m.message ?? ''))) : o[0](m.result); } };
      const ask = (method, params = {}, sessionId) => Promise.race([new Promise((y, z) => { open.set(++id, [y, z]); ws.send(JSON.stringify({ id, method, params, ...(sessionId && { sessionId }) })); }), sleep(20000, null, { ref: false }).then(() => { throw new Error('no answer to ' + method); })]);
      let go, js;
      if (fox) { await ask('session.new', { capabilities: {} }); const t = (await ask('browsingContext.create', { type: 'tab' })).context; go = u => ask('browsingContext.navigate', { context: t, url: u, wait: 'complete' }); js = async e => (await ask('script.evaluate', { expression: e, target: { context: t }, awaitPromise: true })).result?.value; }
      else { const t = (await ask('Target.createTarget', { url: 'about:blank' })).targetId; const s = (await ask('Target.attachToTarget', { targetId: t, flatten: true })).sessionId; go = async u => { await ask('Page.navigate', { url: u }, s); await sleep(2500); }; js = async e => (await ask('Runtime.evaluate', { expression: e, awaitPromise: true, returnByValue: true }, s)).result?.value; }
      await go('https://example.com/'); out.push('allowed site: ' + await js('document.title')); out.push('frame ' + await js('outerHeight-innerHeight'));
      out.push('blocked fetch: ' + await js("fetch('https://www.iana.org/',{mode:'no-cors'}).then(()=>'REACHED',()=>'refused')"));
      if (!fox) { await go('chrome://sandbox/'); out.push('chrome://sandbox ' + String(await js('document.body.innerText')).replace(/\s+/g, ' ').slice(0, 260)); }
      console.log(`RESULT ${label}: works (${Date.now() - from} ms) ${out.join('; ')}`);
    } catch (e) { console.log(`RESULT ${label}: FAILS ${e.message} (${Date.now() - from} ms) ${out.join('; ')} ## profile: ${fs.existsSync(f + '\\p') ? fs.readdirSync(f + '\\p').slice(0, 6) : 'none'} ## ${c.said.replace(/\r?\n/g, ' | ').slice(0, 500)} ... ${tail(c.said)}`); }
    ws?.close(); await stop(c); await sleep(300);
  }
  for (const [account, token] of [...(srt || ours ? [[kind, 'theirs']] : []), ['self', 'plain'], ['hpdstrict', 'plain'], ['hpdstrict', 'medium']]) if (srt || ours ? account === kind : !part || part.includes(account + '/' + token))
    for (const name of (process.argv[4] ?? 'chrome,edge,firefox').split(',')) for (const window of [false, true]) { await one(name, window, account, token, true); if ((token === 'medium' || token === 'theirs')) await one(name, window, account, token, false); }
}
process.exit(0);
