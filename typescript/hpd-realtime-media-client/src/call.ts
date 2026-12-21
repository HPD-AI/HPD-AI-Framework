// Hand-written runtime: one WebRTC audio call against WebRtcCallEndpoint. The generator copies
// this file unchanged; only the signaling operations and models are generated.
import { hangUp, sendCandidates, sendOffer, signalingPath } from './generated/services.js';

/** How long `close()` waits for the server to confirm a hang-up. */
const HANG_UP_WAIT_MS = 2000;
import type { WebRtcCandidate } from './generated/models.js';
import { RealtimeMediaError } from './http.js';
import type { SignalingOptions } from './http.js';

/** The call's state; the same names as the server's `CallState`. */
export type RealtimeCallState = 'new' | 'connecting' | 'connected' | 'disconnected' | 'failed' | 'closed';

/** When and how often to restart ICE after the connection drops. */
export interface ReconnectPolicy {
  /** Restarts to try per drop before the call fails. Default 3. */
  attempts?: number;
  /** Wait before each attempt, doubled each time. Default 500 ms. */
  delayMs?: number;
  /** How long `disconnected` may last before it counts as a drop. Default 2000 ms. */
  disconnectedGraceMs?: number;
}

/** Options for {@link RealtimeCall.connect}. */
export interface RealtimeCallOptions extends SignalingOptions {
  /** `true` (default) asks for the microphone; constraints or a stream are used as given; `false` only receives. */
  microphone?: boolean | MediaTrackConstraints | MediaStream;
  /** STUN and TURN servers for the browser side. */
  iceServers?: RTCIceServer[];
  /** `true` (default) plays the remote audio through a hidden audio element; or pass your own element; `false` leaves it to you. */
  playback?: boolean | HTMLAudioElement;
  /** How long to gather candidates into the offer before sending it; later ones trickle. Default 1000 ms. */
  gatheringTimeoutMs?: number;
  /** Automatic ICE restart after a drop; `false` turns it off. */
  reconnect?: ReconnectPolicy | false;
  /** Creates the peer connection; for tests and non-browser runtimes. */
  createPeerConnection?: (configuration: RTCConfiguration) => RTCPeerConnection;
  /** Opens the microphone; for tests and non-browser runtimes. */
  getUserMedia?: (constraints: MediaStreamConstraints) => Promise<MediaStream>;
  /**
   * `true` (default) hangs up when the page goes away (`pagehide`: the tab closes, the page navigates or reloads), so
   * the server ends the call at once instead of when ICE consent lapses seconds later. The hang-up is sent with
   * `keepalive` and the connection closes without waiting for the reply. `false` leaves the page lifecycle to you.
   */
  closeOnPageHide?: boolean;
}

/** Call quality from the browser's `getStats()`. */
export interface RealtimeCallStats {
  roundTripTime?: number;
  packetsLost?: number;
  jitter?: number;
  packetsReceived?: number;
  packetsSent?: number;
  codec?: string;
}

type Events = {
  state: RealtimeCallState;
  track: MediaStream;
  error: RealtimeMediaError;
};

const DefaultReconnect: Required<ReconnectPolicy> = { attempts: 3, delayMs: 500, disconnectedGraceMs: 2000 };

