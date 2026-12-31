// Hand-written runtime tests of camera, screen, sections, negotiation, refusals, playback and statistics.
import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import { RealtimeCall, RealtimeMediaError } from '../dist/index.js';
import {
  FakeElement, FakePeerConnection, FakeStream, FakeTrack, answerTo, answeringServer, cameraStream, fakeDevices,
  fakeServer, microphoneStream, refusal, sectionsOf, tick, until,
} from './fake-webrtc.mjs';

globalThis.MediaStream = FakeStream;

let devices;
beforeEach(() => {
  FakePeerConnection.instances = [];
  FakePeerConnection.answer = () => 'sendrecv';
  FakePeerConnection.media = true;
  devices = fakeDevices();
});

function options(server, extra = {}) {
  return {
    endpoint: '/offer',
    fetch: server.fetch,
    gatheringTimeoutMs: 50,
    reconnect: false,
    createPeerConnection: configuration => new FakePeerConnection(configuration),
    getUserMedia: devices.getUserMedia,
    getDisplayMedia: devices.getDisplayMedia,
    ...extra,
  };
}

const pcs = () => FakePeerConnection.instances;
const pc = () => pcs().at(-1);
const transceivers = () => pc().transceivers;
const directions = () => transceivers().map(t => `${t.kind} ${t.direction}`);
const reason = expected => error => error instanceof RealtimeMediaError && error.reason === expected;
const refuse = (...kinds) => () => { FakePeerConnection.answer = t => kinds.includes(t.kind) ? 'refuse' : 'sendrecv'; };

/** A server whose offers from the second on wait until the test lets them through. */
function heldServer() {
  const held = [];
  const server = fakeServer((request, index) => {
    if (request.method !== 'POST') return { status: 204 };
    if (index === 0) return answerTo(request);
    return new Promise(resolve => held.push((reply = answerTo(request)) => resolve(reply)));
  });
  return { ...server, held };
}

// --- the table of sections ---------------------------------------------------------------------------------------

test('an audio call offers no video', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server));
  assert.deepEqual(sectionsOf(server.posts()[0]), ['audio sendrecv']);
});

test('camera alone offers one video section that sends', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server, { camera: true }));
  assert.deepEqual(sectionsOf(server.posts()[0]), ['audio sendrecv', 'video sendonly']);
});

test('receiveVideo alone offers two video sections that receive', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server, { receiveVideo: true }));
  assert.deepEqual(sectionsOf(server.posts()[0]), ['audio sendrecv', 'video recvonly', 'video recvonly']);
});

test('camera and receiveVideo: the first section sends and receives, the second receives', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server, { camera: true, receiveVideo: true }));
  assert.deepEqual(sectionsOf(server.posts()[0]), ['audio sendrecv', 'video sendrecv', 'video recvonly']);
});

test('shareScreen on an audio call adds the screen section alone, and names it', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server));
  await call.shareScreen();
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video sendonly']);
  assert.deepEqual(server.posts()[1].body.sections, { 0: 'voice', 1: 'screen' });
  assert.equal(transceivers()[1].sender.track, devices.tracks[1]);
  assert.equal(devices.tracks[1].contentHint, 'detail');
});

test('the voice is ranked before the screen, and the screen before the camera, as the server ranks them', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { receiveVideo: true }));
  await call.shareScreen();
  assert.deepEqual(transceivers().map(t => t.init.sendEncodings), [[{ priority: 'high' }], [{ priority: 'low' }], [{ priority: 'medium' }]]);
});

test('camera then screen, and screen then camera, name each section for what it is', async () => {
  for (const order of [['setCamera', 'shareScreen'], ['shareScreen', 'setCamera']]) {
    devices = fakeDevices();
    const server = answeringServer();
    const call = await RealtimeCall.connect(options(server));
    for (const method of order) await call[method](true);
    const names = order[0] === 'setCamera' ? ['camera', 'screen'] : ['screen', 'camera'];
    assert.deepEqual(server.posts().at(-1).body.sections, { 0: 'voice', 1: names[0], 2: names[1] }, order.join());
    const camera = transceivers()[1 + names.indexOf('camera')];
    const screen = transceivers()[1 + names.indexOf('screen')];
    assert.equal(camera.sender.track, call.localCamera.getTracks()[0], order.join());
    assert.equal(screen.sender.track, call.localScreen.getTracks()[0], order.join());
    assert.deepEqual(directions(), ['audio sendrecv', 'video sendonly', 'video sendonly'], order.join());
    assert.equal(camera.sender.streams[0], transceivers()[0].sender.streams[0], 'the camera is in the voice\'s stream');
    assert.notEqual(screen.sender.streams[0], camera.sender.streams[0], 'the screen has its own');
  }
});

