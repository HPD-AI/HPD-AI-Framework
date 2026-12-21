// Hand-written runtime tests against a scripted peer connection and server.
import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import { RealtimeCall, RealtimeMediaError } from '../dist/index.js';
import { FakePeerConnection, FakeStream, answeringServer, fakeServer, tick } from './fake-webrtc.mjs';

globalThis.MediaStream = FakeStream;

function options(server, extra = {}) {
  return {
    endpoint: '/offer',
    fetch: server.fetch,
    microphone: false,
    gatheringTimeoutMs: 50,
    reconnect: false,
    createPeerConnection: configuration => new FakePeerConnection(configuration),
    ...extra,
  };
}

const pcs = () => FakePeerConnection.instances;
beforeEach(() => { FakePeerConnection.instances = []; });

test('connect posts the offer as pipecat JSON and applies the answer', async () => {
  const server = answeringServer('pc_1');
  const call = await RealtimeCall.connect(options(server, { iceServers: [{ urls: 'stun:stun.example' }] }));

  assert.equal(server.requests.length, 1);
  const [offer] = server.requests;
  assert.equal(offer.method, 'POST');
  assert.equal(offer.url, '/offer');
  assert.equal(offer.body.type, 'offer');
  assert.equal(offer.body.pc_id, null);
  assert.match(offer.body.sdp, /a=candidate:1 1 udp/);
  assert.equal(call.pcId, 'pc_1');
  assert.equal(pcs()[0].remoteDescription.type, 'answer');
  assert.deepEqual(pcs()[0].configuration.iceServers, [{ urls: 'stun:stun.example' }]);
  assert.equal(pcs()[0].transceivers[0].init.direction, 'recvonly');
  assert.equal(call.state, 'connecting');
});

test('candidates gathered into the offer are not trickled; later ones are, then the end marker', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server));
  const pc = pcs()[0];
  pc.candidate('candidate:2 1 udp 1686052607 203.0.113.5 40000 typ srflx raddr 0.0.0.0 rport 0');
  pc.candidate(null);
  await tick();
  await tick();

  const patches = server.requests.filter(request => request.method === 'PATCH');
  const sent = patches.flatMap(request => request.body.candidates);
  assert.ok(patches.every(request => request.body.pc_id === 'pc_test'));
  assert.deepEqual(sent, [
    { candidate: 'candidate:2 1 udp 1686052607 203.0.113.5 40000 typ srflx raddr 0.0.0.0 rport 0', sdp_mid: '0', sdp_mline_index: 0 },
    { candidate: '', sdp_mid: null, sdp_mline_index: null },
  ]);
});

test('a candidate found while the offer is in flight is queued and sent after the answer', async () => {
  const server = fakeServer(request => {
    if (request.method === 'POST') {
      pcs()[0].candidate('candidate:3 1 udp 1 198.51.100.7 41000 typ host');
      return { body: { sdp: 'v=0\r\n', type: 'answer', pc_id: 'pc_q' } };
    }
    return { status: 204 };
  });
  await RealtimeCall.connect(options(server));
  await tick();

  assert.equal(server.requests[1].method, 'PATCH');
  assert.equal(server.requests[1].body.pc_id, 'pc_q');
  assert.equal(server.requests[1].body.candidates[0].candidate, 'candidate:3 1 udp 1 198.51.100.7 41000 typ host');
});

test('a refusal rejects connect with the server reason and cleans up', async () => {
  const server = fakeServer(() => ({
    status: 409,
    contentType: 'application/problem+json',
    body: { type: 'urn:hpd:realtime-media:busy', title: 'busy', status: 409, detail: 'A call is already in progress.', reason: 'busy' },
  }));
  const microphone = new FakeStream();
  await assert.rejects(
    RealtimeCall.connect(options(server, { microphone: true, getUserMedia: async () => microphone })),
    error => error instanceof RealtimeMediaError && error.reason === 'busy' && error.status === 409 && error.message === 'A call is already in progress.',
  );
  assert.ok(pcs()[0].closed);
  assert.ok(microphone.getTracks()[0].stopped, 'a microphone the call opened is stopped');
});

test('a microphone stream passed in is sent but never stopped by the call', async () => {
  const microphone = new FakeStream();
  const call = await RealtimeCall.connect(options(answeringServer(), { microphone }));
  assert.deepEqual(pcs()[0].tracks, microphone.getTracks());
  await call.close();
  assert.equal(microphone.getTracks()[0].stopped, false);
  assert.equal(call.state, 'closed');
});

test('state follows the peer connection and is emitted once per change', async () => {
  const call = await RealtimeCall.connect(options(answeringServer()));
  const seen = [];
  call.on('state', state => seen.push(state));
  pcs()[0].setConnectionState('connecting');
  pcs()[0].setConnectionState('connected');
  pcs()[0].setConnectionState('connected');
  await call.close();
  assert.deepEqual(seen, ['connected', 'closed']);
});

