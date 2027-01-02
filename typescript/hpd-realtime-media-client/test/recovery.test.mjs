// Hand-written runtime tests of recovery: lost and interrupted devices, a hidden page, and a connection that drops.
import assert from 'node:assert/strict';
import { afterEach, beforeEach, mock, test } from 'node:test';
import { RealtimeCall, RealtimeMediaError } from '../dist/index.js';
import {
  FakeElement, FakePeerConnection, FakeStream, answerTo, answeringServer, cameraStream, fakeDevices, fakeDocument,
  fakeServer, microphoneStream, refusal, sectionsOf, tick,
} from './fake-webrtc.mjs';

globalThis.MediaStream = FakeStream;

let devices;
let document;
let page;
const calls = [];

beforeEach(() => {
  mock.timers.enable({ apis: ['setTimeout', 'Date'] });
  // Every wait has its middle length; one test lets them differ.
  mock.method(Math, 'random', () => 0.5);
  FakePeerConnection.instances = [];
  FakePeerConnection.answer = () => 'sendrecv';
  FakePeerConnection.media = true;
  devices = fakeDevices();
  document = fakeDocument({ createElement: () => new FakeElement(), body: { appendChild() {} } });
  // The window's own events, for `online`.
  page = new EventTarget();
  globalThis.addEventListener = page.addEventListener.bind(page);
  globalThis.removeEventListener = page.removeEventListener.bind(page);
});

afterEach(async () => {
  const closing = calls.splice(0).map(call => call.close());
  await pass(3000);
  await Promise.all(closing);
  document.restore();
  delete globalThis.addEventListener;
  delete globalThis.removeEventListener;
  mock.timers.reset();
  mock.restoreAll();
});

/** Lets promises and replies that are ready run. */
async function settle() {
  for (let i = 0; i < 20; i++) await tick();
}

/** Lets this much time pass, in steps small enough for timers that set timers. */
async function pass(ms) {
  await settle();
  for (let left = ms; left > 0; left -= 100) {
    mock.timers.tick(Math.min(left, 100));
    await settle();
  }
}

async function connect(server, extra = {}) {
  const call = await RealtimeCall.connect({
    endpoint: '/offer',
    fetch: server.fetch,
    createPeerConnection: configuration => new FakePeerConnection(configuration),
    getUserMedia: devices.getUserMedia,
    getDisplayMedia: devices.getDisplayMedia,
    enumerateDevices: devices.enumerateDevices,
    queryPermission: devices.queryPermission,
    deviceChanges: devices.changes,
    ...extra,
  });
  calls.push(call);
  return call;
}

const pc = () => FakePeerConnection.instances.at(-1);
const transceivers = () => pc().transceivers;
const directions = () => transceivers().map(t => `${t.kind} ${t.direction}`);
const sent = index => transceivers()[index].sender.track;
const live = () => devices.tracks.filter(track => !track.stopped);

function watch(call) {
  const seen = { local: [], errors: [], states: [], restarted: [] };
  call.on('local', event => seen.local.push(`${event.kind} ${event.stream ? 'on' : 'off'}${event.interrupted ? ' interrupted' : ''}`));
  call.on('error', error => seen.errors.push(error.reason));
  call.on('state', state => seen.states.push(state));
  call.on('restarted', event => seen.restarted.push(event.pcId));
  return seen;
}

/** Unplugs the device a track came from and ends the track. */
function unplug(track, remaining = []) {
  devices.present[track.kind] = remaining;
  track.end();
}

// --- a lost device -----------------------------------------------------------------------------------------------

test('a camera and a microphone that end come back on another device with no new offer', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true });
  const seen = watch(call);
  const [audio, video] = devices.tracks;

  unplug(audio, ['audio-two']);
  unplug(video, ['video-two']);
  await settle();

  assert.deepEqual([sent(0).deviceId, sent(1).deviceId], ['audio-two', 'video-two']);
  assert.deepEqual(seen.local, ['audio off', 'video off', 'audio on', 'video on']);
  await pass(5000);
  assert.equal(server.posts().length, 1);
  assert.deepEqual(directions(), ['audio sendrecv', 'video sendonly']);
});

test('with no other device the direction is kept for 3 s, then given up; a device that appears is opened', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true });
  const seen = watch(call);

  unplug(devices.tracks[1]);
  await pass(2900);
  assert.equal(server.posts().length, 1);
  assert.equal(transceivers()[1].direction, 'sendonly');
  assert.equal(sent(1), null);
  await pass(200);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video inactive']);
  assert.deepEqual(seen.errors, ['media_unavailable']);

  const requests = devices.requests.length;
  await pass(60_000);
  assert.equal(devices.requests.length, requests, 'no polling');

  devices.present.video = ['video-two'];
  devices.change();
  await settle();
  assert.equal(sent(1).deviceId, 'video-two');
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video sendonly']);
  assert.deepEqual(seen.errors, ['media_unavailable'], 'said once');
});

test('what else is negotiated while a source is recovering keeps its direction', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true });
  unplug(devices.tracks[1]);
  await call.shareScreen();
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video sendonly', 'video sendonly']);
  await pass(3000);
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video inactive', 'video sendonly']);
});