test('a page with a screen and no microphone or camera names its one section screen', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server, { microphone: false, receiveAudio: false, receiveVideo: false, camera: true }));
  await call.setCamera(false);
  await call.shareScreen();
  assert.deepEqual(server.posts().at(-1).body.sections, { 0: 'camera', 1: 'screen' });
});

test('with receiveVideo the screen share sends and receives on the second section', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { receiveVideo: true }));
  await call.shareScreen();
  assert.deepEqual(directions(), ['audio sendrecv', 'video recvonly', 'video sendrecv']);
  await call.stopScreenShare();
  assert.deepEqual(directions(), ['audio sendrecv', 'video recvonly', 'video recvonly']);
  assert.equal(devices.tracks[1].stopped, true);
  assert.equal(call.localScreen, null);
});

test('receiveAudio false with no microphone has no audio section; setMicrophone adds one that sends, last', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server, { microphone: false, receiveAudio: false, camera: true }));
  assert.deepEqual(sectionsOf(server.posts()[0]), ['video sendonly']);
  await call.setMicrophone(true);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['video sendonly', 'audio sendonly']);
});

test('receiveAudio false with a microphone only sends it; microphone false only receives, and widens later', async () => {
  const server = answeringServer();
  await RealtimeCall.connect(options(server, { receiveAudio: false }));
  assert.deepEqual(sectionsOf(server.posts()[0]), ['audio sendonly']);

  const call = await RealtimeCall.connect(options(server, { microphone: false }));
  assert.deepEqual(directions(), ['audio recvonly']);
  await call.setMicrophone(true);
  assert.deepEqual(directions(), ['audio sendrecv']);
  await call.setMicrophone(false);
  assert.deepEqual(directions(), ['audio recvonly']);
  assert.equal(devices.tracks.at(-1).stopped, true);
});

test('connect rejects at once when nothing would be offered', async () => {
  const server = answeringServer();
  await assert.rejects(RealtimeCall.connect(options(server, { microphone: false, receiveAudio: false })), reason('media_unavailable'));
  assert.equal(server.requests.length, 0);
  assert.equal(pcs().length, 0);
});

test('one capture request asks for the microphone and the camera together', async () => {
  await RealtimeCall.connect(options(answeringServer(), { camera: { width: 640 } }));
  assert.deepEqual(devices.requests, [{ audio: true, video: { width: 640 } }]);
});

// --- off, on, and passed streams ---------------------------------------------------------------------------------

test('off stops the camera and changes the direction; on again opens the same device with the same constraints', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server, { camera: { width: 640 }, receiveVideo: true }));
  const local = [];
  call.on('local', event => local.push([event.kind, event.stream !== null]));

  await call.setCamera(false);
  assert.equal(devices.tracks[1].stopped, true, 'the light goes out');
  assert.equal(transceivers()[1].sender.track, null);
  assert.deepEqual(sectionsOf(server.posts()[1])[1], 'video recvonly');
  await call.setCamera(true);
  assert.deepEqual(devices.requests[1], { video: { width: 640, deviceId: { ideal: 'video-device' } } });
  assert.deepEqual(sectionsOf(server.posts()[2])[1], 'video sendrecv');
  assert.deepEqual(local, [['video', false], ['video', true]]);
  assert.equal(pc().restarts, 0, 'changing direction does not restart ICE');

  await call.setCamera(true);
  assert.equal(server.posts().length, 3, 'already on: nothing to say');
  assert.equal(devices.requests.length, 2);
});

test('changing the device of a camera that is on replaces the track without a new offer', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server, { camera: true }));
  await call.setCamera({ facingMode: 'environment' });
  assert.equal(devices.tracks[1].stopped, true);
  assert.equal(transceivers()[1].sender.track, devices.tracks[2]);
  assert.equal(server.posts().length, 1);
});

