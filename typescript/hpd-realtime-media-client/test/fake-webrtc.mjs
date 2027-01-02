// Hand-written test support: a scripted RTCPeerConnection, devices, elements and signaling server for Node. The
// transceivers behave as Chromium 158 was measured to: a rejected section reads `stopped` and refuses changes, and a
// received track is muted until media arrives.

export class FakeTrack extends EventTarget {
  static next = 0;

  constructor(kind = 'audio', { deviceId = '', muted = false } = {}) {
    super();
    this.id = `track${++FakeTrack.next}`;
    this.kind = kind;
    this.deviceId = deviceId;
    this.muted = muted;
    this.readyState = 'live';
    this.contentHint = '';
  }
  get stopped() { return this.readyState === 'ended'; }
  getSettings() { return { deviceId: this.deviceId }; }
  // As in a browser, stop() raises no 'ended' event.
  stop() { this.readyState = 'ended'; }
  /** The device was unplugged, or the browser's "Stop sharing" was pressed. */
  end() { this.readyState = 'ended'; this.dispatchEvent(new Event('ended')); }
  /** The system or a switch took the device away for a while. */
  mute() {
    if (this.muted) return;
    this.muted = true;
    this.dispatchEvent(new Event('mute'));
  }
  unmute() {
    if (!this.muted) return;
    this.muted = false;
    this.dispatchEvent(new Event('unmute'));
  }
}

export class FakeStream {
  constructor(tracks = []) { this.tracks = [...tracks]; }
  getTracks() { return [...this.tracks]; }
  getAudioTracks() { return this.tracks.filter(track => track.kind === 'audio'); }
  getVideoTracks() { return this.tracks.filter(track => track.kind === 'video'); }
  addTrack(track) { if (!this.tracks.includes(track)) this.tracks.push(track); }
  removeTrack(track) { this.tracks = this.tracks.filter(other => other !== track); }
}

export const microphoneStream = () => new FakeStream([new FakeTrack('audio')]);
export const cameraStream = () => new FakeStream([new FakeTrack('video')]);

/** `getUserMedia` and `getDisplayMedia`; with `hold`, each request waits until the test settles it. */
export function fakeDevices() {
  const devices = {
    requests: [],
    tracks: [],
    hold: false,
    pending: [],
    fail: null,
    /** The devices plugged in, by kind, the default first. */
    present: { audio: ['audio-device'], video: ['video-device'] },
    /** Ids of devices that are there and cannot be opened. */
    broken: new Set(),
    /** Raises `devicechange`; with it, the list and the permission, a call's device options. */
    changes: new EventTarget(),
    /** Whether a screen share gives sound when it is asked for. */
    screenSound: false,
    change() { devices.changes.dispatchEvent(new Event('devicechange')); },
    enumerateDevices: async () => ['audio', 'video'].flatMap(kind =>
      devices.present[kind].map(deviceId => ({ kind: `${kind}input`, deviceId }))),
    permissions: { microphone: 'granted', camera: 'granted' },
    statuses: [],
    queryPermission: async ({ name }) => {
      const status = Object.assign(new EventTarget(), { name });
      Object.defineProperty(status, 'state', { get: () => devices.permissions[name] });
      devices.statuses.push(status);
      return status;
    },
    permit(name, state) {
      devices.permissions[name] = state;
      for (const status of devices.statuses) if (status.name === name) status.dispatchEvent(new Event('change'));
    },
    getUserMedia: constraints => open(constraints, ['audio', 'video'].filter(kind => constraints[kind])),
    getDisplayMedia: constraints => open(constraints, constraints.audio && devices.screenSound ? ['video', 'audio'] : ['video'],
      { video: ['video-device'], audio: ['screen-audio'] }),
  };
  function open(constraints, kinds, plugged) {
    devices.requests.push(constraints);
    const make = () => {
      if (devices.fail) throw Object.assign(new Error(devices.fail), { name: devices.fail });
      const tracks = kinds.map(kind => {
        const asked = constraints[kind]?.deviceId;
        const present = (plugged ?? devices.present)[kind];
        const exact = asked?.exact;
        if (present.length === 0 || (exact && !present.includes(exact))) {
          throw Object.assign(new Error('Requested device not found'), { name: 'NotFoundError' });
        }
        const id = exact ?? (present.includes(asked?.ideal) ? asked.ideal : present[0]);
        if (devices.broken.has(id)) throw Object.assign(new Error('Could not start source'), { name: 'NotReadableError' });
        return new FakeTrack(kind, { deviceId: id });
      });
      devices.tracks.push(...tracks);
      return new FakeStream(tracks);
    };
    if (!devices.hold) return Promise.resolve().then(make);
    return new Promise((resolve, reject) => devices.pending.push({
      resolve() { try { resolve(make()); } catch (error) { reject(error); } },
      reject,
    }));
  }
  return devices;
}

