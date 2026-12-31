// Temporary: which canvas streams Safari sends, and which devices Chrome opens on the Mac.
import http from 'node:http';
const { launch } = await import(process.cwd() + '/dotnet/shared/test/HPD-RealtimeMedia/HPD.Media.WebRTC.BrowserHarness/ci/webdriver.mjs');
const name = process.argv[2], args = process.argv.slice(3);
const server = http.createServer((q, r) => { r.setHeader('content-type', q.url === '/w.js' ? 'text/javascript' : 'text/html'); r.end(q.url === '/w.js' ? worker : '<!doctype html><button id=b>x</button>'); });
const worker = `onmessage = async ({ data }) => { try {
  const g = new VideoTrackGenerator(); const w = g.writable.getWriter(); postMessage({ track: g.track }, [g.track]);
  const W = 640, H = 360, b = new Uint8Array(W * H * 3 / 2).fill(128); let n = 0;
  setInterval(() => { b.fill((n++ * 7) & 255, 0, W * 50); w.write(new VideoFrame(b, { format: 'I420', codedWidth: W, codedHeight: H, timestamp: performance.now() * 1000 })).catch(() => {}); }, 33);
} catch (e) { postMessage({ error: String(e) }); } };`;
await new Promise(r => server.listen(0, '127.0.0.1', r));
const b = await launch(name, { args });
const open = async () => { const p = await b.newPage(); await p.goto(`http://127.0.0.1:${server.address().port}/`); await p.click('#b'); return p; };
const canvasCase = async v => {
  const W = 640, H = 360; let track, timer, info = {};
  if (v.generator) {
    const w = new Worker('/w.js');
    const said = await new Promise(r => { w.onmessage = e => r(e.data); w.onerror = e => r({ error: e.message }); w.postMessage(1); });
    if (said.error) return said.error; track = said.track; window.w = w;
  } else {
    const c = document.createElement('canvas'); c.width = W; c.height = H;
    if (v.attached) { c.style.width = v.attached; document.body.prepend(c); }
    const x = c.getContext('2d', v.options); const image = x.createImageData(W, H); image.data.fill(255);
    let n = 0;
    const draw = () => { n++;
      if (v.fill) { x.fillStyle = `rgb(${n % 256},9,9)`; x.fillRect(0, 0, W, H); }
      else { for (let i = 0; i < W * 40; i++) image.data[4 * i] = n * 7; x.putImageData(image, 0, 0); if (v.touch) { x.fillStyle = `rgb(${n % 256},9,9)`; x.fillRect(0, 0, 1, 1); } }
      if (v.request) (v.later ? setTimeout(() => track.requestFrame()) : track.requestFrame());
    };
    if (!v.late) draw();
    track = c.captureStream(...v.rate === undefined ? [] : [v.rate]).getVideoTracks()[0];
    info.requestFrame = !!track.requestFrame;
    timer = setInterval(draw, 33);
  }
  const a = new RTCPeerConnection(), z = new RTCPeerConnection();
  a.onicecandidate = e => e.candidate && z.addIceCandidate(e.candidate); z.onicecandidate = e => e.candidate && a.addIceCandidate(e.candidate);
  a.addTrack(track, new MediaStream([track]));
  await a.setLocalDescription(); await z.setRemoteDescription(a.localDescription); await z.setLocalDescription(); await a.setRemoteDescription(z.localDescription);
  await new Promise(r => setTimeout(r, 3000));
  const all = [...(await a.getStats()).values()];
  const out = all.find(r => r.type === 'outbound-rtp'), src = all.find(r => r.type === 'media-source');
  clearInterval(timer); a.close(); z.close();
  return { encoded: out?.framesEncoded, source: src?.frames, width: out?.frameWidth, muted: track.muted, state: track.readyState, ...info };
};
const devices = async v => {
  const from = performance.now(); let audio;
  if (v.sound) { audio = new AudioContext(); await Promise.race([audio.resume(), new Promise(r => setTimeout(r, 3000))]); }
  const got = await Promise.race([navigator.mediaDevices.getUserMedia(v.ask).then(s => s.getTracks().map(t => t.kind + ' ' + t.label), e => String(e)), new Promise(r => setTimeout(() => r('HANGS'), 8000))]);
  return { got, ms: Math.round(performance.now() - from), sound: audio?.state, listed: await Promise.race([navigator.mediaDevices.enumerateDevices().then(d => d.map(x => x.kind + ' ' + x.label)), new Promise(r => setTimeout(() => r('HANGS'), 3000))]) };
};
const cases = name === 'safari' ? [
  { rate: 0, request: true, attached: '32px' }, { rate: 0, request: true, later: true, attached: '32px' }, { rate: 30, attached: '32px' }, { rate: 30 }, { attached: '32px' }, {}, { rate: 30, attached: '320px' },
  { rate: 30, fill: true }, { rate: 30, fill: true, attached: '32px' }, { rate: 0, request: true, fill: true }, { rate: 30, touch: true }, { rate: 30, late: true, attached: '32px' },
  { rate: 30, options: { willReadFrequently: true } }, { rate: 0, request: true, options: { willReadFrequently: true } }, { generator: true },
] : [{ ask: { video: true } }, { ask: { audio: true } }, { ask: { audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false } } }, { ask: { audio: true }, sound: true }];
for (const v of cases) {
  const p = await open();
  console.log(JSON.stringify(v), '->', JSON.stringify(await p.evaluate(name === 'safari' ? canvasCase : devices, v).catch(e => String(e))));
  await p.close().catch(() => {});
}
await Promise.race([b.quit(), new Promise(r => setTimeout(r, 5000))]); process.exit(0);
