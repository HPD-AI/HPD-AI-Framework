// Hand-written test support for chromium.mjs: a second RTCPeerConnection in the page that answers as HPD will
// (V-S8 design §3.2): each section gets its role once from the offer's names, a refused one has port 0, the voice and
// the camera share an msid stream and the screen has its own, and candidates arrive by PATCH.

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

function canvasTrack(width, height, hue) {
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const context = canvas.getContext('2d');
  let frame = 0;
  setInterval(() => {
    context.fillStyle = `hsl(${hue + (frame++ % 60)}, 80%, 50%)`;
    context.fillRect(0, 0, width, height);
  }, 33);
  return canvas.captureStream(30).getVideoTracks()[0];
}

const sectionsOf = sdp => sdp.split(/(?=^m=)/m).slice(1).map(text => ({
  kind: /^m=(\w+)/.exec(text)[1],
  port: Number(/^m=\w+ (\d+)/.exec(text)[1]),
  mid: /^a=mid:(\S+)/m.exec(text)?.[1],
  msid: /^a=msid:(\S+)/m.exec(text)?.[1],
  direction: /^a=(sendrecv|sendonly|recvonly|inactive)\r?$/m.exec(text)?.[1],
  bundleOnly: /^a=bundle-only/m.test(text),
}));

/**
 * A track with a tone of its own on each channel. It comes from Web Audio, so it is stereo and nothing processes it.
 */
export function stereoTone(context, left, right) {
  const merger = new ChannelMergerNode(context, { numberOfInputs: 2 });
  const destination = new MediaStreamAudioDestinationNode(context, { channelCount: 2 });
  [left, right].forEach((frequency, channel) => {
    const oscillator = new OscillatorNode(context, { frequency });
    oscillator.connect(new GainNode(context, { gain: 0.25 })).connect(merger, 0, channel);
    oscillator.start();
  });
  merger.connect(destination);
  return destination.stream.getAudioTracks()[0];
}

/** For each channel of a received track, how far its own tone lies above the other channel's, in dB. */
export async function separation(context, track, left, right) {
  // An element keeps a received track decoded.
  const element = new Audio();
  element.muted = true;
  element.srcObject = new MediaStream([track]);
  await element.play();
  const splitter = new ChannelSplitterNode(context, { numberOfOutputs: 2 });
  context.createMediaStreamSource(new MediaStream([track])).connect(splitter);
  const analysers = [0, 1].map(channel => {
    const analyser = new AnalyserNode(context, { fftSize: 8192, smoothingTimeConstant: 0 });
    splitter.connect(analyser, channel);
    return analyser;
  });
  await sleep(1500);
  const level = (analyser, hz) => {
    const bins = new Float32Array(analyser.frequencyBinCount);
    analyser.getFloatFrequencyData(bins);
    const at = Math.round((hz * analyser.fftSize) / context.sampleRate);
    return Math.max(bins[at - 1], bins[at], bins[at + 1]);
  };
  element.srcObject = null;
  return [
    Math.round(level(analysers[0], left) - level(analysers[0], right)),
    Math.round(level(analysers[1], right) - level(analysers[1], left)),
  ];
}

/** `stereo=1` and the bit rate in one section, as HPD says them of the screen's sound. */
function inStereo(sdp, mid) {
  return sdp.split(/(?=^m=)/m).map(part => {
    if (/^a=mid:(\S+)/m.exec(part)?.[1] !== mid) return part;
    const opus = /^a=rtpmap:(\d+) opus\//m.exec(part)[1];
    return part.replace(new RegExp(`^(a=fmtp:${opus} [^\r\n]*)`, 'm'), '$1;stereo=1;sprop-stereo=1;maxaveragebitrate=96000');
  }).join('');
}

/** Port 0, inactive, and out of the bundle. */
function reject(sdp, mids) {
  const parts = sdp.split(/(?=^m=)/m);
  let head = parts.shift();
  for (let i = 0; i < parts.length; i++) {
    const mid = /^a=mid:(\S+)/m.exec(parts[i])[1];
    if (!mids.has(mid)) continue;
    parts[i] = parts[i].replace(/^m=(\w+) \d+/, 'm=$1 0').replace(/^a=(sendrecv|sendonly|recvonly)/m, 'a=inactive').replace(/^a=msid:.*\r\n/gm, '');
    head = head.replace(/^a=group:BUNDLE([^\r\n]*)/m, (_, list) => ['a=group:BUNDLE', ...list.trim().split(' ').filter(m => m !== mid)].join(' '));
  }
  return head.replace(/^a=group:BUNDLE\r\n/m, '') + parts.join('');
}