test('the device used last is tried first, then any other; a page that named one exactly gets only that one', async () => {
  const server = answeringServer();
  devices.present.video = ['video-device', 'video-two'];
  await connect(server, { camera: { width: 640 } });
  devices.broken.add('video-device');
  devices.tracks[1].end();
  await settle();
  assert.deepEqual(devices.requests.slice(1), [
    { video: { width: 640, deviceId: { ideal: 'video-device' } } },
    { video: { width: 640 } },
  ]);

  devices = fakeDevices();
  devices.present.video = ['video-device', 'video-two'];
  const call = await connect(server, { camera: { deviceId: { exact: 'video-device' } } });
  const seen = watch(call);
  unplug(devices.tracks[1], ['video-two']);
  await pass(3000);
  assert.deepEqual(devices.requests.slice(1), [{ video: { deviceId: { exact: 'video-device' } } }]);
  assert.equal(sent(1), null);
  assert.deepEqual(seen.errors, ['media_unavailable']);

  devices.present.video = ['video-two', 'video-device'];
  devices.change();
  await settle();
  assert.equal(sent(1).deviceId, 'video-device');
});

test('the browser\'s name for why a device could not be opened is kept', async () => {
  devices.fail = 'NotReadableError';
  await assert.rejects(connect(answeringServer()), error =>
    error instanceof RealtimeMediaError && error.reason === 'media_unavailable' && error.browserError === 'NotReadableError');
});

test('a device that stands in stays until the page asks: true goes back to the one it had', async () => {
  const server = answeringServer();
  devices.present.audio = ['audio-device', 'audio-two'];
  const call = await connect(server);
  unplug(devices.tracks[0], ['audio-two']);
  await settle();
  assert.equal(sent(0).deviceId, 'audio-two');

  devices.present.audio = ['audio-two', 'audio-device'];
  devices.change();
  await pass(1000);
  assert.equal(sent(0).deviceId, 'audio-two', 'it does not go back by itself');

  await call.setMicrophone(true);
  assert.equal(sent(0).deviceId, 'audio-device');
  const requests = devices.requests.length;
  await call.setMicrophone(true);
  assert.equal(devices.requests.length, requests);
  assert.equal(live().length, 1);
});

test('a track still live whose device left the list is replaced; a list that hides its ids changes nothing', async () => {
  devices.present.video = ['video-device', 'video-two'];
  await connect(answeringServer(), { camera: true });
  const before = sent(1);

  devices.present = { audio: [''], video: [''] };
  devices.change();
  await settle();
  assert.equal(sent(1), before);

  devices.present = { audio: ['audio-device'], video: ['video-two'] };
  devices.change();
  await settle();
  assert.equal(sent(1).deviceId, 'video-two');
  assert.equal(before.stopped, true);
  // The browser's own event comes later.
  before.dispatchEvent(new Event('ended'));
  await settle();
  assert.equal(sent(1).deviceId, 'video-two');
});

test('nothing is opened on a hidden page; a lost device is opened as soon as the page is seen', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true });
  document.hide();
  const requests = devices.requests.length;
  devices.present.video = ['video-two'];
  devices.tracks[1].end();
  devices.change();
  await pass(4000);
  assert.equal(devices.requests.length, requests);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video inactive']);
  assert.equal(call.localCamera, null);

  document.show();
  await settle();
  assert.equal(sent(1).deviceId, 'video-two');
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video sendonly']);
});

test('a permission taken away: one media_denied, nothing asked again; given back, the device is opened', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true });
  const seen = watch(call);
  const requests = devices.requests.length;
  devices.permissions.camera = 'denied';
  devices.tracks[1].end();
  await settle();
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video inactive'], 'no 3 s of waiting for nothing');
  devices.change();
  document.hide();
  document.show();
  await pass(5000);
  assert.deepEqual(seen.errors, ['media_denied']);
  assert.equal(devices.requests.length, requests);

  // Reset to asking is not given back.
  devices.permit('camera', 'prompt');
  devices.change();
  await settle();
  assert.equal(devices.requests.length, requests);

  devices.permit('camera', 'denied');
  devices.permit('camera', 'granted');
  await settle();
  assert.equal(devices.requests.length, requests + 1);
  assert.ok(call.localCamera);
  assert.deepEqual(seen.errors, ['media_denied']);
});

test('where the browser cannot say, a refusal to open ends the tries with media_denied', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true, queryPermission: async () => { throw new TypeError('unknown name'); } });
  const seen = watch(call);
  devices.fail = 'NotAllowedError';
  devices.tracks[1].end();
  await settle();
  const requests = devices.requests.length;
  devices.change();
  document.hide();
  document.show();
  await pass(5000);
  assert.equal(devices.requests.length, requests);
  assert.deepEqual(seen.errors, ['media_denied']);

  devices.fail = null;
  await call.setCamera(true);
  assert.ok(call.localCamera);
});

