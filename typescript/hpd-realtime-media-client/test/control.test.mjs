// Hand-written runtime tests of the control channel: receive requests both ways, and receiving turned on and off.
import assert from 'node:assert/strict';
import { beforeEach, test } from 'node:test';
import { setTimeout as sleep } from 'node:timers/promises';
import { RealtimeCall, RealtimeMediaError } from '../dist/index.js';
import { sourceSize } from '../dist/browser.js';
import { parseRequest } from '../dist/control.js';
import {
  FakeElement, FakePeerConnection, FakeStream, FakeTrack, answeringServer, fakeDevices, fakeServer, answerTo,
  sectionsOf, tick, until,
} from './fake-webrtc.mjs';

globalThis.MediaStream = FakeStream;

let devices;
let calls = [];
beforeEach(async () => {
  // An open call keeps looking at its source's size.
  await Promise.all(calls.splice(0).map(call => call.close()));
  FakePeerConnection.instances = [];
  FakePeerConnection.answer = () => 'sendrecv';
  FakePeerConnection.media = true;
  devices = fakeDevices();
});
test.after(() => Promise.all(calls.splice(0).map(call => call.close())));

async function connect(extra = {}, server = answeringServer()) {
  const call = await RealtimeCall.connect({
    endpoint: '/offer',
    fetch: server.fetch,
    gatheringTimeoutMs: 50,
    reconnect: false,
    createPeerConnection: configuration => new FakePeerConnection(configuration),
    getUserMedia: devices.getUserMedia,
    getDisplayMedia: devices.getDisplayMedia,
    ...extra,
  });
  calls.push(call);
  return call;
}

const pc = () => FakePeerConnection.instances.at(-1);
const channel = () => pc().channels[0];
const sender = index => pc().transceivers[index].sender;
const asks = (source, rest) => ({ type: 'video-request', source, ...rest });
const sent = () => channel().sent.map(message => JSON.parse(message));
const encoding = index => sender(index).parameters.encodings[0];
const reason = expected => error => error instanceof RealtimeMediaError && error.reason === expected;

/** Makes the camera's track report a size. */
function sized(index, width, height) {
  const track = sender(index).track;
  track.getSettings = () => ({ width, height });
}

test('an audio call has no channel', async () => {
  await connect();
  assert.equal(pc().channels.length, 0);
});

test('a call with video opens the channel hpd, negotiated with id 100, also when video comes later', async () => {
  const call = await connect();
  await call.setCamera(true);
  await call.shareScreen();
  assert.deepEqual(pc().channels.map(c => [c.label, c.init]), [['hpd', { negotiated: true, id: 100 }]]);
  FakePeerConnection.instances = [];
  await connect({ receiveVideo: true });
  assert.equal(pc().channels.length, 1);
});

test('until the server asks, the page sends as it does by itself', async () => {
  await connect({ camera: true });
  channel().open();
  await sleep(20);
  assert.deepEqual(sender(1).applied, []);
  assert.deepEqual(channel().sent, []);
});

test('the server\'s request is applied: pause, scale from the source\'s size, frame rate, and everything again', async () => {
  await connect({ camera: true });
  sized(1, 1280, 720);
  channel().open();

  channel().receive(asks('camera', { paused: true }));
  await until(() => sender(1).applied.length === 1);
  assert.equal(encoding(1).active, false);
  assert.equal(encoding(1).priority, 'low', 'the rest of the encoding stays');

  channel().receive(asks('camera', { maxWidth: 320, maxFrameRate: 10, paused: false }));
  await until(() => sender(1).applied.length === 2);
  assert.equal(encoding(1).active, true);
  assert.ok(Math.abs(encoding(1).scaleResolutionDownBy - 4) < 1e-6 && encoding(1).scaleResolutionDownBy <= 4);
  assert.equal(Math.floor(1280 / encoding(1).scaleResolutionDownBy), 320);
  assert.equal(encoding(1).maxFramerate, 10);

  channel().receive(asks('camera', { maxWidth: 4000, maxHeight: 180 }));
  await until(() => sender(1).applied.length === 3);
  assert.equal(Math.floor(720 / encoding(1).scaleResolutionDownBy), 180);
  assert.equal(encoding(1).maxFramerate, undefined);

  channel().receive(asks('camera', {}));
  await until(() => sender(1).applied.length === 4);
  assert.equal(encoding(1).scaleResolutionDownBy, 1);
});