test('restart restarts ICE and renegotiates the same call id', async () => {
  const server = answeringServer('pc_r');
  const call = await RealtimeCall.connect(options(server));
  await call.restart();

  assert.equal(pcs().length, 1, 'the same peer connection');
  assert.equal(pcs()[0].restarts, 1);
  const posts = server.requests.filter(request => request.method === 'POST');
  assert.equal(posts.length, 2);
  assert.equal(posts[1].body.pc_id, 'pc_r');
  assert.equal(posts[1].body.restart_pc, undefined);
});

test('when the server lost the call, restart starts over under the same id with restart_pc', async () => {
  const server = fakeServer((request, index) => {
    if (request.method !== 'POST') return { status: 204 };
    if (index === 1) {
      return { status: 404, contentType: 'application/problem+json', body: { type: 'x', title: 'unknown call', status: 404, reason: 'unknown_call' } };
    }
    return { body: { sdp: 'v=0\r\n', type: 'answer', pc_id: request.body.pc_id ?? 'pc_lost' } };
  });
  const call = await RealtimeCall.connect(options(server));
  await call.restart();

  const posts = server.requests.filter(request => request.method === 'POST');
  assert.equal(posts.length, 3);
  assert.deepEqual([posts[2].body.pc_id, posts[2].body.restart_pc], ['pc_lost', true]);
  assert.equal(pcs().length, 2, 'a new peer connection, since the DTLS session died with the call');
  assert.ok(pcs()[0].closed);
  assert.equal(call.pcId, 'pc_lost');
});

test('a failed connection restarts automatically, and fails after the attempts run out', async () => {
  let restartsAllowed = 1;
  const server = fakeServer((request, index) => {
    if (request.method !== 'POST') return { status: 204 };
    if (index > 0 && restartsAllowed-- <= 0) {
      return { status: 500, contentType: 'application/problem+json', body: { type: 'x', title: 'ice failed', status: 500, reason: 'ice_failed' } };
    }
    return { body: { sdp: 'v=0\r\n', type: 'answer', pc_id: 'pc_auto' } };
  });
  const call = await RealtimeCall.connect(options(server, { reconnect: { attempts: 2, delayMs: 1 } }));
  const errors = [];
  call.on('error', error => errors.push(error.reason));
  const states = [];
  call.on('state', state => states.push(state));

  pcs()[0].setConnectionState('failed');
  await new Promise(resolve => setTimeout(resolve, 30));
  assert.equal(pcs()[0].restarts, 1, 'the first drop restarts once and succeeds');

  pcs()[0].setConnectionState('connected');
  pcs()[0].setConnectionState('failed');
  await new Promise(resolve => setTimeout(resolve, 60));
  assert.deepEqual(errors, ['ice_failed', 'ice_failed']);
  assert.equal(call.state, 'failed');
  assert.equal(states.at(-1), 'failed');
});

test('a short disconnection recovers on its own without a restart', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { reconnect: { disconnectedGraceMs: 20, delayMs: 1 } }));
  pcs()[0].setConnectionState('connected');
  pcs()[0].setConnectionState('disconnected');
  pcs()[0].setConnectionState('connected');
  await new Promise(resolve => setTimeout(resolve, 40));
  assert.equal(pcs()[0].restarts, 0);
  assert.equal(call.state, 'connected');
  await call.close();
});

test('stats reads round-trip time, loss, jitter, counts, and the codec', async () => {
  const call = await RealtimeCall.connect(options(answeringServer()));
  pcs()[0].stats = new Map([
    ['r', { type: 'remote-inbound-rtp', kind: 'audio', roundTripTime: 0.012 }],
    ['i', { type: 'inbound-rtp', kind: 'audio', packetsLost: 2, jitter: 0.003, packetsReceived: 500, codecId: 'c' }],
    ['o', { type: 'outbound-rtp', kind: 'audio', packetsSent: 480 }],
    ['c', { type: 'codec', mimeType: 'audio/opus' }],
    ['v', { type: 'inbound-rtp', kind: 'video', packetsLost: 99 }],
  ]);
  assert.deepEqual(await call.stats(), { roundTripTime: 0.012, packetsLost: 2, jitter: 0.003, packetsReceived: 500, packetsSent: 480, codec: 'audio/opus' });
});

test('the remote track is exposed and announced', async () => {
  const call = await RealtimeCall.connect(options(answeringServer()));
  const announced = [];
  call.on('track', stream => announced.push(stream));
  const remote = new FakeStream();
  pcs()[0].track(remote);
  assert.equal(call.remoteAudio, remote);
  assert.deepEqual(announced, [remote]);
});