/** The DTMF characters `RTCDTMFSender.insertDTMF` accepts: digits, `*`, `#`, A-D, and `,` for a two-second pause. */
const DtmfTones = /^[0-9A-Da-d#*,]+$/;

/**
 * One audio call to a `WebRtcCallEndpoint`. It keeps the call id the server returns, trickles
 * late candidates, restarts ICE with the same id when the connection drops, and plays the remote
 * audio. Errors are {@link RealtimeMediaError}s carrying the server's reason.
 *
 * ```ts
 * const call = await RealtimeCall.connect({ endpoint: '/offer' });
 * call.on('state', state => console.log(state));
 * await call.close();
 * ```
 */
export class RealtimeCall {
  private readonly options: RealtimeCallOptions;
  private readonly listeners = new Map<keyof Events, Set<(value: never) => void>>();
  private readonly reconnect: Required<ReconnectPolicy> | null;
  private pc!: RTCPeerConnection;
  private localStream: MediaStream | null = null;
  private ownsLocalStream = false;
  private audioElement: HTMLAudioElement | null = null;
  private ownsAudioElement = false;
  private id: string | null = null;
  private current: RealtimeCallState = 'new';
  private pendingCandidates: WebRtcCandidate[] = [];
  // collecting: the offer SDP has been read, so later candidates are not in it and must trickle.
  // trickling: the answer is applied and the call id known, so queued candidates can be sent.
  private collecting = false;
  private trickling = false;
  private flushing: Promise<void> = Promise.resolve();
  private negotiating: Promise<void> | null = null;
  private disconnectedTimer: ReturnType<typeof setTimeout> | null = null;
  private attemptsLeft: number;
  private closed = false;
  private closing: Promise<void> | null = null;
  private remote: MediaStream | null = null;
  private released = false;
  private readonly onPageHide = (): void => this.closeForPageHide();

  private constructor(options: RealtimeCallOptions) {
    this.options = options;
    this.reconnect = options.reconnect === false ? null : { ...DefaultReconnect, ...options.reconnect };
    this.attemptsLeft = this.reconnect?.attempts ?? 0;
    if (options.closeOnPageHide !== false) {
      globalThis.addEventListener?.('pagehide', this.onPageHide);
    }
  }

  /** Opens the microphone (unless told not to), sends the offer, and applies the answer. */
  static async connect(options: RealtimeCallOptions = {}): Promise<RealtimeCall> {
    const call = new RealtimeCall(options);
    try {
      await call.openMicrophone();
      await call.negotiate({ fresh: true });
      return call;
    } catch (error) {
      await call.close();
      throw error;
    }
  }

  /** The call id from the server, sent with every later request. */
  get pcId(): string | null {
    return this.id;
  }

  /** The current state. */
  get state(): RealtimeCallState {
    return this.current;
  }

  /** The remote audio, once it arrives. */
  get remoteAudio(): MediaStream | null {
    return this.remote;
  }

  /** The underlying peer connection, for anything this class does not cover. */
  get peerConnection(): RTCPeerConnection {
    return this.pc;
  }

  /** Subscribes to an event; returns the unsubscribe function. */
  on<K extends keyof Events>(event: K, handler: (value: Events[K]) => void): () => void {
    let set = this.listeners.get(event);
    if (!set) {
      set = new Set();
      this.listeners.set(event, set);
    }
    set.add(handler as (value: never) => void);
    return () => set!.delete(handler as (value: never) => void);
  }

  /** Restarts ICE now and renegotiates the same call. */
  async restart(): Promise<void> {
    if (this.closed) {
      throw new RealtimeMediaError('invalid_state', 'The call is closed.');
    }
    await this.negotiate({ fresh: false });
  }

  /**
   * Sends DTMF digits to the server as RFC 4733 telephone events through the browser's `RTCDTMFSender`
   * (`insertDTMF`); the server reads them with `call.Dtmf.ReadAsync`. Resolves when the browser has played the last
   * tone. The server offers telephone-event beside each codec, so this works whenever the call sends audio.
   *
   * ```ts
   * await call.sendDtmf('1234#');
   * ```
   *
   * @param tones Digits `0`-`9`, `*`, `#`, `A`-`D`, and `,` for a two-second pause.
   * @param durationMs How long each tone lasts, 40 to 6000 ms. Default 100.
   * @param gapMs The pause between tones, at least 30 ms. Default 70.
   * @throws {RealtimeMediaError} `dtmf_unavailable` when the call is closed, only receives, or the browser has no
   * telephone-event to send on.
   * @throws {RangeError} When `tones` holds another character or a duration is out of range.
   */
  sendDtmf(tones: string, durationMs = 100, gapMs = 70): Promise<void> {
    if (typeof tones !== 'string' || !DtmfTones.test(tones)) {
      throw new RangeError('DTMF tones are 0-9, *, #, A-D, and , (a two-second pause).');
    }
    if (!(durationMs >= 40 && durationMs <= 6000)) {
      throw new RangeError('A DTMF tone lasts from 40 to 6000 ms.');
    }
    if (!(gapMs >= 30)) {
      throw new RangeError('The gap between DTMF tones is at least 30 ms.');
    }
    if (this.closed) {
      throw new RealtimeMediaError('dtmf_unavailable', 'The call is closed.');
    }
    const senders = this.pc?.getSenders?.() ?? [];
    const sender = senders.find(candidate => candidate.track?.kind === 'audio' && candidate.dtmf) ?? null;
    const dtmf = sender?.dtmf ?? null;
    if (!dtmf) {
      throw new RealtimeMediaError('dtmf_unavailable', 'The call has no audio sender with DTMF; it only receives, or the browser lacks RTCDTMFSender.');
    }
    if (!dtmf.canInsertDTMF) {
      throw new RealtimeMediaError('dtmf_unavailable', 'The browser cannot send DTMF on this call: telephone-event was not negotiated or the call is not sending.');
    }

    return new Promise<void>((resolve, reject) => {
      // The sender reports each tone as it starts and an empty tone when its buffer runs out.
      const pauses = (tones.match(/,/g) ?? []).length;
      const expected = (tones.length - pauses) * (durationMs + gapMs) + pauses * 2000;
      const timer = setTimeout(done, expected + 2000);
      function done() {
        clearTimeout(timer);
        dtmf!.removeEventListener('tonechange', changed);
        resolve();
      }
      function changed(event: Event) {
        if ((event as RTCDTMFToneChangeEvent).tone === '') done();
      }
      dtmf.addEventListener('tonechange', changed);
      try {
        dtmf.insertDTMF(tones, durationMs, gapMs);
      } catch (error) {
        clearTimeout(timer);
        dtmf.removeEventListener('tonechange', changed);
        reject(new RealtimeMediaError('dtmf_unavailable', `The browser refused the DTMF tones: ${String(error)}`));
      }
    });
  }

  /** Reads round-trip time, loss, jitter, packet counts, and the codec from `getStats()`. */
  async stats(): Promise<RealtimeCallStats> {
    const result: RealtimeCallStats = {};
    const reports = await this.pc.getStats();
    reports.forEach((report: Record<string, unknown> & { type: string }) => {
      if (report['kind'] !== undefined && report['kind'] !== 'audio') {
        return;
      }
      if (report.type === 'remote-inbound-rtp' && typeof report['roundTripTime'] === 'number') {
        result.roundTripTime = report['roundTripTime'];
      } else if (report.type === 'inbound-rtp') {
        if (typeof report['packetsLost'] === 'number') result.packetsLost = report['packetsLost'];
        if (typeof report['jitter'] === 'number') result.jitter = report['jitter'];
        if (typeof report['packetsReceived'] === 'number') result.packetsReceived = report['packetsReceived'];
        const codec = typeof report['codecId'] === 'string' ? reports.get(report['codecId']) : undefined;
        if (codec && typeof codec.mimeType === 'string') result.codec = codec.mimeType;
      } else if (report.type === 'outbound-rtp' && typeof report['packetsSent'] === 'number') {
        result.packetsSent = report['packetsSent'];
      }
    });
    return result;
  }

  /**
   * Hangs up: tells the server (a `DELETE` with the call id, sent with `keepalive` so it survives a
   * page unload), then closes the connection, stops a microphone this call opened, and removes its
   * audio element. The hang-up is best effort: a call the server no longer has, or a request that
   * cannot be sent, does not stop the close, and `close()` never rejects because of it. `close()`
   * waits at most two seconds for the server's reply. Unless `closeOnPageHide` is `false`, the page going away
   * (`pagehide`) closes the call the same way, without waiting for the reply.
   */
  close(): Promise<void> {
    this.closing ??= this.runClose();
    return this.closing;
  }

  private async runClose(): Promise<void> {
    this.closed = true;
    this.clearDisconnectedTimer();
    await this.sendHangUp();
    this.release();
  }

  /** The page is going away: nothing after this handler is sure to run, so hang up and release now. */
  private closeForPageHide(): void {
    if (!this.closing) {
      this.closed = true;
      this.clearDisconnectedTimer();
      void this.sendHangUp();
      this.closing = Promise.resolve();
    }
    this.release();
  }

  private release(): void {
    if (this.released) {
      return;
    }
    this.released = true;
    globalThis.removeEventListener?.('pagehide', this.onPageHide);
    this.pc?.close();
    if (this.ownsLocalStream) {
      this.localStream?.getTracks().forEach(track => track.stop());
    }
    if (this.ownsAudioElement) {
      this.audioElement?.remove();
    }
    if (this.audioElement) {
      this.audioElement.srcObject = null;
    }
    this.setState('closed');
  }

  private async sendHangUp(): Promise<void> {
    if (!this.id) {
      return;
    }
    const sent = hangUp({ ...this.options, keepalive: true }, { pc_id: this.id }).then(
      () => undefined,
      error => {
        // The server already ended the call, or cannot be reached: either way the call is over.
        if (error instanceof RealtimeMediaError && (error.reason === 'unknown_call' || error.reason === 'network')) {
          return;
        }
        this.emit('error', error instanceof RealtimeMediaError ? error : new RealtimeMediaError('network', String(error)));
      });
    // A server that does not answer cannot hold the close up; the keepalive request carries on alone.
    let timer: ReturnType<typeof setTimeout> | undefined;
    const waited = new Promise<void>(resolve => { timer = setTimeout(resolve, HANG_UP_WAIT_MS); });
    await Promise.race([sent, waited]);
    clearTimeout(timer);
  }

  private async openMicrophone(): Promise<void> {
    const microphone = this.options.microphone ?? true;
    if (microphone === false) {
      return;
    }
    if (typeof MediaStream !== 'undefined' && microphone instanceof MediaStream) {
      this.localStream = microphone;
      return;
    }
    const getUserMedia = this.options.getUserMedia ?? globalThis.navigator?.mediaDevices?.getUserMedia?.bind(globalThis.navigator.mediaDevices);
    if (!getUserMedia) {
      throw new RealtimeMediaError('media_unavailable', 'No microphone API is available; pass microphone: false or options.getUserMedia.');
    }
    try {
      this.localStream = await getUserMedia({ audio: microphone === true ? true : (microphone as MediaTrackConstraints) });
      this.ownsLocalStream = true;
    } catch (error) {
      throw new RealtimeMediaError('media_unavailable', `The microphone could not be opened: ${String(error)}`);
    }
  }

  private createPeerConnection(): RTCPeerConnection {
    const configuration: RTCConfiguration = { iceServers: this.options.iceServers ?? [] };
    const pc = this.options.createPeerConnection?.(configuration) ?? new RTCPeerConnection(configuration);
    if (this.localStream) {
      for (const track of this.localStream.getAudioTracks()) {
        pc.addTrack(track, this.localStream);
      }
    } else {
      pc.addTransceiver('audio', { direction: 'recvonly' });
    }

    pc.addEventListener('icecandidate', event => this.onLocalCandidate(pc, event.candidate));
    pc.addEventListener('connectionstatechange', () => this.onConnectionState(pc));
    pc.addEventListener('track', event => this.onTrack(event));
    return pc;
  }

  // fresh: a new peer connection (first connect, or after the server lost the call); otherwise an
  // ICE restart on the existing one with the same call id.
  private negotiate(how: { fresh: boolean; replaceCall?: boolean }): Promise<void> {
    if (this.negotiating) {
      return this.negotiating;
    }
    this.negotiating = this.runNegotiation(how).finally(() => {
      this.negotiating = null;
    });
    return this.negotiating;
  }

  private async runNegotiation(how: { fresh: boolean; replaceCall?: boolean }): Promise<void> {
    if (how.fresh) {
      const previous = this.pc;
      this.pc = this.createPeerConnection();
      previous?.close();
    } else {
      this.pc.restartIce();
    }
    this.collecting = false;
    this.trickling = false;
    this.pendingCandidates = [];

    if (this.current === 'new' || how.fresh) {
      this.setState('connecting');
    }

    const pc = this.pc;
    await pc.setLocalDescription(await pc.createOffer());
    await this.gathered(pc);
    const sdp = pc.localDescription?.sdp;
    if (!sdp) {
      throw new RealtimeMediaError('unexpected_response', 'The browser produced no local description.');
    }
    this.collecting = true;

    let answer;
    try {
      answer = await sendOffer(this.options, {
        sdp,
        type: 'offer',
        pc_id: this.id,
        ...(how.replaceCall ? { restart_pc: true } : {}),
      });
    } catch (error) {
      // The server no longer has the call (it timed out or restarted): start over under the same id.
      if (!how.fresh && error instanceof RealtimeMediaError && error.reason === 'unknown_call') {
        this.negotiating = null;
        return this.runNegotiation({ fresh: true, replaceCall: true });
      }
      throw error;
    }

    if (pc !== this.pc || this.closed) {
      return;
    }
    this.id = answer.pc_id;
    await pc.setRemoteDescription({ type: 'answer', sdp: answer.sdp });
    this.trickling = true;
    await this.flushCandidates();
  }

  private gathered(pc: RTCPeerConnection): Promise<void> {
    if (pc.iceGatheringState === 'complete') {
      return Promise.resolve();
    }
    return new Promise(resolve => {
      const timer = setTimeout(done, this.options.gatheringTimeoutMs ?? 1000);
      function done() {
        clearTimeout(timer);
        pc.removeEventListener('icegatheringstatechange', check);
        resolve();
      }
      function check() {
        if (pc.iceGatheringState === 'complete') done();
      }
      pc.addEventListener('icegatheringstatechange', check);
    });
  }

  private onLocalCandidate(pc: RTCPeerConnection, candidate: RTCIceCandidate | null): void {
    if (pc !== this.pc || this.closed) {
      return;
    }
    // Candidates gathered before the offer SDP was read are already in it.
    if (!this.collecting) {
      return;
    }
    this.pendingCandidates.push(
      candidate
        ? { candidate: candidate.candidate, sdp_mid: candidate.sdpMid ?? null, sdp_mline_index: candidate.sdpMLineIndex ?? null }
        : { candidate: '', sdp_mid: null, sdp_mline_index: null },
    );
    if (this.trickling) {
      void this.flushCandidates();
    }
  }

  private flushCandidates(): Promise<void> {
    this.flushing = this.flushing.then(async () => {
      if (!this.id || this.pendingCandidates.length === 0 || this.closed) {
        return;
      }
      const candidates = this.pendingCandidates;
      this.pendingCandidates = [];
      try {
        await sendCandidates(this.options, { pc_id: this.id, candidates });
      } catch (error) {
        this.emit('error', error instanceof RealtimeMediaError ? error : new RealtimeMediaError('network', String(error)));
      }
    });
    return this.flushing;
  }

  private onTrack(event: RTCTrackEvent): void {
    const stream = event.streams[0] ?? new MediaStream([event.track]);
    this.remote = stream;
    const playback = this.options.playback ?? true;
    if (playback !== false && typeof document !== 'undefined') {
      // Chrome feeds remote WebRTC audio into Web Audio only while a media element plays it.
      if (!this.audioElement) {
        if (playback === true) {
          this.audioElement = document.createElement('audio');
          this.audioElement.autoplay = true;
          this.audioElement.style.display = 'none';
          document.body.appendChild(this.audioElement);
          this.ownsAudioElement = true;
        } else {
          this.audioElement = playback;
        }
      }
      this.audioElement.srcObject = stream;
      void this.audioElement.play?.()?.catch(() => undefined);
    }
    this.emit('track', stream);
  }

  private onConnectionState(pc: RTCPeerConnection): void {
    if (pc !== this.pc || this.closed) {
      return;
    }
    const state = pc.connectionState as RealtimeCallState;
    if (state === 'connected') {
      this.attemptsLeft = this.reconnect?.attempts ?? 0;
      this.clearDisconnectedTimer();
    } else if (state === 'disconnected' && this.reconnect) {
      this.clearDisconnectedTimer();
      this.disconnectedTimer = setTimeout(() => void this.recover(), this.reconnect.disconnectedGraceMs);
    } else if (state === 'failed' && this.reconnect) {
      this.clearDisconnectedTimer();
      void this.recover();
      return;
    }
    this.setState(state);
  }

  private async recover(): Promise<void> {
    if (this.closed || !this.reconnect) {
      return;
    }
    if (this.attemptsLeft <= 0) {
      this.setState('failed');
      return;
    }
    const attempt = this.reconnect.attempts - this.attemptsLeft;
    this.attemptsLeft--;
    this.setState('connecting');
    await new Promise(resolve => setTimeout(resolve, this.reconnect!.delayMs * 2 ** attempt));
    if (this.closed) {
      return;
    }
    try {
      await this.negotiate({ fresh: false });
    } catch (error) {
      this.emit('error', error instanceof RealtimeMediaError ? error : new RealtimeMediaError('network', String(error)));
      await this.recover();
    }
  }

  private clearDisconnectedTimer(): void {
    if (this.disconnectedTimer) {
      clearTimeout(this.disconnectedTimer);
      this.disconnectedTimer = null;
    }
  }

  private setState(state: RealtimeCallState): void {
    if (state === this.current) {
      return;
    }
    this.current = state;
    this.emit('state', state);
  }

  private emit<K extends keyof Events>(event: K, value: Events[K]): void {
    for (const handler of this.listeners.get(event) ?? []) {
      try {
        (handler as (value: Events[K]) => void)(value);
      } catch {
        // A listener's error must not break the call.
      }
    }
  }
}

/** The endpoint path the server maps by default. */
export const defaultEndpoint = signalingPath;