test('a stream the page passed is reported and never replaced, and a screen is never opened again', async () => {
  const server = answeringServer();
  const microphone = microphoneStream();
  const call = await connect(server, { microphone });
  await call.shareScreen();
  const seen = watch(call);
  const requests = devices.requests.length;

  microphone.getTracks()[0].end();
  devices.tracks[0].end();
  devices.change();
  document.hide();
  document.show();
  await pass(5000);

  assert.deepEqual(seen.local, ['audio off', 'screen off']);
  assert.equal(devices.requests.length, requests);
});

test('a device whose track ends at once, time after time, waits for the devices to change', async () => {
  await connect(answeringServer(), { camera: true });
  for (let i = 0; i < 10 && sent(1); i++) {
    sent(1).end();
    await settle();
  }
  assert.equal(devices.requests.length, 4, 'the first capture and three tries');
  devices.change();
  await settle();
  assert.ok(sent(1));
});

// --- lost devices against what the page does meanwhile -----------------------------------------------------------

/** A call with a camera that has ended, and the try to open it again held. */
async function lostCamera(server = answeringServer(), extra = {}) {
  const call = await connect(server, { camera: true, ...extra });
  devices.hold = true;
  devices.tracks[1].end();
  await settle();
  assert.equal(devices.pending.length, 1);
  devices.hold = false;
  return { call, server };
}

test('setCamera(false) overtakes a recovery: what it opens is stopped', async () => {
  const { call, server } = await lostCamera();
  await call.setCamera(false);
  devices.pending[0].resolve();
  await pass(4000);
  assert.equal(call.localCamera, null);
  assert.equal(live().filter(track => track.kind === 'video').length, 0);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video inactive']);
  assert.equal(server.posts().length, 2);
});

test('setCamera with another choice overtakes a recovery, and so does setCamera(true)', async () => {
  for (const request of [{ facingMode: 'environment' }, true]) {
    devices = fakeDevices();
    const { call } = await lostCamera();
    await call.setCamera(request);
    const chosen = sent(1);
    devices.pending[0].resolve();
    await settle();
    assert.equal(sent(1), chosen);
    assert.equal(live().filter(track => track.kind === 'video').length, 1);
  }
});

test('setMicrophone overtakes the recovery of a microphone', async () => {
  const server = answeringServer();
  const call = await connect(server);
  devices.hold = true;
  devices.tracks[0].end();
  await settle();
  devices.hold = false;
  await call.setMicrophone(false);
  devices.pending[0].resolve();
  await pass(4000);
  assert.equal(live().length, 0);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio recvonly']);
});

test('when what the page asks during a loss fails, the lost device is looked for again', async () => {
  const call = await connect(answeringServer(), { camera: true });
  devices.present.video = [];
  devices.tracks[1].end();
  await settle();
  devices.present.video = ['video-two'];
  await assert.rejects(call.setCamera({ deviceId: { exact: 'gone' } }));
  await settle();
  assert.equal(sent(1).deviceId, 'video-two');
});

test('stopping the screen share does not disturb a recovery', async () => {
  const server = answeringServer();
  const call = await connect(server, { camera: true });
  await call.shareScreen();
  devices.hold = true;
  devices.tracks[1].end();
  await settle();
  devices.hold = false;
  await call.stopScreenShare();
  devices.pending[0].resolve();
  await settle();
  assert.ok(call.localCamera);
  assert.deepEqual(directions(), ['audio sendrecv', 'video sendonly', 'video inactive']);
});

test('close during a recovery leaves nothing open and says nothing', async () => {
  const { call } = await lostCamera();
  const seen = watch(call);
  await call.close();
  devices.pending[0].resolve();
  await pass(4000);
  assert.equal(live().length, 0);
  assert.deepEqual(seen.errors, []);
});

test('restart during a recovery offers the section as it was, and the device joins it', async () => {
  const { call, server } = await lostCamera();
  await call.restart();
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video sendonly']);
  devices.pending[0].resolve();
  await settle();
  assert.ok(sent(1));
  assert.equal(server.posts().length, 2);
});

test('a call lost during a recovery starts over with the section held, and the device goes into the new one', async () => {
  let lost = false;
  const server = fakeServer(request => {
    if (request.method !== 'POST') return { status: 204 };
    if (lost && !request.body.restart_pc) { lost = false; return refusal('unknown_call', 404); }
    return answerTo(request);
  });
  const { call } = await lostCamera(server);
  lost = true;
  await call.restart();
  assert.equal(FakePeerConnection.instances.length, 2);
  assert.deepEqual(sectionsOf(server.posts().at(-1)), ['audio sendrecv', 'video sendonly']);
  devices.pending[0].resolve();
  await settle();
  assert.ok(sent(1));
});

// --- interrupted -------------------------------------------------------------------------------------------------

test('a muted device is reported as interrupted, and opened once more when the page is seen', async () => {
  const call = await connect(answeringServer(), { camera: true });
  await call.shareScreen();
  const seen = watch(call);
  const [, camera, screen] = devices.tracks;

  camera.mute();
  camera.unmute();
  screen.mute();
  assert.deepEqual(seen.local, ['video on interrupted', 'video on', 'screen on interrupted']);

  camera.mute();
  const requests = devices.requests.length;
  document.hide();
  await settle();
  document.show();
  await settle();
  assert.equal(devices.requests.length, requests + 1, 'the camera once, the screen never');
  assert.notEqual(sent(1), camera);
  assert.equal(camera.stopped, true);
  assert.equal(seen.local.at(-1), 'video on');
});