/** A media element; with `blocked`, play() is refused as the autoplay policy refuses it. */
export class FakeElement {
  constructor() {
    this.srcObject = null;
    this.muted = false;
    this.autoplay = false;
    this.blocked = false;
    this.plays = 0;
    this.removed = false;
    this.style = {};
  }
  play() {
    this.plays++;
    if (this.blocked) return Promise.reject(Object.assign(new Error('play() failed'), { name: 'NotAllowedError' }));
    return Promise.resolve();
  }
  remove() { this.removed = true; }
}

/** An RTCDTMFSender that plays its buffer on a fast clock: one tonechange per tone, then an empty one. */
export class FakeDtmfSender extends EventTarget {
  constructor() {
    super();
    this.canInsertDTMF = true;
    this.inserted = [];
    this.toneBuffer = '';
  }

  insertDTMF(tones, duration, gap) {
    if (!this.canInsertDTMF) throw new Error('InvalidStateError');
    this.inserted.push({ tones, duration, gap });
    this.toneBuffer = tones;
    const play = async () => {
      for (const tone of tones) {
        this.toneBuffer = this.toneBuffer.slice(1);
        const event = new Event('tonechange');
        event.tone = tone;
        this.dispatchEvent(event);
        await new Promise(resolve => setTimeout(resolve, 1));
      }
      const end = new Event('tonechange');
      end.tone = '';
      this.dispatchEvent(end);
    };
    void play();
  }
}

const invalidState = () => Object.assign(new Error('The transceiver is stopped.'), { name: 'InvalidStateError' });
const sends = direction => direction === 'sendrecv' || direction === 'sendonly';
const receives = direction => direction === 'sendrecv' || direction === 'recvonly';
const directionFrom = (send, receive) => send ? (receive ? 'sendrecv' : 'sendonly') : receive ? 'recvonly' : 'inactive';

class FakeTransceiver {
  constructor(trackOrKind, init) {
    const track = typeof trackOrKind === 'string' ? null : trackOrKind;
    this.kind = track?.kind ?? trackOrKind;
    this.init = init;
    this.mid = null;
    this.stopped = false;
    this.currentDirection = null;
    this.wanted = init.direction;
    const stopped = () => this.stopped;
    this.sender = {
      track,
      streams: init.streams ?? [],
      replaced: [],
      stats: new Map(),
      // A receive-only transceiver's sender has no track; browsers still give it an RTCDTMFSender.
      dtmf: this.kind === 'audio' ? new FakeDtmfSender() : null,
      async replaceTrack(next) {
        if (stopped()) throw invalidState();
        this.track = next;
        this.replaced.push(next);
      },
      async getStats() { return this.stats; },
      parameters: { encodings: [{ ...(init.sendEncodings?.[0] ?? {}), active: true }] },
      /** Every setParameters, in order; `hold` keeps each waiting until the test settles it, `fail` refuses them. */
      applied: [],
      held: [],
      hold: false,
      fail: 0,
      reads: 0,
      getParameters() {
        this.read = ++this.reads;
        return structuredClone({ ...this.parameters, transactionId: String(this.read) });
      },
      async setParameters(parameters) {
        // As in a browser: only what was read last, and one change at a time.
        if (parameters.transactionId !== String(this.read)) throw Object.assign(new Error('stale'), { name: 'InvalidModificationError' });
        if (this.setting) throw Object.assign(new Error('busy'), { name: 'InvalidStateError' });
        if (this.fail > 0) { this.fail--; throw Object.assign(new Error('refused'), { name: 'InvalidStateError' }); }
        this.setting = true;
        try {
          if (this.hold) await new Promise(resolve => this.held.push(resolve));
          const { transactionId: _, ...rest } = structuredClone(parameters);
          this.parameters = rest;
          this.applied.push(structuredClone(parameters.encodings[0]));
        } finally {
          this.setting = false;
        }
      },
    };
    this.receiver = { track: new FakeTrack(this.kind, { muted: true }), stats: new Map(), async getStats() { return this.stats; } };
  }
  get direction() { return this.wanted; }
  set direction(value) {
    if (this.stopped) throw invalidState();
    this.wanted = value;
  }
}