test('the scale is computed again when the source changes its size', async () => {
  await connect({ camera: true });
  sized(1, 640, 480);
  channel().open();
  channel().receive(asks('camera', { maxWidth: 320 }));
  await until(() => sender(1).applied.length === 1);
  assert.equal(Math.floor(640 / encoding(1).scaleResolutionDownBy), 320);

  sized(1, 1280, 960);
  await sleep(700);
  assert.equal(Math.floor(1280 / encoding(1).scaleResolutionDownBy), 320);
  assert.equal(sender(1).applied.length, 2, 'nothing is set while nothing changes');
});

test('a request for the screen before it is shared holds once it is', async () => {
  const call = await connect({ camera: true });
  channel().open();
  channel().receive(asks('screen', { paused: true }));
  await call.shareScreen();
  await until(() => sender(2).applied.length === 1);
  assert.equal(encoding(2).active, false);
  assert.deepEqual(sender(1).applied, []);
});

test('one call at a time for each sender, and the newest request wins', async () => {
  await connect({ camera: true });
  sized(1, 640, 480);
  channel().open();
  sender(1).hold = true;
  channel().receive(asks('camera', { paused: true }));
  await until(() => sender(1).held.length === 1);
  for (const rate of [5, 6, 7]) {
    channel().receive(asks('camera', { maxFrameRate: rate }));
  }
  await sleep(20);
  assert.equal(sender(1).held.length, 1, 'nothing overlaps');
  sender(1).hold = false;
  sender(1).held.shift()();
  await until(() => sender(1).applied.length === 2);
  await sleep(20);
  assert.deepEqual(sender(1).applied.map(e => [e.active, e.maxFramerate]), [[false, undefined], [true, 7]]);
});

test('a setParameters that is refused is tried again, and said only when it keeps failing', async () => {
  const errors = [];
  await connect({ camera: true, on: { error: error => errors.push(error) } });
  channel().open();
  sender(1).fail = 1;
  channel().receive(asks('camera', { paused: true }));
  await sleep(700);
  assert.equal(encoding(1).active, false);
  assert.deepEqual(errors, []);
  sender(1).fail = 1000;
  channel().receive(asks('camera', {}));
  await sleep(2800);
  assert.equal(errors.length, 1);
});

test('what is not a request is ignored, and a value out of bounds counts as not set', () => {
  assert.equal(parseRequest('{'), null);
  assert.equal(parseRequest('null'), null);
  assert.equal(parseRequest('[]'), null);
  assert.equal(parseRequest(new ArrayBuffer(4)), null);
  assert.equal(parseRequest(JSON.stringify({ type: 'other', source: 'camera' })), null);
  assert.equal(parseRequest(JSON.stringify(asks('microphone', {}))), null);
  const pad = length => JSON.stringify(asks('camera', { pad: 'x'.repeat(length) }));
  const overhead = pad(0).length;
  assert.notEqual(parseRequest(pad(1024 - overhead)), null);
  assert.equal(parseRequest(pad(1025 - overhead)), null);
  assert.equal(parseRequest(JSON.stringify(asks('camera', { pad: 'é'.repeat(600) }))), null, 'bytes, not characters');
  assert.deepEqual(parseRequest(JSON.stringify(asks('screen', { maxWidth: 15, maxHeight: 16.5, maxFrameRate: 121, paused: 1, later: {} }))),
    { source: 'screen', request: { maxWidth: undefined, maxHeight: undefined, maxFrameRate: undefined, paused: false } });
});

test('more than twenty messages in a second close the channel, and what was asked ends', async () => {
  await connect({ camera: true });
  channel().open();
  channel().receive(asks('camera', { paused: true }));
  await until(() => sender(1).applied.length === 1);
  for (let i = 2; i <= 20; i++) channel().receive('{}');
  assert.equal(channel().readyState, 'open');
  channel().receive('{}');
  assert.equal(channel().readyState, 'closed');
  await until(() => encoding(1).active === true);
});