test('a stream passed in is detached when turned off, never stopped, and used again', async () => {
  const camera = cameraStream();
  const microphone = microphoneStream();
  const call = await RealtimeCall.connect(options(answeringServer(), { camera, microphone }));
  assert.equal(devices.requests.length, 0);
  await call.setCamera(false);
  await call.setMicrophone(false);
  assert.equal(transceivers()[1].sender.track, null);
  await call.setCamera(true);
  assert.equal(transceivers()[1].sender.track, camera.getTracks()[0]);
  await call.close();
  assert.equal(camera.getTracks()[0].stopped, false);
  assert.equal(microphone.getTracks()[0].stopped, false);
});

test('a camera that opens after it was turned off again is stopped at once', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server));
  devices.hold = true;
  const on = call.setCamera(true);
  const off = call.setCamera(false);
  devices.pending[0].resolve();
  await Promise.all([on, off]);
  assert.equal(devices.tracks.at(-1).stopped, true);
  assert.equal(call.localCamera, null);
  assert.equal(server.posts().length, 1, 'nothing was ever on');
});

test('five quick toggles end with one camera live, and every promise resolves', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server));
  devices.hold = true;
  const all = [true, false, true, false, true].map(on => call.setCamera(on));
  // The overtaken requests answer last: they must still be stopped.
  for (const request of devices.pending.reverse()) request.resolve();
  await Promise.all(all);
  const cameras = devices.tracks.filter(track => track.kind === 'video');
  assert.equal(cameras.length, 3);
  assert.deepEqual(cameras.filter(track => !track.stopped), [call.localCamera.getTracks()[0]]);
  assert.equal(transceivers()[1].sender.track, call.localCamera.getTracks()[0]);
  assert.equal(transceivers()[1].direction, 'sendonly');
});

test('a change made during an ICE restart is offered after it, and every promise merged into it resolves then', async () => {
  const server = heldServer();
  const call = await RealtimeCall.connect(options(server));
  const restarted = call.restart();
  await until(() => server.held.length === 1, 'the restart offer');

  let done = 0;
  const changes = [call.setCamera(true), call.shareScreen()].map(change => change.then(() => done++));
  await tick();
  assert.equal(devices.tracks.length, 3, 'captured at once, without waiting for the negotiation');
  assert.equal(server.posts().length, 2, 'one negotiation at a time');

  server.held.shift()();
  await restarted;
  await until(() => server.held.length === 1, 'the merged offer');
  assert.equal(done, 0);
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video sendonly', 'video sendonly']);
  server.held.shift()();
  await Promise.all(changes);
  assert.equal(server.posts().length, 3);
  assert.equal(pc().restarts, 1);
});

test('when turning something on fails, its track is stopped and the promise rejects', async () => {
  const server = fakeServer((request, index) => index === 1 ? refusal('invalid_state') : request.method === 'POST' ? answerTo(request) : { status: 204 });
  const call = await RealtimeCall.connect(options(server));
  await assert.rejects(call.setCamera(true), reason('invalid_state'));
  assert.equal(devices.tracks[1].stopped, true);
  assert.equal(call.localCamera, null);

  devices.fail = 'NotAllowedError';
  await assert.rejects(call.shareScreen(), reason('media_unavailable'));
  assert.equal(call.localScreen, null);
  await assert.rejects(call.setCamera(true), reason('media_unavailable'));
});

test('after a reply that was lost, turning back is offered again: the server may have applied the change', async () => {
  const server = fakeServer((request, index) => index === 1 ? refusal('invalid_state') : request.method === 'POST' ? answerTo(request) : { status: 204 });
  const call = await RealtimeCall.connect(options(server, { camera: true }));
  await assert.rejects(call.setCamera(false), reason('invalid_state'));
  assert.equal(server.posts().length, 2);

  await call.setCamera(true);
  assert.equal(server.posts().length, 3);
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video sendonly']);
});

test('the browser\'s own "Stop sharing" ends the share: local null, a new offer, and no reopening', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server));
  await call.shareScreen();
  const local = [];
  call.on('local', event => local.push(event));

  devices.tracks[1].end();
  await until(() => server.posts().length === 3, 'the offer that stops the share');

  assert.deepEqual(local, [{ kind: 'screen', stream: null, interrupted: false }]);
  assert.equal(call.localScreen, null);
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video inactive']);
});

