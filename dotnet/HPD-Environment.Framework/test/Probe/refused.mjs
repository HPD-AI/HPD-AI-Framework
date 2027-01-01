// Temporary: what MXC refused one program. node refused.mjs name program arguments...
import { spawnSync } from 'node:child_process'; import fs from 'node:fs';
const [name, ...rest] = process.argv.slice(2), f = (process.env.PROBE_FILES ? 'C:\\Users\\runneradmin\\probe-work\\c-' : 'C:\\probe-work\\c-') + name; fs.mkdirSync(f + '\\p', { recursive: true });
if (name.startsWith('firefox')) fs.writeFileSync(f + '\\p\\user.js', 'user_pref("browser.launcherProcess.enabled",false);user_pref("security.sandbox.content.level",0);user_pref("security.sandbox.gpu.level",0);user_pref("security.sandbox.socket.process.level",0);');
const from = Date.now(), r = spawnSync('C:\\Program Files\\probe\\probe.exe', ['mxc', process.env.PROBE_FILES ?? 'drive', f, '0', ...rest.map(a => a.replace('@', f))], { env: { ...process.env, ...(!process.env.QUIET && { PROBE_CAPTURE: '1' }), ...(name.endsWith('real') && { PROBE_HOME: 'real' }) }, encoding: 'utf8', timeout: 45000 });
console.log(`RESULT refused ${name}: ${Date.now() - from} ms, ended ${r.status} ${r.signal ?? ''} ${(r.stdout + r.stderr).replace(/\r?\n/g, ' | ').slice(0, 600)}`);
if (!process.env.QUIET) for (const x of fs.readdirSync('C:\\probe-work').filter(x => x.startsWith('c-' + name + '-refused'))) {
  const j = JSON.parse(fs.readFileSync('C:\\probe-work\\' + x, 'utf8')), list = Object.values(j).find(Array.isArray) ?? [];
  console.log('RESULT   summary ' + JSON.stringify(j.summary)); for (const l of new Set(list.map(d => JSON.stringify(d).slice(0, 260)))) if (!/\\\\Users\\\\|DnsPolicy/.test(l) || name !== 'chrome') console.log('RESULT   ' + l);
}