test('headers are sent with every request, including from a function', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server, { headers: async () => ({ Authorization: 'Bearer t' }) }));
  assert.equal(server.requests[0].headers.Authorization, 'Bearer t');
});

test('a network failure is a typed error', async () => {
  const fetch = async () => { throw new TypeError('connection refused'); };
  await assert.rejects(
    RealtimeCall.connect(options({ fetch })),
    error => error instanceof RealtimeMediaError && error.reason === 'network',
  );
});

test('close sends DELETE with the call id and keepalive before closing the peer connection', async () => {
  let openAtHangUp;
  const server = fakeServer(request => {
    if (request.method === 'POST') return { body: { sdp: 'v=0\r\n', type: 'answer', pc_id: 'pc_bye' } };
    if (request.method === 'DELETE') openAtHangUp = !pcs()[0].closed;
    return { status: 204 };
  });
  const call = await RealtimeCall.connect(options(server));
  await call.close();

  const deletes = server.requests.filter(request => request.method === 'DELETE');
  assert.equal(deletes.length, 1);
  assert.deepEqual([deletes[0].url, deletes[0].body, deletes[0].keepalive], ['/offer', { pc_id: 'pc_bye' }, true]);
  assert.equal(openAtHangUp, true, 'the hang-up goes out before the peer connection closes');
  assert.ok(pcs()[0].closed);
  assert.equal(call.state, 'closed');

  await call.close();
  assert.equal(server.requests.filter(request => request.method === 'DELETE').length, 1, 'a second close sends nothing');
});

test('close survives a call the server no longer has', async () => {
  const server = fakeServer(request => request.method === 'POST'
    ? { body: { sdp: 'v=0\r\n', type: 'answer', pc_id: 'pc_gone' } }
    : { status: 404, contentType: 'application/problem+json', body: { type: 'urn:hpd:realtime-media:unknown_call', title: 'unknown call', status: 404, reason: 'unknown_call' } });
  const call = await RealtimeCall.connect(options(server));
  const errors = [];
  call.on('error', error => errors.push(error));
  await call.close();

  assert.ok(pcs()[0].closed);
  assert.equal(call.state, 'closed');
  assert.deepEqual(errors, []);
});

test('close survives a network error on the hang-up', async () => {
  const server = answeringServer('pc_net');
  const fetch = async (url, init) => {
    if (init.method === 'DELETE') throw new TypeError('network down');
    return server.fetch(url, init);
  };
  const microphone = new FakeStream();
  const call = await RealtimeCall.connect(options(server, { fetch, microphone: true, getUserMedia: async () => microphone }));
  const errors = [];
  call.on('error', error => errors.push(error));
  await call.close();

  assert.ok(pcs()[0].closed);
  assert.ok(microphone.getTracks()[0].stopped);
  assert.equal(call.state, 'closed');
  assert.deepEqual(errors, []);
});

test('close does not wait for a server that never answers the hang-up', async () => {
  const server = answeringServer('pc_slow');
  const fetch = async (url, init) => init.method === 'DELETE' ? new Promise(() => {}) : server.fetch(url, init);
  const call = await RealtimeCall.connect(options(server, { fetch }));
  const started = Date.now();
  await call.close();

  const waited = Date.now() - started;
  assert.ok(waited >= 1900 && waited < 3000, `close waited ${waited} ms`);
  assert.ok(pcs()[0].closed);
  assert.equal(call.state, 'closed');
});

test('a call that never got an id closes without a hang-up', async () => {
  const server = fakeServer(() => ({
    status: 409,
    contentType: 'application/problem+json',
    body: { type: 'urn:hpd:realtime-media:busy', title: 'busy', status: 409, reason: 'busy' },
  }));
  await assert.rejects(RealtimeCall.connect(options(server)));
  assert.deepEqual(server.requests.map(request => request.method), ['POST']);
});

test('sendDtmf plays the tones through the audio sender and resolves when the buffer runs out', async () => {
  const server = answeringServer('pc_dtmf');
  const microphone = new FakeStream();
  const call = await RealtimeCall.connect(options(server, { microphone }));
  const dtmf = pcs()[0].senders[0].dtmf;
  const tones = [];
  dtmf.addEventListener('tonechange', event => tones.push(event.tone));

  await call.sendDtmf('1234#');
  await call.sendDtmf('9', 250, 100);

  assert.deepEqual(dtmf.inserted, [{ tones: '1234#', duration: 100, gap: 70 }, { tones: '9', duration: 250, gap: 100 }]);
  assert.deepEqual(tones, ['1', '2', '3', '4', '#', '', '9', '']);
});