test('an ended camera of the page\'s own stream is reported and can be turned on again', async () => {
  const stream = cameraStream();
  const call = await RealtimeCall.connect(options(answeringServer(), { camera: stream }));
  const local = [];
  call.on('local', event => local.push([event.kind, event.stream !== null]));
  stream.getTracks()[0].end();
  await until(() => transceivers()[1].direction === 'inactive' && local.length === 1);
  assert.deepEqual(local, [['video', false]]);
  await call.setCamera({ width: 640 });
  assert.equal(transceivers()[1].sender.track, devices.tracks[1]);
});

// --- the server's media ------------------------------------------------------------------------------------------

test('track events are by section, and end when an answer takes the direction away', async () => {
  const video = new FakeElement();
  const screen = new FakeElement();
  const events = [];
  const call = await RealtimeCall.connect(options(answeringServer(), {
    receiveVideo: true, videoElement: video, screenElement: screen,
    on: { track: event => events.push([event.kind, event.stream !== null]) },
  }));
  assert.deepEqual(events, [['audio', true], ['video', true], ['screen', true]], 'raised during connect');
  const [audio, camera, share] = transceivers().map(t => t.receiver.track);
  assert.deepEqual(video.srcObject.getTracks(), [audio, camera]);
  assert.deepEqual(screen.srcObject.getTracks(), [share], 'the screen never goes to the voice\'s element');
  assert.deepEqual(call.remoteAudio.getTracks(), [audio]);
  assert.deepEqual(call.remoteVideo.getTracks(), [camera]);
  assert.deepEqual(call.remoteScreen.getTracks(), [share]);

  const played = video.srcObject;
  events.length = 0;
  FakePeerConnection.answer = t => t === transceivers()[1] ? 'inactive' : 'sendrecv';
  await call.restart();
  assert.deepEqual(events, [['video', false]]);
  assert.equal(call.remoteVideo, null);
  assert.equal(video.srcObject, played, 'the element keeps its stream, so the voice is not cut');
  assert.deepEqual(played.getTracks(), [audio]);

  await call.close();
  assert.equal(video.srcObject, null);
  assert.equal(screen.srcObject, null);
});

test('a picture joins the voice element only when media arrives', async () => {
  FakePeerConnection.media = false;
  const video = new FakeElement();
  await RealtimeCall.connect(options(answeringServer(), { receiveVideo: true, videoElement: video }));
  transceivers()[0].receiver.track.unmute();
  assert.deepEqual(video.srcObject.getTracks(), [transceivers()[0].receiver.track], 'a frameless video track would hold the voice back');
  transceivers()[1].receiver.track.unmute();
  assert.equal(video.srcObject.getTracks().length, 2);
});

test('playback false plays nothing, in any element', async () => {
  const video = new FakeElement();
  const call = await RealtimeCall.connect(options(answeringServer(), { playback: false, receiveVideo: true, videoElement: video }));
  assert.equal(video.srcObject, null);
  assert.equal(video.plays, 0);
  assert.ok(call.remoteVideo);
});

test('without a videoElement the voice plays in a hidden audio element; with receiveAudio false elements are muted', async () => {
  const made = [];
  globalThis.document = { createElement: () => { const element = new FakeElement(); made.push(element); return element; }, body: { appendChild() {} } };
  try {
    const call = await RealtimeCall.connect(options(answeringServer()));
    assert.equal(made.length, 1);
    assert.deepEqual(made[0].srcObject.getTracks(), [transceivers()[0].receiver.track]);
    await call.close();
    assert.equal(made[0].removed, true);

    const video = new FakeElement();
    await RealtimeCall.connect(options(answeringServer(), { receiveAudio: false, receiveVideo: true, videoElement: video }));
    assert.equal(made.length, 1, 'no audio element beside a videoElement');
    assert.equal(video.muted, true);
  } finally {
    delete globalThis.document;
  }
});

test('blocked playback is reported, and startPlayback plays every element', async () => {
  const video = new FakeElement();
  const screen = new FakeElement();
  video.blocked = screen.blocked = true;
  const playback = [];
  const call = await RealtimeCall.connect(options(answeringServer(), {
    receiveVideo: true, videoElement: video, screenElement: screen, on: { playback: state => playback.push(state) },
  }));
  await until(() => playback.length > 0);
  assert.deepEqual(playback, ['blocked']);

  const before = [video.plays, screen.plays];
  video.blocked = screen.blocked = false;
  const started = call.startPlayback();
  assert.deepEqual([video.plays, screen.plays], [before[0] + 1, before[1] + 1], 'called synchronously, inside the click');
  await started;
  assert.deepEqual(playback, ['blocked', 'playing']);
});