test('setVideoRequest is kept until the channel opens, then sent, the newest of each source', async () => {
  const call = await connect({ receiveVideo: true });
  call.setVideoRequest('camera', { maxWidth: 640, maxHeight: 360 });
  call.setVideoRequest('camera', { maxWidth: 320 });
  call.setVideoRequest('screen', { paused: true });
  assert.deepEqual(channel().sent, []);
  channel().open();
  assert.deepEqual(sent(), [asks('camera', { maxWidth: 320, paused: false }), asks('screen', { paused: true })]);

  // Many changes at once: at most one more message goes at once, and the last follows.
  for (let width = 100; width < 200; width++) call.setVideoRequest('camera', { maxWidth: width });
  assert.equal(channel().sent.length, 2);
  await sleep(400);
  assert.deepEqual(sent().slice(2), [asks('camera', { maxWidth: 199, paused: false })]);
});

test('setVideoRequest refuses what the server would not read, and a closed call', async () => {
  const call = await connect({ receiveVideo: true });
  assert.throws(() => call.setVideoRequest('camera', { maxWidth: 15 }), RangeError);
  assert.throws(() => call.setVideoRequest('camera', { maxHeight: 8193 }), RangeError);
  assert.throws(() => call.setVideoRequest('camera', { maxFrameRate: 0 }), RangeError);
  await call.close();
  assert.throws(() => call.setVideoRequest('camera', {}), reason('invalid_state'));
  await assert.rejects(call.setReceiveVideo(true), reason('invalid_state'));
  await assert.rejects(call.setReceiveAudio(true), reason('invalid_state'));
});

test('a call that starts over sends the page\'s wishes again and forgets the server\'s', async () => {
  let posts = 0;
  const server = fakeServer(request => {
    if (request.method !== 'POST') return { status: 204 };
    return ++posts === 2
      ? { status: 404, contentType: 'application/problem+json', body: { reason: 'unknown_call', status: 404, title: 'x', type: 'x' } }
      : answerTo(request);
  });
  const call = await connect({ camera: true, receiveVideo: true }, server);
  channel().open();
  call.setVideoRequest('camera', { maxWidth: 320 });
  channel().receive(asks('camera', { paused: true }));
  await until(() => sender(1).applied.length === 1);

  await call.restart();
  assert.equal(FakePeerConnection.instances.length, 2);
  channel().open();
  assert.deepEqual(sent(), [asks('camera', { maxWidth: 320, paused: false })]);
  await sleep(700);
  assert.deepEqual(sender(1).applied, [], 'the new call asked nothing');
});

test('setReceiveVideo adds the sections and offers, without restarting ICE, and takes them back', async () => {
  const server = answeringServer();
  const call = await connect({}, server);
  await call.setReceiveVideo(true);
  assert.equal(pc().restarts, 0);
  assert.equal(FakePeerConnection.instances.length, 1);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video recvonly', 'video recvonly', 'audio recvonly']);
  assert.equal(pc().channels.length, 1);
  assert.notEqual(call.remoteVideo, null);

  await call.setReceiveVideo(false);
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv', 'video inactive', 'video inactive', 'audio inactive']);
  assert.equal(call.remoteVideo, null);
  assert.notEqual(call.remoteAudio, null);

  await call.setReceiveVideo(true);
  assert.deepEqual(sectionsOf(server.posts()[3]), ['audio sendrecv', 'video recvonly', 'video recvonly', 'audio recvonly']);
});

test('setReceiveVideo widens the camera\'s section and adds the screen\'s', async () => {
  const server = answeringServer();
  const call = await connect({ camera: true }, server);
  await call.setReceiveVideo(true);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendrecv', 'video sendrecv', 'video recvonly', 'audio recvonly']);
});