test('an interrupted device is not opened once more over what the page did meanwhile', async () => {
  const call = await connect(answeringServer(), { camera: true });
  devices.tracks[1].mute();
  devices.hold = true;
  document.hide();
  document.show();
  await settle();
  devices.hold = false;
  await call.setCamera(false);
  devices.pending[0].resolve();
  await settle();
  assert.equal(call.localCamera, null);
  assert.equal(live().filter(track => track.kind === 'video').length, 0);
});

test('a page seen again plays every element, and says when the browser refuses', async () => {
  const video = new FakeElement();
  const playback = [];
  await connect(answeringServer(), { receiveVideo: true, videoElement: video, on: { playback: state => playback.push(state) } });
  await settle();
  const plays = video.plays;
  video.blocked = true;
  document.hide();
  document.show();
  await settle();
  assert.equal(video.plays, plays + 1);
  assert.equal(playback.at(-1), 'blocked');
});

// --- a hidden page -----------------------------------------------------------------------------------------------

async function watching(extra = {}) {
  const video = new FakeElement();
  const screen = new FakeElement();
  const call = await connect(answeringServer(), { receiveVideo: true, videoElement: video, screenElement: screen, ...extra });
  const channel = pc().channels[0];
  channel.open();
  await pass(200);
  channel.sent.length = 0;
  const messages = () => channel.sent.splice(0).map(text => JSON.parse(text));
  return { call, video, screen, messages };
}

const paused = source => ({ type: 'video-request', source, paused: true });

test('a page hidden for 5 s asks for no pictures, and for what it wanted as soon as it is seen', async () => {
  const { call, messages } = await watching();
  call.setVideoRequest('camera', { maxWidth: 640 });
  await pass(200);
  messages();

  document.hide();
  await pass(4900);
  assert.deepEqual(messages(), []);
  await pass(400);
  assert.deepEqual(messages(), [{ type: 'video-request', source: 'camera', maxWidth: 640, paused: true }, paused('screen')]);

  // The page's own wish is kept beside it.
  call.setVideoRequest('camera', { maxWidth: 320 });
  await pass(200);
  assert.deepEqual(messages(), [{ type: 'video-request', source: 'camera', maxWidth: 320, paused: true }]);

  document.show();
  await pass(400);
  assert.deepEqual(messages(), [
    { type: 'video-request', source: 'camera', maxWidth: 320, paused: false },
    { type: 'video-request', source: 'screen' },
  ]);
});

test('a picture the page paused stays paused when it is seen again', async () => {
  const { call, messages } = await watching();
  call.setVideoRequest('screen', { paused: true });
  document.hide();
  await pass(5400);
  messages();
  document.show();
  await pass(400);
  assert.equal(messages().find(message => message.source === 'screen').paused, true);
});

test('hidden and seen within the 5 s asks for nothing, and the next 5 s start anew', async () => {
  const { messages } = await watching();
  document.hide();
  await pass(4000);
  document.show();
  await pass(2000);
  document.hide();
  await pass(4000);
  assert.deepEqual(messages(), []);
  await pass(1400);
  assert.equal(messages().length, 2);
});

test('a picture in picture-in-picture is not paused, until it leaves the small window', async () => {
  const video = new EventTarget();
  Object.assign(video, new FakeElement(), { play: async () => {} });
  const { messages } = await watching({ videoElement: video });
  document.pictureInPictureElement = video;
  document.hide();
  await pass(5400);
  assert.deepEqual(messages(), [paused('screen')]);
  document.pictureInPictureElement = null;
  video.dispatchEvent(new Event('leavepictureinpicture'));
  await pass(200);
  assert.deepEqual(messages(), [paused('camera')]);
});

test('only pictures the client plays are paused, and pauseWhenHidden false pauses none', async () => {
  for (const [extra, expected] of [
    [{ videoElement: undefined }, [paused('screen')]],
    [{ playback: false }, []],
    [{ pauseWhenHidden: false }, []],
  ]) {
    devices = fakeDevices();
    const { messages } = await watching(extra);
    document.hide();
    await pass(6000);
    assert.deepEqual(messages(), expected);
    document.show();
  }
});

test('a hidden page pauses pictures, and never the screen\'s sound, sent or received', async () => {
  devices.screenSound = true;
  const { call, messages } = await watching({ screenElement: new FakeElement() });
  await call.shareScreen();
  const sound = () => transceivers().filter(t => t.kind === 'audio')[1];
  const track = sound().sender.track;
  document.hide();
  await pass(6000);
  assert.deepEqual(messages().map(message => message.source).sort(), ['camera', 'screen']);
  assert.equal(sound().sender.track, track);
  assert.equal(track.stopped, false);
  assert.equal(sound().direction, 'sendrecv');
  assert.ok(call.remoteScreenAudio);
  document.show();
});

// --- without a network -------------------------------------------------------------------------------------------