/** A data channel the test opens, reads and writes to. */
export class FakeDataChannel extends EventTarget {
  constructor(label, init) {
    super();
    this.label = label;
    this.init = init;
    this.readyState = 'connecting';
    this.sent = [];
  }
  open() { this.readyState = 'open'; this.dispatchEvent(new Event('open')); }
  send(message) {
    if (this.readyState !== 'open') throw Object.assign(new Error('not open'), { name: 'InvalidStateError' });
    this.sent.push(message);
  }
  /** A message from the server. */
  receive(data) {
    const event = new Event('message');
    event.data = typeof data === 'string' ? data : JSON.stringify(data);
    this.dispatchEvent(event);
  }
  close() {
    if (this.readyState === 'closed') return;
    this.readyState = 'closed';
    this.dispatchEvent(new Event('close'));
  }
}

export class FakePeerConnection extends EventTarget {
  static instances = [];
  /** What the server does with a section: a direction of its own, or `refuse`. */
  static answer = () => 'sendrecv';
  /** Whether media arrives for every section the server may send on, as soon as the answer is applied. */
  static media = true;

  constructor(configuration) {
    super();
    this.configuration = configuration;
    this.connectionState = 'new';
    this.iceGatheringState = 'new';
    this.localDescription = null;
    this.remoteDescription = null;
    this.transceivers = [];
    this.channels = [];
    this.offered = [];
    this.restarts = 0;
    this.offers = 0;
    this.closed = false;
    // Candidates found while gathering; they end up in the offer SDP.
    this.gathering = ['candidate:1 1 udp 2122260223 192.0.2.10 50000 typ host'];
    FakePeerConnection.instances.push(this);
  }

  createDataChannel(label, init) {
    const channel = new FakeDataChannel(label, init);
    this.channels.push(channel);
    return channel;
  }

  getTransceivers() { return [...this.transceivers]; }

  addTransceiver(trackOrKind, init) {
    // As Safari, which reports an encoding's ssrc and refuses it here.
    if (init?.sendEncodings?.some(encoding => 'ssrc' in encoding)) throw Object.assign(new Error('unsupported parameter'), { name: 'OperationError' });
    const transceiver = new FakeTransceiver(trackOrKind, init);
    this.transceivers.push(transceiver);
    return transceiver;
  }
  restartIce() { this.restarts++; }

  async createOffer() {
    this.offers++;
    this.offered = this.transceivers.map(transceiver => [transceiver, transceiver.direction]);
    // As a browser writes them: a mid for each section, and for audio the codec with its parameters.
    const lines = this.offered.map(([t, direction], index) => `m=${t.kind} ${t.stopped ? 'stopped' : direction}\r\na=mid:${t.mid ?? index}\r\n`
      + (t.kind === 'audio' ? 'a=rtpmap:111 opus/48000/2\r\na=fmtp:111 minptime=10;useinbandfec=1\r\n' : '')).join('');
    return { type: 'offer', sdp: `v=0\r\na=ice-ufrag:u${this.restarts}\r\n${lines}` };
  }