export async function createPeer({
  refuseAudio = false, refuseVideo = false, capture = true, sends = { audio: true, video: true, screen: true },
  screenSound = null,
} = {}) {
  // Without capture the page has no exemption from the autoplay policy.
  const voice = capture ? (await navigator.mediaDevices.getUserMedia({ audio: true })).getAudioTracks()[0] : null;
  // `screenSound`: the track the server sends as the screen's sound, or null for a server that takes none.
  const tracks = { audio: voice, video: canvasTrack(320, 240, 0), screen: canvasTrack(640, 360, 200), screenAudio: screenSound };
  const callStream = new MediaStream();
  const screenStream = new MediaStream();
  const peer = {
    pc: null,
    pcId: null,
    offers: [],
    requests: [],
    roles: new Map(),
    connections: 0,
    /** The server's end of the control channel, and every message it got over it. */
    channel: null,
    wishes: [],
    /** The server asks something of the page's picture. */
    ask(message) { this.channel.send(JSON.stringify({ type: 'video-request', ...message })); },
    refuseAudio,
    refuseVideo,
    /** The server loses the call: the next offer for it is refused with unknown_call. */
    forget() { this.pc?.close(); this.pc = null; this.pcId = null; },
    /** The server's end of a role's track. */
    receiver(role) {
      const mid = [...this.roles].find(([, value]) => value === role)?.[0];
      return this.pc.getTransceivers().find(t => t.mid === mid)?.receiver.track;
    },
    /** What the server got on a role: the section's mid, its direction, and the inbound counters. */
    async received(role) {
      const mid = [...this.roles].find(([, value]) => value === role)?.[0];
      const transceiver = this.pc.getTransceivers().find(t => t.mid === mid);
      if (!transceiver) return null;
      let report = {};
      (await transceiver.receiver.getStats()).forEach(r => { if (r.type === 'inbound-rtp') report = r; });
      return {
        mid, direction: transceiver.currentDirection, packets: report.packetsReceived ?? 0, frames: report.framesDecoded ?? 0,
        width: report.frameWidth ?? 0, height: report.frameHeight ?? 0, energy: report.totalAudioEnergy ?? 0,
      };
    },
    fetch: async (url, init) => {
      const body = JSON.parse(init.body);
      peer.requests.push({ method: init.method, body });
      if (init.method === 'PATCH') {
        for (const c of body.candidates) {
          if (c.candidate) await peer.pc?.addIceCandidate({ candidate: c.candidate, sdpMid: c.sdp_mid, sdpMLineIndex: c.sdp_mline_index }).catch(e => console.log('candidate', e.message));
        }
        return new Response(null, { status: 204 });
      }
      if (init.method === 'DELETE') { peer.forget(); return new Response(null, { status: 204 }); }
      if (body.pc_id && body.pc_id !== peer.pcId && !body.restart_pc) return problem(404, 'unknown_call');
      return answer(body);
    },
  };

  const problem = (status, reason) => new Response(JSON.stringify({ type: `urn:hpd:realtime-media:${reason}`, title: reason, status, reason }),
    { status, headers: { 'content-type': 'application/problem+json' } });

  async function answer(body) {
    if (!peer.pc || body.restart_pc) {
      peer.pc?.close();
      peer.pc = new RTCPeerConnection();
      peer.pcId = body.pc_id ?? 'pc_chromium';
      peer.roles = new Map();
      peer.connections++;
      // As HPD does: the channel is agreed in advance, so both ends just open it, and only where video was offered.
      peer.channel = null;
    }
    const pc = peer.pc;
    const sections = sectionsOf(body.sdp);
    peer.offers.push(sections);
    await pc.setRemoteDescription({ type: 'offer', sdp: body.sdp });
    if (!peer.channel && sections.some(s => s.kind === 'application')) {
      peer.channel = pc.createDataChannel('hpd', { negotiated: true, id: 100 });
      peer.channel.onmessage = event => peer.wishes.push(JSON.parse(event.data));
    }

    // A stopped section, or one whose slot a new section took, gives its role back before the new ones are taken.
    for (const mid of [...peer.roles.keys()]) {
      const section = sections.find(s => s.mid === mid);
      if (!section || (section.port === 0 && !section.bundleOnly)) peer.roles.delete(mid);
    }
    // The named ones first; an unnamed one is the voice or the camera while no section is.
    const named = { voice: 'audio', camera: 'video', screen: 'screen', screenAudio: 'screenAudio' };
    for (const naming of [true, false]) {
      for (const section of sections) {
        if (section.kind === 'application' || (section.port === 0 && !section.bundleOnly) || peer.roles.has(section.mid)) continue;
        const name = body.sections?.[section.mid];
        if (!!name !== naming) continue;
        const role = named[name] ?? (section.kind === 'audio' ? 'audio' : 'video');
        if (name || ![...peer.roles.values()].includes(role)) peer.roles.set(section.mid, role);
      }
    }

    const refused = new Set();
    for (const transceiver of pc.getTransceivers()) {
      const role = peer.roles.get(transceiver.mid);
      const section = sections.find(s => s.mid === transceiver.mid);
      if (!section || (section.port === 0 && !section.bundleOnly) || transceiver.currentDirection === 'stopped') continue;
      if (section.kind === 'audio' ? peer.refuseAudio : peer.refuseVideo) {
        refused.add(transceiver.mid);
        transceiver.direction = 'inactive';
        continue;
      }
      const offersSend = section.direction === 'sendrecv' || section.direction === 'sendonly';
      const offersReceive = section.direction === 'sendrecv' || section.direction === 'recvonly';
      const served = !!role && (role !== 'screenAudio' || !!screenSound);
      const sending = offersReceive && served;
      transceiver.direction = sending ? (offersSend ? 'sendrecv' : 'sendonly') : offersSend && served ? 'recvonly' : 'inactive';
      if (sending) {
        await transceiver.sender.replaceTrack(role === 'screenAudio' || sends[role] ? tracks[role] : null);
        transceiver.sender.setStreams(role === 'screen' || role === 'screenAudio' ? screenStream : callStream);
      }
    }
    // A refused section gives its role back after the exchange.
    for (const mid of refused) peer.roles.delete(mid);
    const created = await pc.createAnswer();
    let described = reject(created.sdp, refused);
    for (const [mid, role] of peer.roles) {
      if (role === 'screenAudio' && screenSound) described = inStereo(described, mid);
    }
    await pc.setLocalDescription({ type: 'answer', sdp: described });
    for (let i = 0; i < 100 && pc.iceGatheringState !== 'complete'; i++) await sleep(20);
    return new Response(JSON.stringify({ sdp: pc.localDescription.sdp, type: 'answer', pc_id: peer.pcId }), { status: 200 });
  }

  return peer;
}