/** A server whose offers after the first do what `mode` says: 'answer', 'silent', or a reply. */
function network(mode = 'silent') {
  const net = { mode, times: [], signals: [] };
  const server = fakeServer((request, index) => {
    if (request.method !== 'POST') return { status: 204 };
    if (index === 0) return answerTo(request);
    net.times.push(Date.now() - net.since);
    if (net.mode === 'silent') return new Promise(() => {});
    return net.mode === 'answer' ? answerTo(request) : net.mode(request);
  });
  const fetch = (url, init) => {
    if (init.method === 'POST') net.signals.push(init.signal);
    return server.fetch(url, init);
  };
  return Object.assign(net, { server: { ...server, fetch }, since: 0 });
}

async function dropped(mode, extra) {
  const net = network(mode);
  const call = await connect(net.server, { microphone: false, ...extra });
  pc().setConnectionState('connected');
  const seen = watch(call);
  net.since = Date.now();
  return { net, call, seen };
}

const lostWay = () => ({ status: 502, contentType: 'text/html', body: 'bad gateway' });

test('tries come after 0.5, 1, 2 and then every 5 s, for two minutes', async () => {
  const { net, call, seen } = await dropped(lostWay);
  pc().setConnectionState('failed');
  await pass(140_000);
  assert.deepEqual(net.times.slice(0, 6), [500, 1500, 3500, 8500, 13500, 18500]);
  assert.ok(net.times.at(-1) <= 120_000 && net.times.at(-1) > 114_000, `${net.times.at(-1)}`);
  assert.equal(call.state, 'failed');
  assert.deepEqual(seen.states, ['connecting', 'failed']);
});

test('reconnect.limitMs sets how long, and connected ends the tries', async () => {
  const short = await dropped(lostWay, { reconnect: { limitMs: 4000 } });
  pc().setConnectionState('failed');
  await pass(20_000);
  assert.deepEqual(short.net.times, [500, 1500, 3500]);
  assert.equal(short.call.state, 'failed');

  const long = await dropped(lostWay);
  pc().setConnectionState('failed');
  await pass(1000);
  pc().setConnectionState('connected');
  await pass(20_000);
  assert.equal(long.net.times.length, 1);
  assert.equal(long.call.state, 'connected');
});

test('after the two minutes a network that is back starts the tries anew, and a refusal stays one', async () => {
  for (const [sign, what] of [
    [() => page.dispatchEvent(new Event('online')), 'online'],
    [() => document.dispatchEvent(new Event('resume')), 'woke'],
    [() => { document.hide(); document.show(); }, 'seen'],
  ]) {
    const { net, call, seen } = await dropped(lostWay);
    pc().setConnectionState('failed');
    await pass(140_000);
    const before = net.times.length;
    assert.equal(call.state, 'failed');
    net.mode = 'answer';
    sign();
    await pass(2300);
    assert.equal(net.times.length, before + 1);
    assert.deepEqual(seen.states, ['connecting', 'failed', 'connecting']);
    pc().setConnectionState('connected');
    const happened = (await call.stats()).reconnects.map(event => event.what);
    assert.deepEqual([happened[0], ...happened.slice(-4)], ['dropped', what, 'dropped', 'answered', 'connected']);
    assert.ok(happened.includes('stopped'));
    await call.close();
  }

  const { net } = await dropped(() => refusal('offer_rejected', 400));
  pc().setConnectionState('failed');
  await pass(1000);
  page.dispatchEvent(new Event('online'));
  await pass(30_000);
  assert.equal(net.times.length, 1);
});

test('the waits differ from page to page by half their length either way', async () => {
  const first = [];
  for (const drawn of [0, 0.5, 0.999]) {
    Math.random.mock.mockImplementation(() => drawn);
    const { net, call } = await dropped(lostWay);
    pc().setConnectionState('failed');
    await pass(20_000);
    first.push(net.times[0]);
    await call.close();
  }
  assert.ok(first[0] >= 250 && first[0] <= 300 && first[1] === 500 && first[2] >= 700 && first[2] <= 800, `${first}`);
});

test('200 pages that hear of the network in the same moment ask over half a second', async () => {
  const asked = [];
  for (let page200 = 0; page200 < 200; page200++) {
    Math.random.mock.mockImplementation(() => 0.5);
    const { net, call } = await dropped(lostWay);
    pc().setConnectionState('failed');
    await pass(140_000);
    const before = net.times.length, from = net.times.at(-1);
    Math.random.mock.mockImplementation(() => page200 / 200);
    page.dispatchEvent(new Event('online'));
    await pass(2600);
    assert.ok(net.times.length > before);
    asked.push(net.times[before] - from);
    await call.close();
  }
  assert.ok(Math.max(...asked) - Math.min(...asked) >= 400, `${Math.min(...asked)} to ${Math.max(...asked)}`);
});