// --- refusals ----------------------------------------------------------------------------------------------------

test('video refused: the call is audio, the camera is stopped, and video requests reject', async () => {
  refuse('video')();
  const errors = [];
  const local = [];
  const call = await RealtimeCall.connect(options(answeringServer(), {
    camera: true, receiveVideo: true,
    on: { error: error => errors.push(error.reason), local: event => local.push([event.kind, event.stream !== null]) },
  }));
  assert.equal(call.videoRefused, true);
  assert.equal(call.audioRefused, false);
  assert.deepEqual(errors, ['media_not_supported']);
  assert.deepEqual(local, [['audio', true], ['video', true], ['video', false]]);
  assert.equal(devices.tracks[1].stopped, true);
  assert.ok(call.remoteAudio);
  assert.equal(call.remoteVideo, null);

  const requests = devices.requests.length;
  await assert.rejects(call.setCamera(true), reason('media_not_supported'));
  await assert.rejects(call.shareScreen(), reason('media_not_supported'));
  assert.equal(devices.requests.length, requests, 'nothing is opened');
  await call.setCamera(false);
});

test('video refused when it is first asked for: that request rejects and the screen stops', async () => {
  const call = await RealtimeCall.connect(options(answeringServer()));
  refuse('video')();
  await assert.rejects(call.shareScreen(), reason('media_not_supported'));
  assert.equal(devices.tracks[1].stopped, true);
  assert.equal(call.videoRefused, true);
  assert.equal(call.localScreen, null);
});

test('a screen that opens after video was refused is stopped, and not offered', async () => {
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server));
  devices.hold = true;
  const share = call.shareScreen();
  const camera = call.setCamera(true);
  refuse('video')();
  devices.pending[1].resolve();
  await assert.rejects(camera, reason('media_not_supported'));
  devices.pending[0].resolve();
  await assert.rejects(share, reason('media_not_supported'));
  assert.equal(server.posts().length, 2, 'only the camera was ever offered');
  assert.ok(devices.tracks.slice(1).every(track => track.stopped));
  assert.equal(call.localScreen, null);
});

test('a connect that fails on a stream without a track stops the device opened beside it', async () => {
  await assert.rejects(
    RealtimeCall.connect(options(answeringServer(), { microphone: new FakeStream(), camera: true })),
    reason('media_unavailable'));
  assert.ok(devices.tracks.every(track => track.stopped));
});

test('audio refused: the microphone is stopped, and setMicrophone offers a new section', async () => {
  refuse('audio')();
  const errors = [];
  const server = answeringServer();
  const call = await RealtimeCall.connect(options(server, { camera: true, on: { error: error => errors.push(error.reason) } }));
  assert.equal(call.audioRefused, true);
  assert.equal(call.videoRefused, false);
  assert.equal(devices.tracks[0].stopped, true);
  assert.deepEqual(errors, ['media_not_supported']);

  FakePeerConnection.answer = () => 'sendrecv';
  await call.setMicrophone(true);
  assert.equal(transceivers().length, 3, 'a rejected section cannot be revived');
  assert.equal(call.audioRefused, false);
  assert.ok(call.remoteAudio);
});

test('audio and video both refused: connect rejects', async () => {
  refuse('audio', 'video')();
  const errors = [];
  await assert.rejects(
    RealtimeCall.connect(options(answeringServer(), { camera: true, on: { error: error => errors.push(error.reason) } })),
    reason('media_not_supported'));
  assert.deepEqual(errors, ['media_not_supported', 'media_not_supported']);
  assert.ok(pc().closed);
  assert.ok(devices.tracks.every(track => track.stopped));
});

// --- restart -----------------------------------------------------------------------------------------------------

function losingServer() {
  let lose = false;
  const server = fakeServer(request => {
    if (request.method !== 'POST') return { status: 204 };
    if (lose && !request.body.restart_pc) {
      lose = false;
      return refusal('unknown_call', 404);
    }
    return answerTo(request);
  });
  return { ...server, lose: () => { lose = true; } };
}