test('setReceiveVideo rejects when the server refuses video, at once the next time', async () => {
  const call = await connect();
  FakePeerConnection.answer = transceiver => transceiver.kind === 'video' ? 'refuse' : 'sendrecv';
  await assert.rejects(call.setReceiveVideo(true), reason('media_not_supported'));
  await assert.rejects(call.setReceiveVideo(true), reason('media_not_supported'));
});

test('setReceiveAudio changes the direction and mutes the element, and takes back only its own mute', async () => {
  const server = answeringServer();
  const element = new FakeElement();
  const call = await connect({ videoElement: element }, server);
  assert.equal(element.muted, false);
  await call.setReceiveAudio(false);
  assert.equal(element.muted, true);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['audio sendonly']);
  await call.setReceiveAudio(true);
  assert.equal(element.muted, false);
  assert.deepEqual(sectionsOf(server.posts()[2]), ['audio sendrecv']);
});

test('setReceiveAudio adds the audio section a call did not offer', async () => {
  const server = answeringServer();
  const call = await connect({ microphone: false, receiveAudio: false, camera: true }, server);
  await call.setReceiveAudio(true);
  assert.deepEqual(sectionsOf(server.posts()[1]), ['video sendonly', 'audio recvonly']);
});

test('the source\'s size is what the browser reports: its media-source, else the track\'s settings', async () => {
  const track = new FakeTrack('video');
  track.getSettings = () => ({ width: 640, height: 480 });
  const sender = reports => ({ track, getStats: async () => new Map(reports.map((r, i) => [String(i), r])) });
  assert.deepEqual(await sourceSize(sender([{ type: 'media-source', width: 1280, height: 720 }])), { width: 1280, height: 720 });
  assert.deepEqual(await sourceSize(sender([{ type: 'media-source' }])), { width: 640, height: 480 });
  assert.deepEqual(await sourceSize(sender([])), { width: 640, height: 480 });
  assert.deepEqual(await sourceSize({ track, getStats: async () => { throw new Error('no'); } }), { width: 640, height: 480 });
  track.getSettings = () => ({});
  assert.equal(await sourceSize(sender([])), null);
});

const picture = (source, number, ended) => JSON.stringify({ type: 'video-picture', source, number, ended });

/** A call that receives both pictures, with its channel open and what `track` said of them. */
async function watching() {
  const call = await connect({ receiveVideo: true });
  channel().open();
  const events = [];
  call.on('track', event => events.push([event.kind, event.stream?.getTracks().length ?? 0]));
  assert.ok(call.remoteVideo && call.remoteScreen);
  return { call, events };
}

test('a picture the server ends is a null track, and the stream again when the next one starts', async () => {
  const { call, events } = await watching();
  const track = call.remoteVideo.getTracks()[0];

  channel().receive(picture('camera', 1, true));
  assert.equal(call.remoteVideo, null);
  assert.ok(call.remoteScreen && call.remoteAudio);
  channel().receive(picture('camera', 2, false));
  assert.deepEqual(call.remoteVideo.getTracks(), [track]);
  assert.deepEqual(events, [['video', 0], ['video', 1]]);

  channel().receive(picture('screen', 1, true));
  assert.equal(call.remoteScreen, null);
});

test('an end that comes late does not blank a picture that began since, and what is not whole is ignored', async () => {
  const { call, events } = await watching();

  channel().receive(picture('camera', 2, false));
  channel().receive(picture('camera', 1, true));
  channel().receive(picture('camera', 2, true));
  channel().receive('{"type":"video-picture","source":"camera","ended":true}');
  channel().receive('{"type":"video-picture","source":"camera","number":-3,"ended":true}');
  channel().receive('{"type":"video-picture","source":"camera","number":9,"ended":1}');
  channel().receive(picture('microphone', 9, true));

  assert.ok(call.remoteVideo);
  assert.deepEqual(events, []);
});

test('when the channel closes the last picture is shown again', async () => {
  const { call } = await watching();
  channel().receive(picture('camera', 1, true));
  assert.equal(call.remoteVideo, null);

  // More than twenty messages in a second close it.
  for (let i = 0; i < 21; i++) channel().receive('{}');

  assert.equal(channel().readyState, 'closed');
  assert.ok(call.remoteVideo);
});