test('the record keeps the last 60 events and says what the browser knew', async () => {
  const { call } = await dropped(lostWay);
  pc().setConnectionState('failed');
  document.hide();
  await pass(1000);
  const [dropEvent, tried] = (await call.stats()).reconnects;
  assert.deepEqual({ ...dropEvent, at: 0 }, { at: 0, what: 'dropped', online: true, visible: true });
  assert.equal(tried.what, 'failed');
  assert.equal(tried.reason, 'unexpected_response');
  assert.equal(tried.visible, false);
  assert.equal(typeof tried.tookMs, 'number');
  for (let i = 0; i < 100; i++) document.dispatchEvent(new Event('resume'));
  assert.equal((await call.stats()).reconnects.length, 60);
  document.show();
});

test('the connection the server knows is closed only once the one in its place is answered', async () => {
  let refused = 2;
  const { net, call } = await dropped(request => !request.body.restart_pc ? refusal('unknown_call', 404)
    : refused-- > 0 ? lostWay() : answerTo(request));
  const known = pc();
  known.setConnectionState('failed');
  await pass(900);
  assert.notEqual(pc(), known);
  const second = pc();
  assert.equal(known.closed, false, 'closing it would hang up');
  await pass(1000);
  assert.equal(known.closed, false);
  assert.equal(second.closed, true, 'one that was never answered says nothing to anybody');
  await pass(5000);
  assert.equal(known.closed, true);
  assert.equal(FakePeerConnection.instances.filter(one => !one.closed).length, 1);

  await call.close();
  assert.equal(FakePeerConnection.instances.filter(one => !one.closed).length, 0);
  assert.ok(net.times.length >= 4);
});

// --- back to the same call ------------------------------------------------------------------------------------------

/** A server that gives each call a token and says what it was sent. `waits`: whether it still has the call. */
function tokens(connection = 'connection_lost') {
  const state = { waits: true, connection, calls: 0, bodies: [] };
  const fresh = request => {
    state.calls++;
    const reply = answerTo(request);
    return { ...reply, body: { ...reply.body, pc_id: `pc_${state.calls}`, resume_token: `token-${state.calls}` } };
  };
  state.server = fakeServer(request => {
    state.bodies.push([request.method, request.body]);
    if (request.method !== 'POST') return { status: 204 };
    const { pc_id: id, restart_pc: restart, resume_token: token } = request.body;
    if (!id) return fresh(request);
    if (!restart) return state.connection ? refusal(state.connection, 409) : answerTo(request);
    if (!state.waits) return fresh(request);
    if (token !== `token-${state.calls}`) return refusal('resume_denied', 403);
    const reply = answerTo(request);
    return { ...reply, body: { ...reply.body, pc_id: id } };
  });
  return state;
}

test('a page whose connection is over returns to its call with the token, and hears of no new one', async () => {
  const state = tokens();
  const call = await connect(state.server, { microphone: false });
  const seen = watch(call);
  const known = pc();
  known.setConnectionState('connected');
  known.setConnectionState('failed');
  await pass(1000);
  const offers = state.bodies.filter(([method]) => method === 'POST').map(([, body]) => body);
  assert.deepEqual(offers.map(body => [body.pc_id ?? null, body.restart_pc ?? false, body.resume_token ?? null]),
    [[null, false, null], ['pc_1', false, 'token-1'], ['pc_1', true, 'token-1']]);
  pc().setConnectionState('connected');
  await settle();
  assert.equal(state.calls, 1);
  assert.deepEqual(seen.restarted, []);
  assert.deepEqual(seen.errors, []);
  assert.equal(call.state, 'connected');
  const record = (await call.stats()).reconnects;
  assert.ok(record.some(event => event.what === 'returned') && !record.some(event => event.what === 'restarted'));
  assert.ok(!JSON.stringify(record).includes('token') && !JSON.stringify(record).includes('pc_1'));

  await call.close();
  const [method, body] = state.bodies.at(-1);
  assert.deepEqual([method, body.pc_id, body.resume_token], ['DELETE', 'pc_1', 'token-1']);
});

test('what the page set on its senders goes on with the new connection, and what the server asked does not', async () => {
  const state = tokens();
  const call = await connect(state.server, { microphone: false, camera: true });
  const seen = watch(call);
  const cameraOf = one => one.getTransceivers().find(t => t.receiver.track.kind === 'video').sender;
  const parameters = cameraOf(call.peerConnection).getParameters();
  parameters.degradationPreference = 'maintain-resolution';
  Object.assign(parameters.encodings[0], { maxBitrate: 900_000, scaleResolutionDownBy: 4, maxFramerate: 5, active: false, ssrc: 1234 });
  await cameraOf(call.peerConnection).setParameters(parameters);
  pc().setConnectionState('connected');
  for (let i = 0; i < 2; i++) {
    const before = pc();
    before.setConnectionState('failed');
    await pass(2000);
    assert.notEqual(pc(), before);
    const sender = cameraOf(pc());
    assert.equal(sender.getParameters().degradationPreference, 'maintain-resolution');
    assert.deepEqual(sender.getParameters().encodings, [{ priority: 'low', maxBitrate: 900_000, active: true }]);
    pc().setConnectionState('connected');
    await settle();
  }
  assert.deepEqual(seen.errors, []);
});

