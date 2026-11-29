// Hand-written test support: a scripted RTCPeerConnection and signaling server for Node.

export class FakeTrack {
  kind = 'audio';
  stopped = false;
  stop() { this.stopped = true; }
}

export class FakeStream {
  constructor(tracks = [new FakeTrack()]) { this.tracks = tracks; }
  getTracks() { return this.tracks; }
  getAudioTracks() { return this.tracks; }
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

export class FakePeerConnection extends EventTarget {
  static instances = [];

  constructor(configuration) {
    super();
    this.configuration = configuration;
    this.connectionState = 'new';
    this.iceGatheringState = 'new';
    this.localDescription = null;
    this.remoteDescription = null;
    this.tracks = [];
    this.senders = [];
    this.transceivers = [];
    this.restarts = 0;
    this.offers = 0;
    this.closed = false;
    this.stats = new Map();
    // Candidates found while gathering; they end up in the offer SDP.
    this.gathering = ['candidate:1 1 udp 2122260223 192.0.2.10 50000 typ host'];
    FakePeerConnection.instances.push(this);
  }

  addTrack(track) {
    this.tracks.push(track);
    const sender = { track, dtmf: new FakeDtmfSender() };
    this.senders.push(sender);
    return sender;
  }
  addTransceiver(kind, init) {
    this.transceivers.push({ kind, init });
    // A receive-only transceiver's sender has no track; browsers still give it an RTCDTMFSender.
    this.senders.push({ track: null, dtmf: new FakeDtmfSender() });
  }
  getSenders() { return this.senders; }
  restartIce() { this.restarts++; }

  async createOffer() {
    this.offers++;
    return { type: 'offer', sdp: `v=0\r\na=ice-ufrag:u${this.restarts}\r\n` };
  }

  async setLocalDescription(description) {
    this.localDescription = { ...description };
    this.iceGatheringState = 'gathering';
    for (const candidate of this.gathering) {
      this.localDescription.sdp += `a=${candidate}\r\n`;
      this.candidate(candidate);
    }
    this.iceGatheringState = 'complete';
    this.dispatchEvent(new Event('icegatheringstatechange'));
  }

  async setRemoteDescription(description) { this.remoteDescription = description; }

  candidate(line) {
    const event = new Event('icecandidate');
    event.candidate = line === null ? null : { candidate: line, sdpMid: '0', sdpMLineIndex: 0 };
    this.dispatchEvent(event);
  }

  setConnectionState(state) {
    this.connectionState = state;
    this.dispatchEvent(new Event('connectionstatechange'));
  }

  track(stream) {
    const event = new Event('track');
    event.streams = [stream];
    event.track = stream.getTracks()[0];
    this.dispatchEvent(event);
  }

  async getStats() { return this.stats; }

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
  return { fetch, requests };
}

/** Answers every offer with a fixed call id; PATCH and DELETE get 204. */
export function answeringServer(pcId = 'pc_test') {
  return fakeServer(request => request.method === 'POST'
    ? { body: { sdp: 'v=0\r\nanswer\r\n', type: 'answer', pc_id: request.body.pc_id ?? pcId } }
    : { status: 204 });
}

export const tick = () => new Promise(resolve => setImmediate(resolve));