test('after a lost call, camera and screen go on with the same tracks in the same sections', async () => {
  const server = losingServer();
  const call = await RealtimeCall.connect(options(server, { camera: true, receiveVideo: true }));
  await call.shareScreen();
  const tracks = transceivers().map(t => t.sender.track);

  server.lose();
  await call.restart();

  assert.equal(pcs().length, 2);
  assert.deepEqual(transceivers().map(t => t.sender.track), tracks);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video sendrecv', 'video sendrecv']);
  assert.equal(devices.tracks.length, 3, 'nothing was opened again');
  assert.ok(call.remoteScreen);
});

test('after a lost call, a camera that ended meanwhile is opened again and a screen is not', async () => {
  const server = losingServer();
  const call = await RealtimeCall.connect(options(server, { camera: { width: 320 } }));
  await call.shareScreen();
  const local = [];
  call.on('local', event => local.push([event.kind, event.stream !== null]));

  // As after sleep: ended without an event.
  devices.tracks[1].stop();
  devices.tracks[2].stop();
  server.lose();
  await call.restart();

  assert.deepEqual(local, [['video', false], ['video', true], ['screen', false]]);
  assert.deepEqual(devices.requests.at(-1), { video: { width: 320, deviceId: { ideal: 'video-device' } } });
  assert.equal(transceivers()[1].sender.track, devices.tracks[3]);
  assert.equal(transceivers()[2].sender.track, null);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video sendonly', 'video inactive']);
});

test('after a lost call, a camera that cannot come back is reported', async () => {
  const server = losingServer();
  const call = await RealtimeCall.connect(options(server, { camera: true }));
  const errors = [];
  call.on('error', error => errors.push(error.reason));
  devices.tracks[1].stop();
  devices.fail = 'NotFoundError';
  server.lose();
  await call.restart();
  assert.equal(call.localCamera, null);
  assert.deepEqual(errors, ['media_unavailable']);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video inactive']);
});

test('a renegotiation that finds the call lost starts it over', async () => {
  const server = losingServer();
  const call = await RealtimeCall.connect(options(server));
  server.lose();
  await call.setCamera(true);
  assert.equal(pcs().length, 2);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video sendonly']);
});

test('a candidate still unsent is not dropped by a change of direction', async () => {
  // The restart is refused, so what it gathered waits for the next answered offer.
  const server = fakeServer((request, index) => index === 1 ? refusal('invalid_state') : request.method === 'POST' ? answerTo(request) : { status: 204 });
  const call = await RealtimeCall.connect(options(server));
  await assert.rejects(call.restart(), reason('invalid_state'));
  pc().candidate('candidate:9 1 udp 1 198.51.100.9 9 typ host');
  await call.setCamera(true);
  await tick();
  const sent = server.requests.filter(r => r.method === 'PATCH').flatMap(r => r.body.candidates.map(c => c.candidate));
  assert.ok(sent.includes('candidate:9 1 udp 1 198.51.100.9 9 typ host'));
});

test('close stops everything the call opened and later requests reject', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { camera: true }));
  await call.shareScreen();
  devices.hold = true;
  const late = call.setMicrophone({ echoCancellation: false });
  await call.close();
  devices.pending[0].resolve();
  await late;
  assert.ok(devices.tracks.every(track => track.stopped), 'also the one that opened after the close');
  await assert.rejects(call.setCamera(true), reason('invalid_state'));
});

// --- statistics --------------------------------------------------------------------------------------------------

const inbound = (frames, extra = {}) => new Map([
  ['in', { id: 'in', type: 'inbound-rtp', timestamp: 1000 * frames, packetsReceived: frames * 3, framesDecoded: frames, keyFramesDecoded: 1,
    framesDropped: 2, freezeCount: 1, totalFreezesDuration: 0.5, frameWidth: 640, frameHeight: 480, framesPerSecond: 30, bytesReceived: frames * 1000, codecId: 'c', ...extra }],
  ['c', { id: 'c', type: 'codec', mimeType: 'video/VP8' }],
]);
const outbound = frames => new Map([
  ['out', { id: 'out', type: 'outbound-rtp', timestamp: 1000 * frames, packetsSent: frames * 2, framesEncoded: frames, keyFramesEncoded: 1, ssrc: 7,
    active: true, frameWidth: 320, frameHeight: 240, bytesSent: frames * 500, qualityLimitationReason: 'bandwidth', scalabilityMode: 'L1T1' }],
  ['source', { id: 'source', type: 'media-source', frames: frames + 1, width: 640, height: 480, framesPerSecond: 30 }],
]);