test('a call that is gone is replaced by a new one, with its id and token', async () => {
  const state = tokens('unknown_call');
  const call = await connect(state.server, { microphone: false });
  const seen = watch(call);
  pc().setConnectionState('connected');
  state.waits = false;
  pc().setConnectionState('failed');
  await pass(1000);
  assert.deepEqual(seen.restarted, ['pc_2']);
  await call.close();
  assert.deepEqual([state.bodies.at(-1)[1].pc_id, state.bodies.at(-1)[1].resume_token], ['pc_2', 'token-2']);
});

test('a page the server does not take back asks for a call like any other, once', async () => {
  const state = tokens();
  const call = await connect(state.server, { microphone: false });
  const seen = watch(call);
  pc().setConnectionState('connected');
  state.calls = 7;
  pc().setConnectionState('failed');
  await pass(1000);
  const last = state.bodies.filter(([method]) => method === 'POST').at(-1)[1];
  assert.deepEqual([last.pc_id ?? null, last.resume_token ?? null], [null, null]);
  assert.deepEqual(seen.restarted, ['pc_8']);
  assert.deepEqual(seen.errors, []);
});

test('each request has 5 s and is then aborted, and the tries go on', async () => {
  const { net, seen } = await dropped('silent');
  pc().setConnectionState('failed');
  await pass(600);
  assert.equal(net.signals.at(-1).aborted, false);
  await pass(4800);
  assert.equal(net.signals.at(-1).aborted, false);
  await pass(200);
  assert.equal(net.signals.at(-1).aborted, true);
  assert.deepEqual(seen.errors, ['network']);
  await pass(1100);
  assert.equal(net.times.length, 2);
});

test('a change of the page\'s that hangs is aborted after 5 s and does not hold up the tries', async () => {
  const { net, call } = await dropped('silent');
  const camera = assert.rejects(call.setCamera(true), error => error.reason === 'network');
  await settle();
  pc().setConnectionState('failed');
  await pass(5100);
  await camera;
  assert.equal(call.localCamera, null);
  net.mode = 'answer';
  await pass(100);
  assert.equal(pc().restarts, 1);
});

test('a refusal ends the tries', async () => {
  const { net, call, seen } = await dropped(() => refusal('invalid_state'));
  pc().setConnectionState('failed');
  await pass(30_000);
  assert.equal(net.times.length, 1);
  assert.equal(call.state, 'failed');
  assert.deepEqual(seen.errors, ['invalid_state']);
  pc().setConnectionState('disconnected');
  page.dispatchEvent(new Event('online'));
  await pass(10_000);
  assert.equal(net.times.length, 1);
  assert.equal(call.state, 'failed');
});

test('online with a broken connection: 2 s for ICE, then the hanging try is given up for a new one', async () => {
  const { net, seen } = await dropped('silent');
  pc().setConnectionState('disconnected');
  await pass(3000);
  assert.equal(net.times.length, 1, 'the first try hangs');
  const hanging = net.signals.at(-1);
  net.mode = 'answer';
  page.dispatchEvent(new Event('online'));
  await pass(2200);
  assert.equal(hanging.aborted, false);
  await pass(100);
  assert.equal(hanging.aborted, true);
  await pass(100);
  assert.equal(net.times.length, 2);
  assert.ok(net.times[1] <= 5400, `${net.times[1]}`);
  assert.deepEqual(seen.errors, [], 'giving up a request is no error');
});

test('online before the drop counts as one brings a try at once, without the grace and the first wait', async () => {
  const { net } = await dropped('answer', { reconnect: { disconnectedGraceMs: 60_000 } });
  pc().setConnectionState('disconnected');
  page.dispatchEvent(new Event('online'));
  await pass(2400);
  assert.equal(net.times.length, 1);
  assert.ok(net.times[0] >= 2250 && net.times[0] <= 2400, `${net.times[0]}`);
});

test('ICE that recovers within the 2 s needs no try, and online on a good connection does nothing', async () => {
  const { net } = await dropped('answer', { reconnect: { disconnectedGraceMs: 60_000 } });
  page.dispatchEvent(new Event('online'));
  await pass(3000);
  pc().setConnectionState('disconnected');
  page.dispatchEvent(new Event('online'));
  await pass(1000);
  pc().setConnectionState('connected');
  await pass(10_000);
  assert.deepEqual(net.times, []);
});

test('a page that wakes gives up the try in flight; one that is only seen again does not', async () => {
  for (const [event, givenUp] of [[() => document.dispatchEvent(new Event('resume')), true], [() => { document.hide(); document.show(); }, false]]) {
    const { net } = await dropped('silent');
    pc().setConnectionState('failed');
    await pass(600);
    const hanging = net.signals.at(-1);
    event();
    await pass(2400);
    assert.equal(hanging.aborted, givenUp);
    assert.equal(net.times.length, givenUp ? 2 : 1);
    await calls.at(-1).close();
  }
});

test('restart overtakes a hanging try', async () => {
  const { net, call, seen } = await dropped('silent');
  pc().setConnectionState('failed');
  await pass(600);
  const hanging = net.signals.at(-1);
  net.mode = 'answer';
  await call.restart();
  assert.equal(hanging.aborted, true);
  assert.equal(net.times.length, 2);
  assert.deepEqual(seen.errors, []);
});