test('sendDtmf refuses with dtmf_unavailable when the call only receives, telephone-event is missing, or the call is closed', async () => {
  const server = answeringServer('pc_dtmf');
  const receiveOnly = await RealtimeCall.connect(options(server));
  assert.throws(() => receiveOnly.sendDtmf('1'), error => error instanceof RealtimeMediaError && error.reason === 'dtmf_unavailable');

  const call = await RealtimeCall.connect(options(server, { microphone: new FakeStream() }));
  const dtmf = pcs()[1].senders[0].dtmf;
  dtmf.canInsertDTMF = false;
  assert.throws(() => call.sendDtmf('1'), error => error instanceof RealtimeMediaError && error.reason === 'dtmf_unavailable');
  dtmf.canInsertDTMF = true;

  await call.close();
  assert.throws(() => call.sendDtmf('1'), error => error instanceof RealtimeMediaError && error.reason === 'dtmf_unavailable');
  assert.deepEqual(dtmf.inserted, []);
});

test('sendDtmf checks the tones and durations before touching the browser', async () => {
  const server = answeringServer('pc_dtmf');
  const call = await RealtimeCall.connect(options(server, { microphone: new FakeStream() }));
  const dtmf = pcs()[0].senders[0].dtmf;

  assert.throws(() => call.sendDtmf('12x'), RangeError);
  assert.throws(() => call.sendDtmf(''), RangeError);
  assert.throws(() => call.sendDtmf('1', 39), RangeError);
  assert.throws(() => call.sendDtmf('1', 6001), RangeError);
  assert.throws(() => call.sendDtmf('1', 100, 29), RangeError);
  assert.deepEqual(dtmf.inserted, []);

  await call.sendDtmf('*,a');
  assert.deepEqual(dtmf.inserted, [{ tones: '*,a', duration: 100, gap: 70 }]);
});

test('sendDtmf turns a browser refusal into dtmf_unavailable', async () => {
  const server = answeringServer('pc_dtmf');
  const call = await RealtimeCall.connect(options(server, { microphone: new FakeStream() }));
  pcs()[0].senders[0].dtmf.insertDTMF = () => { throw new Error('InvalidStateError'); };

  await assert.rejects(call.sendDtmf('1'), error => error instanceof RealtimeMediaError && error.reason === 'dtmf_unavailable');
});

/** A window stand-in: the page lifecycle events the call listens to. */
function fakePage() {
  const page = new EventTarget();
  const previous = { add: globalThis.addEventListener, remove: globalThis.removeEventListener };
  globalThis.addEventListener = page.addEventListener.bind(page);
  globalThis.removeEventListener = page.removeEventListener.bind(page);
  let listeners = 0;
  const add = globalThis.addEventListener;
  const remove = globalThis.removeEventListener;
  globalThis.addEventListener = (type, handler) => { if (type === 'pagehide') listeners++; add(type, handler); };
  globalThis.removeEventListener = (type, handler) => { if (type === 'pagehide') listeners--; remove(type, handler); };
  return {
    hide: () => page.dispatchEvent(new Event('pagehide')),
    get listeners() { return listeners; },
    restore: () => { globalThis.addEventListener = previous.add; globalThis.removeEventListener = previous.remove; },
  };
}

test('the page going away hangs up with keepalive and closes the connection at once, without waiting for the reply', async () => {
  const page = fakePage();
  try {
    let answered = false;
    const server = fakeServer(request => request.method === 'POST'
      ? { body: { type: 'answer', sdp: 'v=0\r\n', pc_id: 'pc_gone' } }
      : new Promise(resolve => setTimeout(() => { answered = true; resolve({ status: 204 }); }, 500)));
    const call = await RealtimeCall.connect(options(server));
    assert.equal(page.listeners, 1);

    page.hide();

    // Synchronously: nothing after a pagehide handler is sure to run.
    assert.equal(pcs()[0].closed, true);
    assert.equal(call.state, 'closed');
    assert.equal(answered, false, 'the close does not wait for the reply');
    assert.equal(page.listeners, 0, 'the listener is removed');
    await tick();
    const deletes = server.requests.filter(request => request.method === 'DELETE');
    assert.deepEqual([deletes.length, deletes[0].body, deletes[0].keepalive], [1, { pc_id: 'pc_gone' }, true]);

    await call.close();
    page.hide();
    await tick();
    assert.equal(server.requests.filter(request => request.method === 'DELETE').length, 1, 'nothing more is sent');
  } finally {
    page.restore();
  }
});

test('close removes the pagehide listener, and closeOnPageHide false never adds one', async () => {
  const page = fakePage();
  try {
    const call = await RealtimeCall.connect(options(answeringServer()));
    assert.equal(page.listeners, 1);
    await call.close();
    assert.equal(page.listeners, 0);

    const manual = await RealtimeCall.connect(options(answeringServer(), { closeOnPageHide: false }));
    assert.equal(page.listeners, 0);
    page.hide();
    assert.equal(pcs()[1].closed, false);
    await manual.close();
  } finally {
    page.restore();
  }
});
