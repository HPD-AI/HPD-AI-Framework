// Temporary (V-S6, Z0): asks a real browser, through WebDriver, what the design has to know.
import { spawn } from 'node:child_process';
import http from 'node:http';
const which = process.argv[2], port = 4999;
const page = http.createServer((q, r) => r.writeHead(200, { 'content-type': 'text/html' }).end('<!doctype html><title>probe</title><video id=v autoplay playsinline muted></video>')).listen(8123);
const driver = which === 'safari' ? spawn('safaridriver', ['-p', port]) : spawn('geckodriver', ['--port', port], { stdio: 'ignore' });
const wd = async (method, path, body) => {
  const r = await fetch(`http://localhost:${port}${path}`, { method, headers: { 'content-type': 'application/json' }, body: body && JSON.stringify(body), signal: AbortSignal.timeout(90000) });
  return (await r.json()).value;
};
for (let i = 0; i < 40; i++) { try { await wd('GET', '/status'); break; } catch { await new Promise(r => setTimeout(r, 500)); } }
const caps = which === 'safari'
  ? { browserName: 'safari', 'webkit:WebRTC': { DisableInsecureMediaCapture: true, DisableICECandidateFiltering: true } }
  : { browserName: 'firefox', 'moz:firefoxOptions': { args: ['-headless'], prefs: { 'media.navigator.streams.fake': true, 'media.navigator.permission.disabled': true, 'media.peerconnection.ice.obfuscate_host_addresses': false, 'media.peerconnection.ice.loopback': true, 'media.autoplay.default': 0 } } };
let s;
for (let i = 0; i < 3 && !s?.sessionId; i++) { try { s = await wd('POST', '/session', { capabilities: { alwaysMatch: caps } }); } catch (e) { s = { failed: String(e) }; } console.log('session', JSON.stringify(s).slice(0, 700)); }
if (!s?.sessionId) process.exit(1);
const S = `/session/${s.sessionId}`;
await wd('POST', S + '/timeouts', { script: 80000 });
await wd('POST', S + '/url', { url: 'http://localhost:8123/' });
const probe = async done => {
  const out = {}, wait = ms => new Promise(r => setTimeout(r, ms));
  const step = async (name, f) => { try { out[name] = await f(); } catch (e) { out[name] = 'FAILED ' + e; } };
  let media;
  await step('getUserMedia', async () => { media = await navigator.mediaDevices.getUserMedia({ audio: true, video: { width: 1280, height: 720 } }); return media.getTracks().map(t => t.kind + ' ' + JSON.stringify(t.getSettings())).join(' | ').slice(0, 400); });
  const track = () => media?.getVideoTracks()[0] ?? (() => { const c = document.createElement('canvas'); c.width = 1280; c.height = 720; const x = c.getContext('2d'); setInterval(() => { x.fillStyle = '#' + Math.floor(Math.random() * 4095).toString(16).padStart(3, '0'); x.fillRect(0, 0, 1280, 720); }, 40); return c.captureStream(25).getVideoTracks()[0]; })();
  const pair = async () => {
    const a = new RTCPeerConnection(), b = new RTCPeerConnection();
    a.onicecandidate = e => b.addIceCandidate(e.candidate).catch(() => {}); b.onicecandidate = e => a.addIceCandidate(e.candidate).catch(() => {});
    const go = async () => { await a.setLocalDescription(await a.createOffer()); await b.setRemoteDescription(a.localDescription); await b.setLocalDescription(await b.createAnswer()); await a.setRemoteDescription(b.localDescription); };
    const sent = async () => { let n = 0, f = 0; (await a.getStats()).forEach(r => { if (r.type === 'outbound-rtp' && (r.kind ?? r.mediaType) === 'video') { n += r.bytesSent; f += r.framesEncoded ?? 0; } }); return [n, f]; };
    return { a, b, go, sent };
  };
  await step('offer', async () => { const a = new RTCPeerConnection(); a.addTransceiver('video'); const d = (await a.createOffer()).sdp; a.close(); return d.split('\r\n').filter(l => /^a=(rtpmap|rtcp-fb|extmap|fmtp)/.test(l)).join('\n'); });
  await step('recvonlyOfferExtensions', async () => { const a = new RTCPeerConnection(); a.addTransceiver('video', { direction: 'recvonly' }); const d = (await a.createOffer()).sdp; a.close(); return d.split('\r\n').filter(l => /^a=(extmap|sctp)/.test(l)).join('\n'); });
  for (const id of [100, 1000]) await step('channel' + id, async () => {
    const p = await pair(); const x = p.a.createDataChannel('hpd', { negotiated: true, id }), y = p.b.createDataChannel('hpd', { negotiated: true, id });
    const got = new Promise(r => y.onmessage = e => r(e.data)); x.onopen = () => x.send('hello'); x.onerror = e => out['channelError' + id] = String(e.error ?? e);
    await p.go(); const r = await Promise.race([got, wait(6000).then(() => 'nothing, state ' + x.readyState)]); p.a.close(); p.b.close(); return r;
  });
  await step('activeFalse', async () => {
    const p = await pair(); const t = p.a.addTransceiver(track(), { direction: 'sendonly' }); await p.go(); await wait(4000); const r = [await p.sent()];
    const set = async f => { const q = t.sender.getParameters(); f(q.encodings[0]); await t.sender.setParameters(q); };
    await set(e => e.active = false); await wait(1000); r.push(await p.sent()); await wait(3000); r.push(await p.sent());
    await set(e => { e.active = true; e.scaleResolutionDownBy = 4; e.maxFramerate = 5; }); await wait(1500); r.push(await p.sent()); await wait(4000); r.push(await p.sent());
    let size; (await p.a.getStats()).forEach(x => { if (x.type === 'outbound-rtp' && (x.kind ?? x.mediaType) === 'video') size = [x.frameWidth, x.frameHeight, x.framesPerSecond]; });
    p.a.close(); p.b.close(); return { 'bytes, frames at 4 s, off+1, off+4, on+1.5, on+5.5 (scale 4, 5 fps)': r, size };
  });
  await step('inactiveFirst', async () => {
    const p = await pair(); p.a.addTransceiver('audio', { direction: 'recvonly' }); const t = p.a.addTransceiver('video', { direction: 'inactive' }); p.b.addTransceiver; await p.go(); await wait(1500);
    await t.sender.replaceTrack(track()); t.direction = 'sendonly'; await p.go(); await wait(4000); const r = await p.sent();
    const d = t.currentDirection; p.a.close(); p.b.close(); return { currentDirection: d, 'bytes, frames': r };
  });
  done(out);
};
try { const r = await wd('POST', S + '/execute/async', { script: `(${probe})(arguments[0])`, args: [] }); for (const [k, v] of Object.entries(r)) console.log('==', k, '\n' + (typeof v === 'string' ? v : JSON.stringify(v))); } catch (e) { console.log('probe failed', e); }
await wd('DELETE', S).catch(() => {}); driver.kill(); page.close(); process.exit(0);