test('stats are by section, with totals that never go back', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { camera: true, receiveVideo: true }));
  const [audio, video, screen] = transceivers();
  audio.receiver.stats = new Map([['i', { id: 'i', type: 'inbound-rtp', packetsReceived: 500, packetsLost: 2, packetsDiscarded: 3, jitter: 0.003, codecId: 'c' }], ['c', { id: 'c', type: 'codec', mimeType: 'audio/opus' }]]);
  audio.sender.stats = new Map([['o', { id: 'o', type: 'outbound-rtp', packetsSent: 480 }], ['r', { id: 'r', type: 'remote-inbound-rtp', roundTripTime: 0.012 }]]);
  video.receiver.stats = inbound(10);
  video.sender.stats = outbound(10);
  screen.receiver.stats = inbound(4);

  const first = await call.stats();
  assert.equal(first.roundTripTime, 0.012);
  assert.deepEqual(first.audio, { receivedPackets: 500, lostPackets: 2, droppedPackets: 3, sentPackets: 480, jitter: 0.003, codec: 'audio/opus' });
  assert.deepEqual(first.video.inbound, { frames: 10, droppedFrames: 2, keyFrames: 1, freezes: 1, totalFreezesDuration: 0.5, width: 640, height: 480, frameRate: 30, bitrate: undefined, codec: 'video/VP8' });
  assert.deepEqual(first.video.outbound.source, { frames: 11, width: 640, height: 480, frameRate: 30 });
  assert.deepEqual(first.video.outbound.encodings, [{ active: true, frames: 10, keyFrames: 1, ssrc: 7, codec: undefined, width: 320, height: 240, bitrate: undefined, limitation: 'bandwidth', scalabilityMode: 'L1T1' }]);
  assert.equal(first.screen.inbound.frames, 4);
  assert.deepEqual(first.screen.outbound.encodings, [{ active: false, frames: 0, keyFrames: 0 }]);

  video.receiver.stats = inbound(30);
  video.sender.stats = outbound(30);
  const second = await call.stats();
  assert.equal(second.video.inbound.bitrate, (20 * 1000 * 8000) / 20000);
  assert.equal(second.video.outbound.encodings[0].bitrate, (20 * 500 * 8000) / 20000);
  assert.equal((await call.stats()).video.inbound.bitrate, second.video.inbound.bitrate, 'the same sample read again keeps the rate');

  // The browser restarted the stream under the same id, then dropped its report.
  video.receiver.stats = inbound(5);
  video.sender.stats = new Map();
  const third = await call.stats();
  assert.equal(third.video.inbound.frames, 35);
  assert.equal(third.video.inbound.keyFrames, 2);
  assert.equal(third.video.outbound.encodings[0].frames, 30);
  assert.equal(third.video.outbound.encodings[0].active, false);
});

test('stats totals carry over a lost call and a new connection', async () => {
  const server = losingServer();
  const call = await RealtimeCall.connect(options(server, { receiveVideo: true }));
  transceivers()[1].receiver.stats = inbound(100);
  server.lose();
  await call.restart();
  transceivers()[1].receiver.stats = inbound(7);
  assert.equal((await call.stats()).video.inbound.frames, 107);
});

test('round-trip time falls back to the candidate pair on a call that sends no audio', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { microphone: false }));
  transceivers()[0].receiver.stats = new Map([['p', { id: 'p', type: 'candidate-pair', state: 'succeeded', nominated: true, currentRoundTripTime: 0.04 }]]);
  assert.equal((await call.stats()).roundTripTime, 0.04);
});

test('a slow stats read never lands after a newer one, which would count twice', async () => {
  const call = await RealtimeCall.connect(options(answeringServer(), { receiveVideo: true }));
  const receiver = transceivers()[1].receiver;
  const answers = [];
  receiver.getStats = () => new Promise(resolve => answers.push(resolve));
  const first = call.stats();
  const second = call.stats();
  await until(() => answers.length === 1);
  await tick();
  assert.equal(answers.length, 1, 'the second read waits for the first');
  answers[0](inbound(10));
  await first;
  await until(() => answers.length === 2);
  answers[1](inbound(12));
  assert.equal((await second).video.inbound.frames, 12);
});