test('close aborts a hanging request at once, and nothing is tried after it', async () => {
  const { net, call, seen } = await dropped('silent');
  pc().setConnectionState('failed');
  await pass(600);
  await call.close();
  assert.equal(net.signals.at(-1).aborted, true);
  page.dispatchEvent(new Event('online'));
  await pass(30_000);
  assert.equal(net.times.length, 1);
  assert.deepEqual(seen.errors, []);
});

test('a server that no longer knows the call: a new one, and restarted says so once', async () => {
  const { net, call, seen } = await dropped(request => request.body.restart_pc ? answerTo(request) : refusal('unknown_call', 404));
  pc().setConnectionState('failed');
  await pass(600);
  assert.equal(net.times.length, 2);
  assert.equal(FakePeerConnection.instances.length, 2);
  assert.deepEqual(seen.restarted, ['pc_test']);
  pc().setConnectionState('connected');
  await pass(20_000);
  assert.equal(net.times.length, 2);
  assert.equal(call.state, 'connected');
});

test('a lost reply to the offer that starts over still ends in one new call, and restarted', async () => {
  let replies = 0;
  const { net, seen } = await dropped(request => {
    if (!request.body.restart_pc) return refusal('unknown_call', 404);
    return replies++ === 0 ? new Promise(() => {}) : answerTo(request);
  });
  pc().setConnectionState('failed');
  await pass(18_000);
  assert.ok(net.times.length >= 3);
  assert.deepEqual(seen.restarted, ['pc_test']);
});

test('a connection whose encryption failed: a new call at the next try, though the server still has the old one', async () => {
  let replies = 0;
  const { net, call, seen } = await dropped(request =>
    request.body.restart_pc && replies++ === 0 ? lostWay() : answerTo(request));
  const old = pc();
  old.setConnectionState('failed');
  await pass(600);
  assert.equal(net.server.requests.at(-1).body.restart_pc, undefined);
  assert.equal(FakePeerConnection.instances.length, 1);

  // Whatever is tried from here on asks for a new call, also after a reply that was lost: the server may still have the old one.
  const before = net.server.requests.length;
  for (const transceiver of old.getTransceivers()) transceiver.sender.transport = { state: 'failed' };
  await pass(12_000);
  const offers = net.server.requests.slice(before).filter(request => request.method === 'POST').map(request => request.body);
  assert.ok(offers.length >= 2, `${offers.length}`);
  assert.deepEqual(offers.slice(0, 2).map(body => [body.restart_pc, body.pc_id]), [[true, 'pc_test'], [true, 'pc_test']]);
  assert.deepEqual(seen.restarted, ['pc_test']);
  assert.equal(old.closed, true);
  pc().setConnectionState('connected');
  await pass(20_000);
  assert.equal(call.state, 'connected');
});

test('a try that hung is followed at once, so that a network that is back is used within 6 s', async () => {
  const { net } = await dropped('silent');
  pc().setConnectionState('failed');
  await pass(30_000);
  for (let i = 3; i < net.times.length; i++) {
    const apart = net.times[i] - net.times[i - 1];
    assert.ok(apart >= 5000 && apart <= 6000, `${net.times}`);
  }
  assert.ok(net.times.length >= 5, `${net.times}`);
});

test('a new call asked for on a network that is gone: given up after 5, 10 and then 15 s, and the whole time once the server was heard', async () => {
  const offers = [];
  const { net } = await dropped(request => {
    if (request.body.restart_pc) offers.push(Date.now() - net.since);
    return new Promise(() => {});
  });
  for (const transceiver of pc().getTransceivers()) transceiver.sender.transport = { state: 'failed' };
  pc().setConnectionState('failed');
  await pass(70_000);
  // The server was heard before the drop: the first has the whole time.
  const apart = offers.slice(1).map((at, i) => at - offers[i]);
  for (const [i, limit] of [15_000, 5000, 10_000, 15_000].entries()) {
    assert.ok(apart[i] >= limit && apart[i] <= limit + 2100, `${i}: ${apart}`);
  }
});

test('a server that gathers for longer than 5 s still gets to answer the offer that starts over', async () => {
  const { net, seen } = await dropped(request => request.body.restart_pc
    ? new Promise(resolve => setTimeout(() => resolve(answerTo(request)), 6000)) : refusal('unknown_call', 404));
  pc().setConnectionState('failed');
  await pass(8000);
  assert.equal(net.times.length, 2);
  assert.deepEqual(seen.restarted, ['pc_test']);
  assert.deepEqual(seen.errors, []);
});

test('candidates that hang are given up after 5 s and do not hold up what follows', async () => {
  const server = answeringServer();
  const signals = [];
  const fetch = (url, init) => init.method === 'PATCH' && signals.push(init.signal) === 1
    ? new Promise(() => {}) : server.fetch(url, init);
  const call = await connect({ ...server, fetch }, { microphone: false });
  const seen = watch(call);
  pc().candidate('candidate:2 1 udp 1 203.0.113.5 40000 typ host');
  await settle();
  const restarted = call.restart();
  await pass(5100);
  await restarted;
  assert.equal(signals[0].aborted, true);
  assert.deepEqual(seen.errors, ['network']);
});