  async setLocalDescription(description) {
    this.localDescription = { ...description };
    // A browser gives each section its mid here, and it keeps it.
    this.transceivers.forEach((transceiver, index) => { if (!transceiver.stopped) transceiver.mid ??= String(index); });
    if (this.iceGatheringState === 'complete') return;
    this.iceGatheringState = 'gathering';
    for (const candidate of this.gathering) {
      this.localDescription.sdp += `a=${candidate}\r\n`;
      this.candidate(candidate);
    }
    this.iceGatheringState = 'complete';
    this.dispatchEvent(new Event('icegatheringstatechange'));
  }

  async setRemoteDescription(description) {
    this.remoteDescription = description;
    for (const [transceiver, offered] of this.offered) {
      if (transceiver.stopped) continue;
      const answer = FakePeerConnection.answer(transceiver, this.transceivers.indexOf(transceiver), this);
      if (answer === 'refuse') {
        transceiver.stopped = true;
        transceiver.currentDirection = 'stopped';
        transceiver.mid = null;
        continue;
      }
      transceiver.currentDirection = directionFrom(sends(offered) && receives(answer), receives(offered) && sends(answer));
      if (FakePeerConnection.media && receives(transceiver.currentDirection)) transceiver.receiver.track.unmute();
    }
  }

  candidate(line) {
    const event = new Event('icecandidate');
    event.candidate = line === null ? null : { candidate: line, sdpMid: '0', sdpMLineIndex: 0 };
    this.dispatchEvent(event);
  }

  setConnectionState(state) {
    this.connectionState = state;
    this.dispatchEvent(new Event('connectionstatechange'));
  }

  close() {
    this.closed = true;
    this.connectionState = 'closed';
  }
}

/** A signaling server: `respond(request, index)` returns `{ status, body, contentType }`. */
export function fakeServer(respond) {
  const requests = [];
  const fetch = async (url, init) => {
    const request = { url, method: init.method, body: JSON.parse(init.body), headers: init.headers, keepalive: init.keepalive === true };
    requests.push(request);
    const reply = (await respond(request, requests.length - 1)) ?? {};
    const status = reply.status ?? (request.method === 'POST' ? 200 : 204);
    const body = reply.body === undefined ? null : typeof reply.body === 'string' ? reply.body : JSON.stringify(reply.body);
    return new Response(status === 204 ? null : body, { status, headers: { 'content-type': reply.contentType ?? 'application/json' } });
  };
  return { fetch, requests, posts: () => requests.filter(request => request.method === 'POST') };
}

export const answerTo = (request, pcId = 'pc_test') => ({ body: { sdp: 'v=0\r\nanswer\r\n', type: 'answer', pc_id: request.body.pc_id ?? pcId } });

export const refusal = (reason, status = 409, detail) => ({
  status,
  contentType: 'application/problem+json',
  body: { type: `urn:hpd:realtime-media:${reason}`, title: reason, status, reason, detail },
});

/** Answers every offer with a fixed call id; PATCH and DELETE get 204. */
export function answeringServer(pcId = 'pc_test') {
  return fakeServer(request => request.method === 'POST' ? answerTo(request, pcId) : { status: 204 });
}

/** The sections of an offer the fake connection made, as `kind direction`. */
export const sectionsOf = request => [...request.body.sdp.matchAll(/^m=(\w+) (\w+)/gm)].map(match => `${match[1]} ${match[2]}`);

/** A document stand-in that can be hidden and shown; `restore` takes it away again. */
export function fakeDocument(extra = {}) {
  const document = Object.assign(new EventTarget(), {
    visibilityState: 'visible',
    pictureInPictureElement: null,
    createElement: () => new FakeElement(),
    body: { appendChild() {} },
    hide() { this.visibilityState = 'hidden'; this.dispatchEvent(new Event('visibilitychange')); },
    show() { this.visibilityState = 'visible'; this.dispatchEvent(new Event('visibilitychange')); },
    restore() { delete globalThis.document; },
  }, extra);
  globalThis.document = document;
  return document;
}

export const tick = () => new Promise(resolve => setImmediate(resolve));

/** Ticks until the check passes; fails when it never does. */
export async function until(check, what = 'the condition') {
  for (let i = 0; i < 200; i++) {
    if (check()) return;
    await tick();
  }
  throw new Error(`Never happened: ${what}`);
}
