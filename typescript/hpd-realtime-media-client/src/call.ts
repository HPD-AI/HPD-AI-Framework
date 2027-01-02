// Hand-written runtime: one WebRTC call against WebRtcCallEndpoint, voice, camera and screen. The generator copies
// this file unchanged; only the signaling operations and models are generated.
import { CandidateTrickler } from './candidates.js';
import { checkDtmf, playDtmf } from './dtmf.js';
import { ControlChannel, applyRequest, checkRequest } from './control.js';
import type { WebRtcCandidate, WebRtcOfferResponse, WebRtcSectionKind } from './generated/models.js';
import { hangUp, sendCandidates, sendOffer, signalingPath } from './generated/services.js';
import { RealtimeMediaError } from './http.js';
import { Playback } from './playback.js';
import { NegotiationQueue, REQUEST_LIMIT_MS, Reconnection, Requests } from './queue.js';
import {
  LocalSource, capture, captureAgain, constraintsFor, isGone, isRefusal, isSound, isStream, listDevices, openDevices,
  readPermission, recoverable, stopCaptured, trackOf,
} from './sources.js';
import type { Captured } from './sources.js';
import { CallStats } from './stats.js';
import type {
  MediaKind,
  MediaRequest,
  RealtimeCallEvents,
  RealtimeCallOptions,
  RealtimeCallState,
  RealtimeCallStats,
  ReconnectPolicy,
  ScreenShareOptions,
  VideoRequest,
  VideoRequestSource,
} from './types.js';

// How often a request the server made is applied again: a source can change its size without saying, as a resized window does.
const REQUEST_CHECK_MS = 500;
/** How long `close()` waits for the server to confirm a hang-up. */
const HANG_UP_WAIT_MS = 2000;
/** How long a lost device keeps its section's direction, so that one back in time needs no offer. */
const RECOVERING_MS = 3000;
/** How long a page is hidden before pictures are paused. */
const HIDDEN_PAUSE_MS = 5000;
// A device whose track ends this soon, this many times in a row, waits for the devices to change.
const SHORT_LIVED_MS = 1000;
const MAX_SHORT_LIVED = 3;

const DefaultReconnect: Required<ReconnectPolicy> = { limitMs: 120_000, delayMs: 500, disconnectedGraceMs: 2000 };

/**
 * Whether the connection's DTLS failed, which is for good (W3C). Firefox fails it when it has something to send while an ICE
 * restart has no path yet, as its data channel does every 30 s.
 */
const encryptionFailed = (pc: RTCPeerConnection): boolean =>
  pc.getTransceivers().some(transceiver => transceiver.sender.transport?.state === 'failed') || pc.sctp?.transport.state === 'failed';

const hidden = (): boolean => globalThis.document?.visibilityState === 'hidden';

/** The order sections are first offered in. It says nothing to the server, which goes by their names. */
const Roles: readonly MediaKind[] = ['audio', 'video', 'screen', 'screenAudio'];

/** What an offer names each section (`sections`, by its `mid`). */
const SectionNames: Record<MediaKind, WebRtcSectionKind> = { audio: 'voice', video: 'camera', screen: 'screen', screenAudio: 'screenAudio' };

/**
 * How each section is sent. As the server ranks them: when the network is narrow, the voice first, then the screen and its
 * sound, then the camera. The screen's sound takes at most 128 kbit/s, whatever a server allows.
 */
const Encodings: Record<MediaKind, RTCRtpEncodingParameters> = {
  audio: { priority: 'high' },
  video: { priority: 'low' },
  screen: { priority: 'medium' },
  screenAudio: { priority: 'medium', maxBitrate: 128_000 },
};

/** What of a sender's parameters is the page's own; the rest is what the server asks for. */
interface SenderSettings {
  encoding: RTCRtpEncodingParameters;
  degradationPreference?: RTCDegradationPreference;
}

/** The sections that send a picture, by the name requests use. */
const RequestSources: Record<VideoRequestSource, MediaKind> = { camera: 'video', screen: 'screen' };

/** One section of the offer and the transceiver held for it. */
interface Section {
  transceiver: RTCRtpTransceiver;
  /** The direction in the last offer the server answered; null until it is in one. */
  offered: RTCRtpTransceiverDirection | null;
  /** The answer rejected it; it cannot be revived. */
  refused: boolean;
}

const ignore = (): void => undefined;

/**
 * One call to a `WebRtcCallEndpoint`. It keeps the call id the server returns, trickles late candidates, restarts ICE
 * with the same id when the connection drops, opens a lost microphone or camera again, sends the microphone, camera, screen
 * and its sound, and plays what the server sends. Errors are {@link RealtimeMediaError}s carrying the server's reason.
 *
 * ```ts
 * const call = await RealtimeCall.connect({ endpoint: '/offer', camera: true, receiveVideo: true, videoElement });
 * call.on('local', ({ kind, stream }) => console.log(kind, stream ? 'on' : 'off'));
 * await call.shareScreen();
 * await call.close();
 * ```
 */
export class RealtimeCall {
  private readonly options: RealtimeCallOptions;
  private readonly listeners = new Map<keyof RealtimeCallEvents, Set<(value: never) => void>>();
  private readonly reconnect: Required<ReconnectPolicy> | null;
  private readonly sources: Record<MediaKind, LocalSource> = {
    audio: new LocalSource('audio'),
    video: new LocalSource('video'),
    screen: new LocalSource('screen'),
    screenAudio: new LocalSource('screenAudio'),
  };
  private readonly remote: Record<MediaKind, { track: MediaStreamTrack; stream: MediaStream } | null> = {
    audio: null,
    video: null,
    screen: null,
    screenAudio: null,
  };
  private readonly playback: Playback;
  private readonly statistics = new CallStats();
  // The msid streams: the voice and the camera share one, which keeps them in step at the receiver; the screen has its own.
  private callStream: MediaStream | null = null;
  private screenStream: MediaStream | null = null;
  private sections: Partial<Record<MediaKind, Section>> = {};
  private pc: RTCPeerConnection | null = null;
  /** The last connection the server answered, while one in its place is not answered yet: closing it says goodbye to the server. */
  private leaving: RTCPeerConnection | null = null;
  private generation = 0;
  private id: string | null = null;
  /** Proves to the server that a request comes from this client. It is sent with every request and never shown. */
  private token: string | null = null;
  private current: RealtimeCallState = 'new';
  private noVideo = false;
  private noAudio = false;
  private receiveVideo: boolean;
  private receiveAudio: boolean;
  private control: ControlChannel | null = null;
  /** What the page wants of the server's pictures; it stays for the life of the call. */
  private readonly wishes = new Map<VideoRequestSource, VideoRequest>();
  /** What the server is told: the page's wish, and no picture while a hidden page would not show it. */
  private readonly told = new Map<VideoRequestSource, VideoRequest>();
  private readonly paused = new Set<VideoRequestSource>();
  private pauseTimer: ReturnType<typeof setTimeout> | null = null;
  private hiddenLong = false;
  /** What the server asks of the page's pictures, by what it asked of this connection. */
  private readonly asked = new Map<MediaKind, VideoRequest>();
  /** The last thing this connection heard of each of the server's pictures: whether it is over, and its number. */
  private readonly pictures = new Map<MediaKind, { number: number; ended: boolean }>();
  /** How the page set its senders (`peerConnection`), for the connection that takes the place of theirs. */
  private readonly settings = new Map<MediaKind, SenderSettings>();
  private readonly applying = new Map<MediaKind, { queued: boolean; done: Promise<void>; failures: number }>();
  private requestTimer: ReturnType<typeof setInterval> | null = null;
  private readonly negotiations = new NegotiationQueue(iceRestart => this.runNegotiation(iceRestart));
  private readonly candidates = new CandidateTrickler(candidates => this.sendCandidates(candidates));
  private disconnectedTimer: ReturnType<typeof setTimeout> | null = null;
  private readonly requests = new Requests();
  private readonly reconnection: Reconnection | null;
  private readonly deviceChanges: EventTarget | undefined;
  /** The call was lost, at the server or here; the page is told when the new one is answered. */
  private startingOver = false;
  private closed = false;
  private closing: Promise<void> | null = null;
  private released = false;
  private readonly onPageHide = (): void => this.closeForPageHide();
  private readonly onOnline = (): void => this.reconnection?.hint(true, 'online');
  private readonly onResume = (): void => this.reconnection?.hint(true, 'woke');
  private readonly onVisibility = (): void => (hidden() ? this.onHidden() : this.onVisible());
  private readonly onDeviceChange = (): void => void this.checkDevices();
  private readonly onPictureInPicture = (): void => this.updatePause();

  private constructor(options: RealtimeCallOptions) {
    this.options = options;
    this.receiveVideo = options.receiveVideo === true;
    this.receiveAudio = options.receiveAudio !== false;
    this.reconnect = options.reconnect === false ? null : { ...DefaultReconnect, ...options.reconnect };
    this.reconnection = this.reconnect && new Reconnection(this.reconnect, this.requests, {
      restart: () => this.negotiations.negotiate(true),
      connected: () => this.pc?.connectionState === 'connected',
      broken: () => this.pc?.connectionState === 'disconnected' || this.pc?.connectionState === 'failed',
      began: () => {
        this.clearDisconnectedTimer();
        this.setState('connecting');
      },
      report: error => this.emitError(error),
      failed: () => this.setState('failed'),
    });
    this.playback = new Playback(options, state => this.emit('playback', state));
    for (const [event, handler] of Object.entries(options.on ?? {})) {
      if (handler) {
        this.on(event as keyof RealtimeCallEvents, handler as never);
      }
    }
    if (options.closeOnPageHide !== false) {
      globalThis.addEventListener?.('pagehide', this.onPageHide);
    }
    this.deviceChanges = options.deviceChanges ?? globalThis.navigator?.mediaDevices;
    this.deviceChanges?.addEventListener?.('devicechange', this.onDeviceChange);
    globalThis.addEventListener?.('online', this.onOnline);
    globalThis.document?.addEventListener?.('resume', this.onResume);
    globalThis.document?.addEventListener?.('visibilitychange', this.onVisibility);
    for (const element of [options.videoElement, options.screenElement]) {
      element?.addEventListener?.('enterpictureinpicture', this.onPictureInPicture);
      element?.addEventListener?.('leavepictureinpicture', this.onPictureInPicture);
    }
    if (hidden()) {
      this.onHidden();
    }
  }

  /**
   * Opens the microphone and camera asked for, sends the offer, and applies the answer.
   *
   * @throws {RealtimeMediaError} The server's reason when it refuses the call, `media_not_supported` when it accepts
   * none of the sections offered, or `media_unavailable` when a device cannot be opened or nothing would be offered.
   */
  static async connect(options: RealtimeCallOptions = {}): Promise<RealtimeCall> {
    const microphone = options.microphone ?? true;
    const camera = options.camera ?? false;
    if (microphone === false && camera === false && options.receiveAudio === false && !options.receiveVideo) {
      throw new RealtimeMediaError('media_unavailable', 'The call would offer nothing: send or receive audio or video.');
    }
    const call = new RealtimeCall(options);
    try {
      await call.openAtConnect(microphone, camera);
      await call.negotiations.negotiate();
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

  /** The server's voice, while it arrives. */
  get remoteAudio(): MediaStream | null {
    return this.remote.audio?.stream ?? null;
  }

  /** The server's camera or avatar, while it arrives. */
  get remoteVideo(): MediaStream | null {
    return this.remote.video?.stream ?? null;
  }

  /** The server's screen, while it arrives. */
  get remoteScreen(): MediaStream | null {
    return this.remote.screen?.stream ?? null;
  }

  /** The sound of the server's screen, while it arrives. */
  get remoteScreenAudio(): MediaStream | null {
    return this.remote.screenAudio?.stream ?? null;
  }

  /** The camera being sent, for a self view. */
  get localCamera(): MediaStream | null {
    return this.sources.video.stream;
  }

  /** The screen being shared, for a self view. */
  get localScreen(): MediaStream | null {
    return this.sources.screen.stream;
  }

  /** The server rejected the audio section offered last. {@link setMicrophone} offers a new one. */
  get audioRefused(): boolean {
    return this.noAudio;
  }

  /** The server rejected video: {@link setCamera} and {@link shareScreen} reject. */
  get videoRefused(): boolean {
    return this.noVideo;
  }

  /** The underlying peer connection, for anything this class does not cover. */
  get peerConnection(): RTCPeerConnection {
    return this.pc!;
  }

  /** Subscribes to an event; returns the unsubscribe function. */
  on<K extends keyof RealtimeCallEvents>(event: K, handler: (value: RealtimeCallEvents[K]) => void): () => void {
    let set = this.listeners.get(event);
    if (!set) {
      set = new Set();
      this.listeners.set(event, set);
    }
    set.add(handler as (value: never) => void);
    return () => set!.delete(handler as (value: never) => void);
  }

  /**
   * Turns the camera on or off, or changes it. Off stops the camera, so its light goes out; a stream you passed is
   * only detached. `true` opens what was used last, on the same device. The capture starts at once; the returned
   * promise resolves when the server has the newest state.
   *
   * @throws {RealtimeMediaError} `media_unavailable` when the camera cannot be opened, `media_not_supported` when the
   * server refuses video, `invalid_state` when the call is closed.
   */
  setCamera(camera: MediaRequest): Promise<void> {
    return this.set('video', camera);
  }

  /**
   * Turns the microphone on or off, or changes it, as {@link setCamera} does the camera. A call that offered no audio
   * section, or whose audio section was refused, offers a new one.
   */
  setMicrophone(microphone: MediaRequest): Promise<void> {
    return this.set('audio', microphone);
  }

  /**
   * Shares the screen, beside the camera, with the sound of what is shared. Call it from a click: the browser asks what to
   * share at once. The share ends with {@link stopScreenShare} or the browser's own control, and when either of its two
   * tracks ends; both raise `local` with a null stream. While a share is on, another call without a stream changes nothing.
   *
   * A browser may give no sound, and a server may take none: the picture is shared all the same, without an error.
   *
   * A stream of your own is shared instead of a capture: its first video track, and its first live audio track if it has
   * one. The call never stops them.
   *
   * @throws {RealtimeMediaError} `media_unavailable` when nothing was shared, `media_not_supported` when the server
   * refuses video, `invalid_state` when the call is closed.
   */
  shareScreen(share: ScreenShareOptions | MediaStream = {}): Promise<void> {
    return isStream(share) ? this.set('screen', share) : this.set('screen', true, share.audio !== false);
  }

  /** Stops sharing the screen and its sound. */
  stopScreenShare(): Promise<void> {
    return this.set('screen', false);
  }

  /**
   * Starts or stops receiving the server's camera or avatar, its screen and the screen's sound. The missing sections are added, or their
   * direction changed, and offered: ICE is not restarted and the voice goes on.
   *
   * @throws {RealtimeMediaError} `media_not_supported` when the server refuses video, `invalid_state` when the call is closed.
   */
  setReceiveVideo(receive: boolean): Promise<void> {
    if (this.closed) {
      return Promise.reject(new RealtimeMediaError('invalid_state', 'The call is closed.'));
    }
    if (receive && this.noVideo) {
      return Promise.reject(refusal('video'));
    }
    this.receiveVideo = receive;
    const pictures: MediaKind[] = ['video', 'screen', 'screenAudio'];
    return this.receiving(receive ? pictures : [], pictures);
  }

  /**
   * Starts or stops receiving the server's voice, as {@link setReceiveVideo} does the pictures. While it is not received
   * the elements play muted.
   *
   * @throws {RealtimeMediaError} `media_not_supported` when the server refuses audio, `invalid_state` when the call is closed.
   */
  setReceiveAudio(receive: boolean): Promise<void> {
    if (this.closed) {
      return Promise.reject(new RealtimeMediaError('invalid_state', 'The call is closed.'));
    }
    this.receiveAudio = receive;
    this.playback.setSilent(!receive);
    return this.receiving(receive ? ['audio'] : [], ['audio']);
  }

  /**
   * Asks the server for less of one of its pictures, or for all of it again with `{}`. It is a wish, kept before there is
   * a picture and sent again when the call starts over. A server whose application takes no video ignores it.
   *
   * @throws {RealtimeMediaError} `invalid_state` when the call is closed.
   * @throws {RangeError} When a size or frame rate is out of bounds.
   */
  setVideoRequest(source: VideoRequestSource, request: VideoRequest): void {
    const wish = checkRequest(request);
    if (this.closed) {
      throw new RealtimeMediaError('invalid_state', 'The call is closed.');
    }
    this.wishes.set(source, wish);
    this.tell(source);
  }

  /** Plays every element that has the server's media. Call it from a click after a `blocked` playback event. */
  startPlayback(): Promise<void> {
    return this.playback.start();
  }

  /** Restarts ICE now and renegotiates the same call. A try of the client's own that is under way is given up for it. */
  async restart(): Promise<void> {
    if (this.closed) {
      throw new RealtimeMediaError('invalid_state', 'The call is closed.');
    }
    this.reconnection?.overtake();
    await this.negotiations.negotiate(true);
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
   * @throws {RealtimeMediaError} `dtmf_unavailable` when the call is closed, does not send audio, or the browser has no
   * telephone-event to send on.
   * @throws {RangeError} When `tones` holds another character or a duration is out of range.
   */
  sendDtmf(tones: string, durationMs = 100, gapMs = 70): Promise<void> {
    checkDtmf(tones, durationMs, gapMs);
    if (this.closed) {
      throw new RealtimeMediaError('dtmf_unavailable', 'The call is closed.');
    }
    const sender = this.sources.audio.track ? this.sections.audio?.transceiver.sender : null;
    return playDtmf(sender?.dtmf ?? null, tones, durationMs, gapMs);
  }

  /**
   * Reads round-trip time and, for the voice, the camera, the screen and its sound, what was sent and received. Sections are told
   * apart by the transceivers this client holds. Counters are totals for the call, also across restarts.
   */
  stats(): Promise<RealtimeCallStats> {
    const sections = Roles.flatMap(kind => {
      const section = this.sections[kind];
      return section && !section.refused ? [{ kind, transceiver: section.transceiver }] : [];
    });
    return this.statistics.read(this.generation, sections).then(read => ({ ...read, reconnects: this.reconnection?.record ?? [] }));
  }

  /**
   * Hangs up: tells the server (a `DELETE` with the call id, sent with `keepalive` so it survives a
   * page unload), then closes the connection, stops the devices this call opened, empties its elements, and removes
   * its audio element. The hang-up is best effort: a call the server no longer has, or a request that
   * cannot be sent, does not stop the close, and `close()` never rejects because of it. `close()`
   * waits at most two seconds for the server's reply. Unless `closeOnPageHide` is `false`, the page going away
   * (`pagehide`) closes the call the same way, without waiting for the reply.
   */
  close(): Promise<void> {
    this.closing ??= this.runClose();
    return this.closing;
  }

  private async runClose(): Promise<void> {
    this.halt();
    await this.sendHangUp();
    this.dispose();
  }

  /** The page is going away: nothing after this handler is sure to run, so hang up and release now. */
  private closeForPageHide(): void {
    if (!this.closing) {
      this.halt();
      void this.sendHangUp();
      this.closing = Promise.resolve();
    }
    this.dispose();
  }

  /** Nothing more is negotiated, tried or opened. */
  private halt(): void {
    this.closed = true;
    this.negotiations.stop();
    this.clearDisconnectedTimer();
    this.reconnection?.stop();
    this.requests.abort();
    this.clearPauseTimer();
    for (const kind of Roles) {
      this.forget(this.sources[kind]);
    }
  }

  private dispose(): void {
    if (this.released) {
      return;
    }
    this.released = true;
    globalThis.removeEventListener?.('pagehide', this.onPageHide);
    globalThis.removeEventListener?.('online', this.onOnline);
    globalThis.document?.removeEventListener?.('resume', this.onResume);
    globalThis.document?.removeEventListener?.('visibilitychange', this.onVisibility);
    this.deviceChanges?.removeEventListener?.('devicechange', this.onDeviceChange);
    for (const element of [this.options.videoElement, this.options.screenElement]) {
      element?.removeEventListener?.('enterpictureinpicture', this.onPictureInPicture);
      element?.removeEventListener?.('leavepictureinpicture', this.onPictureInPicture);
    }
    this.control?.close();
    this.forgetRequests();
    this.leaving?.close();
    this.leaving = null;
    this.pc?.close();
    for (const kind of Roles) {
      this.sources[kind].generation++;
      this.release(this.sources[kind]);
    }
    this.updateRemote();
    this.playback.release();
    this.setState('closed');
  }

  private async sendHangUp(): Promise<void> {
    if (!this.id) {
      return;
    }
    const sent = hangUp({ ...this.options, keepalive: true }, { pc_id: this.id, ...this.proof() }).then(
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

  // --- what the page sends -------------------------------------------------------------------------------------

  private async openAtConnect(microphone: MediaRequest, camera: MediaRequest): Promise<void> {
    const wanted: [LocalSource, MediaRequest][] = [[this.sources.audio, microphone], [this.sources.video, camera]];
    const devices: MediaStreamConstraints = {};
    for (const [source, request] of wanted) {
      if (request === false) {
        continue;
      }
      source.wanted = true;
      source.last = request;
      if (!isStream(request)) {
        devices[source.kind === 'audio' ? 'audio' : 'video'] = constraintsFor(source, request);
      }
    }

    // One request for both devices, so the user is asked once.
    const opened = devices.audio || devices.video ? await openDevices(this.options, devices) : null;
    try {
      for (const [source, request] of wanted) {
        if (request !== false) {
          this.adopt(source, trackOf(isStream(request) ? request : opened!, source.kind, !isStream(request)));
        }
      }
    } catch (error) {
      // A stream passed for one had no track: what was opened for the other must not stay on.
      opened?.getTracks().forEach(track => track.stop());
      throw error;
    }
  }

  /** `sound`: a screen is captured with its sound. */
  private set(kind: MediaKind, request: MediaRequest, sound = false): Promise<void> {
    if (this.closed) {
      return Promise.reject(new RealtimeMediaError('invalid_state', 'The call is closed.'));
    }
    const source = this.sources[kind];
    if (request === false) {
      return this.operate(source, () => this.turnOff(source));
    }
    if (kind !== 'audio' && this.noVideo) {
      return Promise.reject(refusal(kind));
    }
    // Already on, or on its way: `true` asks for nothing new, and must not open the device twice.
    // A device that stands in for a lost one is not what `true` asks for.
    const asked = kind === 'screen' || !source.owned || source.chosen === source.deviceId;
    if (request === true && source.wanted && (source.opening || (source.track?.readyState === 'live' && asked))
      && !this.sections[kind]?.refused) {
      return source.latest.then(() => this.negotiations.settled());
    }
    return this.operate(source, generation => this.turnOn(source, request, generation, sound));
  }

  private operate(source: LocalSource, operation: (generation: number) => Promise<void>): Promise<void> {
    const generation = ++source.generation;
    const result = operation(generation);
    source.latest = result;
    source.latestGeneration = generation;
    // The caller gets the failure; nothing else must see it as unhandled.
    result.catch(ignore);
    return result;
  }

  /** A screen and its sound are one share: whatever changes the picture's source changes both. */
  private partsOf(source: LocalSource): LocalSource[] {
    return source.kind === 'screen' ? [source, this.sources.screenAudio] : [source];
  }

  private async turnOn(
    source: LocalSource, request: true | MediaTrackConstraints | MediaStream, generation: number, sound: boolean,
  ): Promise<void> {
    const wasOn = source.track !== null;
    source.wanted = true;
    source.opening = true;
    // A screen is asked for anew each time: a stream shared before is not what `shareScreen()` means.
    const asked = request === true && source.kind !== 'screen' ? source.last : request;
    let captured: Captured;
    try {
      // Not awaited before this call: the capture must start inside the caller's click.
      captured = await capture(this.options, source, asked, sound);
    } catch (error) {
      if (source.generation !== generation) {
        return this.overtaken(source, generation);
      }
      source.opening = false;
      source.wanted = source.track !== null || source.lost;
      // What the page asked for cannot be had, so a lost device is looked for again.
      void this.reacquire(source);
      throw error;
    }
    if (source.generation !== generation || this.closed) {
      // Turned off, or changed again, while the device opened: it must not stay live.
      stopCaptured(captured);
      return this.overtaken(source, generation);
    }
    source.opening = false;
    if (source.kind !== 'audio' && this.noVideo) {
      // Refused while the device opened.
      stopCaptured(captured);
      source.wanted = false;
      this.forget(source);
      throw refusal(source.kind);
    }
    source.last = asked;
    if (request !== true) {
      source.chosen = undefined;
    }
    this.adopt(source, captured);
    if (source.kind === 'screen') {
      this.adoptShared(captured.sound);
    }
    for (const part of this.partsOf(source)) {
      this.apply(part.kind);
    }
    try {
      await this.negotiations.negotiate();
    } catch (error) {
      if (source.generation === generation && !wasOn) {
        for (const part of this.partsOf(source)) {
          this.drop(part);
        }
      }
      throw error;
    }
    if (this.sections[source.kind]?.refused && source.generation === generation) {
      throw refusal(source.kind);
    }
  }

  private turnOff(source: LocalSource): Promise<void> {
    for (const part of this.partsOf(source)) {
      this.drop(part);
    }
    return this.negotiations.negotiate();
  }

  /** The sound that came with a new picture of the screen, or none: what an earlier share sent goes then. */
  private adoptShared(sound: Captured | undefined): void {
    const source = this.sources.screenAudio;
    source.wanted = sound !== undefined;
    if (sound) {
      this.adopt(source, sound);
    } else {
      this.release(source);
    }
  }

  /** The source sends nothing from now on. */
  private drop(source: LocalSource): void {
    source.wanted = false;
    source.opening = false;
    this.forget(source);
    this.release(source);
    this.apply(source.kind);
  }

  /** A newer operation took over: the promise resolves when that one does. */
  private overtaken(source: LocalSource, generation: number): Promise<void> {
    return source.latestGeneration > generation ? source.latest.catch(ignore) : this.negotiations.settled();
  }

  private adopt(source: LocalSource, captured: Captured): void {
    if (source.owned && source.track && source.track !== captured.track) {
      source.track.stop();
    }
    this.forget(source);
    const { track } = captured;
    source.track = track;
    source.owned = captured.owned;
    source.stream = new MediaStream([track]);
    if (captured.owned) {
      source.deviceId = track.getSettings?.().deviceId || source.deviceId;
      source.chosen ??= source.deviceId;
    }
    track.addEventListener('ended', () => this.onTrackEnded(source, track));
    const interrupted = (): void => {
      if (!this.closed && source.track === track) {
        this.emitLocal(source);
      }
    };
    track.addEventListener('mute', interrupted);
    track.addEventListener('unmute', interrupted);
    this.emitLocal(source);
  }

  private emitLocal(source: LocalSource): void {
    this.emit('local', { kind: source.kind, stream: source.stream, interrupted: source.track?.muted === true });
  }

  /** Lets go of a source's track: stopped when the call opened it, only detached when the page passed it. */
  private release(source: LocalSource): void {
    if (!source.track) {
      return;
    }
    if (source.owned) {
      source.track.stop();
    }
    source.track = null;
    source.stream = null;
    this.emitLocal(source);
  }

  /** The device was unplugged, or the user pressed the browser's "Stop sharing". */
  private onTrackEnded(source: LocalSource, track: MediaStreamTrack): void {
    if (this.closed || source.track !== track) {
      return;
    }
    if (recoverable(source)) {
      this.lose(source);
      void this.reacquire(source);
      return;
    }
    if (source.kind === 'screen' || source.kind === 'screenAudio') {
      // A screen needs a click, so the share is over: the end of either track ends both.
      this.drop(this.sources.screen);
      this.drop(this.sources.screenAudio);
    } else {
      // A stream of the page's stays wanted, to be sent again if the call has to start over.
      this.release(source);
      this.apply(source.kind);
    }
    void this.negotiations.negotiate().catch(error => this.emitError(error));
  }

  // --- lost devices --------------------------------------------------------------------------------------------

  /** A device of the call's own is gone: the source is `recovering`, its section as it was, for a moment. */
  private lose(source: LocalSource): void {
    source.shortLived = performance.now() - source.regainedAt < SHORT_LIVED_MS ? source.shortLived + 1 : 0;
    source.lost = true;
    source.failure = null;
    source.reported = false;
    source.recovering ??= setTimeout(() => this.stopRecovering(source), RECOVERING_MS);
    this.release(source);
    this.apply(source.kind);
  }

  /** The device did not come back in time: the direction is given up, and the source stays lost. */
  private stopRecovering(source: LocalSource): void {
    if (!source.recovering) {
      return;
    }
    clearTimeout(source.recovering);
    source.recovering = null;
    if (this.closed) {
      return;
    }
    this.reportLost(source);
    this.apply(source.kind);
    void this.negotiations.negotiate().catch(error => this.emitError(error));
  }

  private reportLost(source: LocalSource): void {
    if (source.lost && source.failure && !source.reported) {
      source.reported = true;
      this.emitError(source.failure);
    }
  }

  /** The source is no longer lost: turned on or off, or the call is over. */
  private forget(source: LocalSource): void {
    source.lost = false;
    source.denied = null;
    source.failure = null;
    source.unwatch?.();
    source.unwatch = null;
    if (source.recovering) {
      clearTimeout(source.recovering);
      source.recovering = null;
    }
  }

  /**
   * Tries to open a lost device. It does not overtake anything: whatever the page asks meanwhile overtakes it. Nothing is
   * opened on a hidden page, and nothing against a permission that was taken away.
   */
  private async reacquire(source: LocalSource): Promise<void> {
    if (this.closed || !source.lost || source.opening || hidden() || source.shortLived >= MAX_SHORT_LIVED) {
      return;
    }
    const { generation } = source;
    if (source.attempt === generation) {
      source.again = true;
      return;
    }
    source.attempt = generation;
    const current = (): boolean => !this.closed && source.lost && source.generation === generation;
    try {
      do {
        source.again = false;
        const permission = await readPermission(this.options, source.kind);
        if (!current() || hidden()) {
          return;
        }
        if (permission?.state === 'denied') {
          this.deny(source, 'denied', permission);
          return;
        }
        // After a refusal only the permission given back counts, or the page's own call.
        if (source.denied && !(source.denied === 'denied' && permission?.state === 'granted')) {
          return;
        }
        let captured: Captured;
        try {
          captured = await captureAgain(this.options, source);
        } catch (error) {
          if (!current()) {
            return;
          }
          if (isRefusal(error)) {
            this.deny(source, 'refused', permission, error);
            return;
          }
          source.failure = error as RealtimeMediaError;
          continue;
        }
        if (!current()) {
          stopCaptured(captured);
          return;
        }
        source.attempt = null;
        source.regainedAt = performance.now();
        this.adopt(source, captured);
        this.apply(source.kind);
        // Not awaited: this may run inside a negotiation.
        void this.negotiations.negotiate().catch(error => this.emitError(error));
        return;
      } while (source.again && current());
      if (!source.recovering && current()) {
        this.reportLost(source);
      }
    } finally {
      if (source.attempt === generation) {
        source.attempt = null;
      }
    }
  }

  private deny(source: LocalSource, how: 'denied' | 'refused', permission: PermissionStatus | null, cause?: unknown): void {
    const first = source.denied === null;
    source.denied = how;
    source.reported = true;
    if (!source.unwatch && permission?.addEventListener) {
      const changed = (): void => {
        if (permission.state === 'granted') {
          source.denied = null;
          void this.reacquire(source);
        }
      };
      permission.addEventListener('change', changed);
      source.unwatch = () => permission.removeEventListener('change', changed);
    }
    this.stopRecovering(source);
    if (first) {
      const device = source.kind === 'audio' ? 'microphone' : 'camera';
      this.emitError(new RealtimeMediaError('media_denied', `The ${device} is not opened again: its permission was taken away.`,
        undefined, undefined, (cause as RealtimeMediaError | undefined)?.browserError));
    }
  }

  /** The devices changed, or the page is seen again: what is gone is noticed, and what is lost is tried again. */
  private async checkDevices(): Promise<void> {
    const sources = [this.sources.audio, this.sources.video];
    for (const source of sources) {
      source.shortLived = 0;
      void this.reacquire(source);
    }
    const devices = await listDevices(this.options);
    for (const source of sources) {
      const { track } = source;
      // Some browsers say that the track ended only after the list has changed.
      if (!this.closed && track && recoverable(source)
        && (track.readyState === 'ended' || (devices !== null && isGone(devices, source.kind, track)))) {
        this.onTrackEnded(source, track);
      }
    }
  }

  /** A device still muted when the page is seen again is opened once more. */
  private async renew(source: LocalSource): Promise<void> {
    const { track, generation } = source;
    if (!track?.muted || !recoverable(source) || source.opening) {
      return;
    }
    // The muted track stays until there is another, unless it ends meanwhile.
    const current = (): boolean => !this.closed && source.generation === generation && (source.track === track || source.lost);
    const permission = await readPermission(this.options, source.kind);
    if (!current() || hidden() || permission?.state === 'denied') {
      return;
    }
    let captured: Captured;
    try {
      captured = await captureAgain(this.options, source);
    } catch (error) {
      if (current()) {
        this.emitError(error);
      }
      return;
    }
    if (!current()) {
      stopCaptured(captured);
      return;
    }
    this.adopt(source, captured);
    this.apply(source.kind);
    await this.negotiations.negotiate().catch(error => this.emitError(error));
  }

  // --- the page hidden and seen --------------------------------------------------------------------------------

  private onHidden(): void {
    if (this.options.pauseWhenHidden === false || this.pauseTimer || this.hiddenLong) {
      return;
    }
    this.pauseTimer = setTimeout(() => {
      this.pauseTimer = null;
      this.hiddenLong = true;
      this.updatePause();
    }, HIDDEN_PAUSE_MS);
  }

  private onVisible(): void {
    this.clearPauseTimer();
    this.hiddenLong = false;
    this.updatePause();
    // A browser may have stopped the elements meanwhile; a refusal raises `blocked`.
    void this.playback.start();
    this.reconnection?.hint(false, 'seen');
    void this.checkDevices();
    void this.renew(this.sources.audio);
    void this.renew(this.sources.video);
  }

  private clearPauseTimer(): void {
    if (this.pauseTimer) {
      clearTimeout(this.pauseTimer);
      this.pauseTimer = null;
    }
  }

  private updatePause(): void {
    for (const source of Object.keys(RequestSources) as VideoRequestSource[]) {
      const element = this.playback.elementFor(source === 'camera' ? 'video' : 'screen');
      const pause = this.hiddenLong && element !== null && !inPictureInPicture(element);
      if (pause !== this.paused.has(source)) {
        if (pause) {
          this.paused.add(source);
        } else {
          this.paused.delete(source);
        }
        this.tell(source);
      }
    }
  }

  /** The page's wish and the pause of a hidden page are kept apart; the smaller wish is the one sent. */
  private tell(source: VideoRequestSource): void {
    const wish = this.wishes.get(source) ?? {};
    this.told.set(source, this.paused.has(source) ? { ...wish, paused: true } : wish);
    this.control?.send(source);
  }

  /**
   * Before starting over after a lost call: opens again the devices of the call's own that ended meanwhile, as far as a
   * lost device may be opened now.
   */
  private async reopen(): Promise<void> {
    for (const kind of Roles) {
      const source = this.sources[kind];
      // A share ends as a whole, also one that ended without saying so.
      if (kind === 'screen' && this.partsOf(source).some(part => part.track?.readyState === 'ended')) {
        this.partsOf(source).forEach(part => this.drop(part));
      }
      if (source.track?.readyState === 'ended') {
        source.lost = recoverable(source);
        source.failure = null;
        source.reported = false;
        this.release(source);
      }
      await this.reacquire(source);
    }
  }

  // --- sections ------------------------------------------------------------------------------------------------

  /** Whether a section of this kind sends: there is a track, or the source is `recovering`. */
  private sends(kind: MediaKind): boolean {
    return this.sources[kind].track !== null || this.sources[kind].recovering !== null;
  }

  private directionOf(kind: MediaKind): RTCRtpTransceiverDirection {
    const send = this.sends(kind);
    const receive = kind === 'audio' ? this.receiveAudio : this.receiveVideo;
    return send ? (receive ? 'sendrecv' : 'sendonly') : receive ? 'recvonly' : 'inactive';
  }

  // Always addTransceiver, and the reference is kept: addTrack would put a screen into the unused camera section.
  private addSection(kind: MediaKind): Section {
    const source = this.sources[kind];
    const shared = kind === 'screen' || kind === 'screenAudio';
    const stream = shared ? (this.screenStream ??= new MediaStream()) : (this.callStream ??= new MediaStream());
    const transceiver = this.pc!.addTransceiver(source.track ?? (isSound(kind) ? 'audio' : 'video'), {
      direction: this.directionOf(kind),
      streams: [stream],
      sendEncodings: [{ ...(this.settings.get(kind)?.encoding ?? Encodings[kind]) }],
    });
    transceiver.receiver.track.addEventListener('unmute', () => this.updateRemote());
    const section = (this.sections[kind] = { transceiver, offered: null, refused: false });
    // Whoever offers video offers the control channel with it; a call that is only audio has none.
    if (!isSound(kind)) {
      this.control ??= this.createControl();
      this.request(kind);
    }
    return section;
  }

  // --- receiving and requests ----------------------------------------------------------------------------------

  /** Adds the sections that are missing to receive, gives the others their new direction, and offers. */
  private async receiving(needed: MediaKind[], changed: MediaKind[]): Promise<void> {
    if (this.pc) {
      for (const kind of needed) {
        const section = this.sections[kind];
        // A refused audio section cannot be revived, so another is added.
        if (!section || (section.refused && isSound(kind))) {
          this.addSection(kind);
        }
      }
      for (const kind of changed) {
        const section = this.sections[kind];
        if (section && !section.refused) {
          section.transceiver.direction = this.directionOf(kind);
        }
      }
    }
    await this.negotiations.negotiate();
    // A server without screen sound does not refuse video.
    const refused = needed.find(kind => kind !== 'screenAudio' && this.sections[kind]?.refused);
    if (refused) {
      throw refusal(refused);
    }
  }

  private createControl(): ControlChannel {
    const pc = this.pc!;
    return new ControlChannel(
      pc,
      this.told,
      (source, request) => {
        if (pc === this.pc && !this.closed) {
          this.asked.set(RequestSources[source], request);
          this.request(RequestSources[source]);
        }
      },
      picture => {
        const kind = RequestSources[picture.source];
        // Only what is newer counts, so that a late end cannot blank a picture that began since.
        if (pc === this.pc && !this.closed && picture.number > (this.pictures.get(kind)?.number ?? 0)) {
          this.pictures.set(kind, picture);
          this.updateRemote();
        }
      },
      () => {
        // Nothing could take back a pause any more, so what was asked ends with the channel. Nothing could say that a
        // picture began again either, so the last one is shown.
        if (pc === this.pc && !this.closed) {
          this.pictures.clear();
          this.updateRemote();
          for (const kind of this.asked.keys()) {
            this.asked.set(kind, {});
            this.request(kind);
          }
        }
      });
  }

  /** Applies what the server asks of a picture to its sender, after whatever is being applied to it now. */
  private request(kind: MediaKind): void {
    if (!this.asked.has(kind)) {
      return;
    }
    this.requestTimer ??= setInterval(() => {
      for (const asked of this.asked.keys()) {
        this.request(asked);
      }
    }, REQUEST_CHECK_MS);
    let state = this.applying.get(kind);
    if (!state) {
      this.applying.set(kind, (state = { queued: false, done: Promise.resolve(), failures: 0 }));
    }
    const turn = state;
    if (turn.queued) {
      return;
    }
    turn.queued = true;
    turn.done = turn.done.then(async () => {
      turn.queued = false;
      const request = this.asked.get(kind);
      const section = this.sections[kind];
      if (!request || !section || section.refused || this.closed) {
        return;
      }
      try {
        await applyRequest(section.transceiver.sender, request);
        turn.failures = 0;
      } catch (error) {
        // A negotiation can come between reading and setting; the next turn tries again. One that keeps failing is said once.
        if (++turn.failures === 5 && !this.closed) {
          this.emitError(error);
        }
      }
    });
  }

  private keepSettings(): void {
    for (const kind of Roles) {
      const parameters = this.sections[kind]?.transceiver.sender.getParameters();
      const encoding = parameters?.encodings?.[0];
      if (!encoding) {
        continue;
      }
      // Not the size, the frame rate and the pause, which the server asks for; nor what a browser only reports, such as the
      // `ssrc` of Safari, which it refuses in a new section.
      const own: RTCRtpEncodingParameters = {};
      if (encoding.maxBitrate !== undefined) own.maxBitrate = encoding.maxBitrate;
      if (encoding.priority !== undefined) own.priority = encoding.priority;
      if (encoding.networkPriority !== undefined) own.networkPriority = encoding.networkPriority;
      this.settings.set(kind, { encoding: own, degradationPreference: parameters!.degradationPreference });
    }
  }

  /** What `sendEncodings` cannot say. Before the first picture leaves, so that it has the size the page wants. */
  private async restoreSettings(): Promise<void> {
    for (const [kind, settings] of this.settings) {
      const sender = this.sections[kind]?.transceiver.sender;
      if (!sender || !settings.degradationPreference) {
        continue;
      }
      const parameters = sender.getParameters();
      if (parameters.degradationPreference === settings.degradationPreference) {
        continue;
      }
      parameters.degradationPreference = settings.degradationPreference;
      try {
        await sender.setParameters(parameters);
      } catch (error) {
        this.emitError(error);
      }
    }
    this.settings.clear();
  }

  private forgetRequests(): void {
    this.pictures.clear();
    this.asked.clear();
    this.applying.clear();
    if (this.requestTimer) {
      clearInterval(this.requestTimer);
      this.requestTimer = null;
    }
  }

  /** Puts what a source sends now into its section, adding the section when it is first needed. */
  private apply(kind: MediaKind): void {
    if (!this.pc || this.closed) {
      return;
    }
    const source = this.sources[kind];
    let section = this.sections[kind];
    if (!section || (section.refused && isSound(kind))) {
      if (!source.track) {
        return;
      }
      section = this.addSection(kind);
    }
    if (section.refused) {
      return;
    }
    const { transceiver } = section;
    if (transceiver.sender.track !== source.track) {
      // Another source may be another size.
      void transceiver.sender.replaceTrack(source.track).then(() => this.request(kind), error => this.emitError(error));
    }
    transceiver.direction = this.directionOf(kind);
  }

  private needsNegotiation(): boolean {
    return Roles.some(kind => {
      const section = this.sections[kind];
      return section !== undefined && !section.refused && section.transceiver.direction !== section.offered;
    });
  }

  /** Reads the answer: which sections the server rejected, and which of its media there are now. */
  private readAnswer(first: boolean): void {
    const refused: MediaKind[] = [];
    let accepted = false;
    for (const kind of Roles) {
      const section = this.sections[kind];
      if (!section || section.offered === null) {
        continue;
      }
      const current = section.transceiver.currentDirection;
      if (kind === 'screenAudio') {
        // Answered inactive, or refused: this server takes no screen sound. The picture goes on, and nothing is said.
        section.refused ||= current === 'stopped';
        if (sends(section.offered) && !sends(current)) {
          this.drop(this.sources.screenAudio);
        }
        continue;
      }
      if (current !== 'stopped') {
        accepted = true;
        if (kind === 'audio') this.noAudio = false;
        continue;
      }
      if (!section.refused) {
        section.refused = true;
        refused.push(kind);
      }
    }

    if (refused.length > 0) {
      const audio = refused.includes('audio');
      const video = refused.some(kind => kind !== 'audio');
      this.noAudio ||= audio;
      this.noVideo ||= video;
      for (const kind of refused) {
        for (const source of this.partsOf(this.sources[kind])) {
          source.wanted = false;
          this.forget(source);
          this.release(source);
        }
      }
      if (audio) this.emitError(refusal('audio'));
      if (video) this.emitError(refusal('video'));
      if (first && !accepted) {
        throw refusal(video ? 'video' : 'audio');
      }
    }

    this.updateRemote();
  }

  /**
   * The server's media of a role starts when the answer lets it send and the first of it arrives, and ends when a
   * later answer takes the direction away. A picture also ends when the server says so, and starts again when it says
   * that. A server that only stops writing changes nothing: the last picture stays.
   */
  private updateRemote(): void {
    const changed: MediaKind[] = [];
    for (const kind of Roles) {
      const section = this.sections[kind];
      const direction = section && !section.refused && !this.closed ? section.transceiver.currentDirection : null;
      const track = direction === 'sendrecv' || direction === 'recvonly' ? section!.transceiver.receiver.track : null;
      const before = this.remote[kind];
      const live = track && !this.pictures.get(kind)?.ended && (before?.track === track || !track.muted) ? track : null;
      if ((before?.track ?? null) !== live) {
        this.remote[kind] = live ? { track: live, stream: new MediaStream([live]) } : null;
        changed.push(kind);
      }
    }
    if (changed.length === 0) {
      return;
    }
    this.playback.update({
      audio: this.remote.audio?.track ?? null,
      video: this.remote.video?.track ?? null,
      screen: this.remote.screen?.track ?? null,
      screenAudio: this.remote.screenAudio?.track ?? null,
    });
    for (const kind of changed) {
      this.emit('track', { kind, stream: this.remote[kind]?.stream ?? null });
    }
  }

  // --- negotiation ---------------------------------------------------------------------------------------------

  private async runNegotiation(iceRestart: boolean): Promise<void> {
    const first = this.pc === null;
    // An ICE restart cannot bring back a connection whose encryption failed, and a new call that was asked for and not
    // answered is still to be asked for: the server may have the lost one.
    const anew = !first && (this.startingOver || (iceRestart && encryptionFailed(this.pc!)));
    if (first) {
      this.createConnection();
    } else if (!anew && iceRestart) {
      this.pc!.restartIce();
      this.candidates.reset();
    } else if (!anew && !this.needsNegotiation()) {
      return;
    }
    if (this.current === 'new') {
      this.setState('connecting');
    }

    let answer = anew ? 'unknown_call' as const : await this.exchange(first || iceRestart, {});
    if (answer === 'unknown_call') {
      // The connection is over, here or at the server, or the server no longer has the call. The offer of a new connection, with the same
      // sections, brings the page back to its call if that still waits; otherwise the server answers with a new one.
      this.startingOver = true;
      await this.stats().catch(ignore);
      await this.reopen();
      if (this.closed) {
        return;
      }
      this.createConnection();
      this.setState('connecting');
      answer = await this.exchange(true, { restart_pc: true });
      if (answer === 'unknown_call') {
        // The server does not take the page for the one that had the call: it asks for a new one like any other.
        this.id = this.token = null;
        answer = await this.exchange(true, { restart_pc: true });
      }
    }
    if (typeof answer === 'string' || !answer) {
      if (answer === 'unknown_call') {
        throw new RealtimeMediaError('unknown_call', 'The server does not know the call it was just given.');
      }
      return;
    }

    const { pc, response, offered } = answer;
    this.id = response.pc_id;
    // A new call comes with a token; one the page returned to, or still has, keeps its own. A server that gives none takes
    // nobody back.
    const renewed = typeof response.resume_token === 'string' || this.token === null;
    this.token = response.resume_token ?? this.token;
    await pc.setRemoteDescription({ type: 'answer', sdp: response.sdp });
    if (pc !== this.pc || this.closed) {
      return;
    }
    this.leaving?.close();
    this.leaving = null;
    await this.restoreSettings();
    if (pc !== this.pc || this.closed) {
      return;
    }
    for (const [section, direction] of offered) {
      section.offered = direction;
    }
    this.readAnswer(first);
    for (const kind of this.asked.keys()) {
      this.request(kind);
    }
    if (this.startingOver) {
      this.startingOver = false;
      this.reconnection?.note(renewed ? 'restarted' : 'returned');
      if (renewed) {
        this.emit('restarted', { pcId: response.pc_id });
      }
    }
    await this.candidates.answered();
  }

  /** Makes an offer and gets the server's answer to it; null when the call moved on meanwhile. */
  private async exchange(
    gather: boolean,
    how: { restart_pc?: true },
  ): Promise<{ pc: RTCPeerConnection; response: WebRtcOfferResponse; offered: [Section, RTCRtpTransceiverDirection][] } | 'unknown_call' | null> {
    const pc = this.pc!;
    // The directions this offer states: what was changed after it needs another.
    const offered = Roles.flatMap((kind): [Section, RTCRtpTransceiverDirection][] => {
      const section = this.sections[kind];
      return section ? [[section, section.transceiver.direction]] : [];
    });
    const offer = await pc.createOffer();
    // The offer is changed before it is set, since a browser refuses a change afterwards.
    const sound = this.sections.screenAudio;
    await pc.setLocalDescription(sound && !sound.refused ? inStereo(offer, pc, sound.transceiver) : offer);
    if (gather) {
      await this.gathered(pc);
    }
    const sdp = pc.localDescription?.sdp;
    if (!sdp) {
      throw new RealtimeMediaError('unexpected_response', 'The browser produced no local description.');
    }
    this.candidates.offerRead();
    // Until the answer arrives nobody knows what the server took: if the reply is lost, the next negotiation offers again.
    for (const [section] of offered) {
      section.offered = null;
    }

    // A refused section is left out: a browser may give its place to a new one, and the offer then has no such `mid`.
    const sections: Record<string, WebRtcSectionKind> = {};
    for (const kind of Roles) {
      const section = this.sections[kind];
      const mid = section && !section.refused ? section.transceiver.mid : null;
      if (mid != null) {
        sections[mid] = SectionNames[kind];
      }
    }
    const request = { sdp, sections, type: 'offer' as const, pc_id: this.id, ...this.proof(), ...how };
    try {
      // The offer that makes the call may take its time; one for a call there is may vanish on a dead network.
      const response = this.id === null && !how.restart_pc
        ? await sendOffer(this.options, request)
        : await this.requests.run(gather, signal => sendOffer(this.options, request, signal), how.restart_pc ? this.requests.newCallLimit() : REQUEST_LIMIT_MS);
      return pc !== this.pc || this.closed ? null : { pc, response, offered };
    } catch (error) {
      if (this.closed && this.id !== null) {
        return null;
      }
      const reason = this.id && error instanceof RealtimeMediaError ? error.reason : null;
      if (how.restart_pc ? reason === 'resume_denied' : reason === 'unknown_call' || reason === 'connection_lost') {
        return 'unknown_call';
      }
      throw error;
    }
  }

  private proof(): { resume_token?: string } {
    return this.token === null ? {} : { resume_token: this.token };
  }

  private createConnection(): void {
    const configuration: RTCConfiguration = { iceServers: this.options.iceServers ?? [] };
    const pc = this.options.createPeerConnection?.(configuration) ?? new RTCPeerConnection(configuration);
    const previous = this.pc;
    const old = this.sections;
    // One that was never answered may not have all of them yet.
    if (previous?.remoteDescription) {
      this.keepSettings();
    }
    this.pc = pc;
    this.generation++;
    // A new call on the server asks anew; until it does, the page sends as it does by itself.
    this.control?.close();
    this.control = null;
    this.forgetRequests();
    this.sections = {};
    this.candidates.reset();
    // A new call on the server: what the lost one refused is asked again.
    this.noAudio = false;
    this.noVideo = false;

    pc.addEventListener('icecandidate', event => {
      if (pc === this.pc && !this.closed) {
        this.candidates.add(event.candidate);
      }
    });
    pc.addEventListener('connectionstatechange', () => this.onConnectionState(pc));

    // The same sections as before, or those of the options at the start. The audio section comes first.
    const receiveVideo = this.receiveVideo;
    const present: Record<MediaKind, boolean> = previous
      ? { audio: !!old.audio, video: !!old.video, screen: !!old.screen, screenAudio: !!old.screenAudio }
      : {
          audio: this.sends('audio') || this.receiveAudio,
          video: this.sends('video') || receiveVideo,
          screen: receiveVideo,
          screenAudio: receiveVideo,
        };
    for (const kind of Roles) {
      if (present[kind]) {
        this.addSection(kind);
      }
    }
    // A change made while the lost call was being replaced may need a section the old one did not have.
    for (const kind of Roles) {
      this.apply(kind);
    }

    if (previous && !this.leaving && previous.remoteDescription) {
      this.leaving = previous;
    } else {
      previous?.close();
    }
    this.updateRemote();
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

  private async sendCandidates(candidates: WebRtcCandidate[]): Promise<void> {
    if (!this.id || this.closed) {
      return;
    }
    try {
      const pcId = this.id;
      await this.requests.run(false, signal => sendCandidates(this.options, { pc_id: pcId, ...this.proof(), candidates }, signal));
    } catch (error) {
      if (!this.closed) {
        this.emitError(error);
      }
    }
  }

  private onConnectionState(pc: RTCPeerConnection): void {
    if (pc !== this.pc || this.closed) {
      return;
    }
    const state = pc.connectionState as RealtimeCallState;
    if (state === 'connected') {
      this.clearDisconnectedTimer();
      this.reconnection?.recovered();
    } else if (this.reconnection?.over) {
      return;
    } else if (state === 'disconnected' && this.reconnection) {
      this.clearDisconnectedTimer();
      this.disconnectedTimer = setTimeout(() => this.reconnection?.start(), this.reconnect!.disconnectedGraceMs);
    } else if (state === 'failed' && this.reconnection) {
      this.clearDisconnectedTimer();
      this.reconnection.start();
      return;
    }
    this.setState(state);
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

  private emitError(error: unknown): void {
    this.emit('error', error instanceof RealtimeMediaError ? error : new RealtimeMediaError('network', String(error)));
  }

  private emit<K extends keyof RealtimeCallEvents>(event: K, value: RealtimeCallEvents[K]): void {
    for (const handler of this.listeners.get(event) ?? []) {
      try {
        (handler as (value: RealtimeCallEvents[K]) => void)(value);
      } catch {
        // A listener's error must not break the call.
      }
    }
  }
}

const sends = (direction: RTCRtpTransceiverDirection | null): boolean => direction === 'sendrecv' || direction === 'sendonly';

/**
 * The offer with `stereo=1` (RFC 7587 section 6.1) in the section of the screen's sound, and in no other: a browser plays in
 * stereo what it receives only when its own description says so, and the server sends stereo only then. The section has its
 * `mid` here once it was offered before. A new one has none yet: the offer's new audio sections are then in the order their
 * transceivers were made.
 */
function inStereo(offer: RTCSessionDescriptionInit, pc: RTCPeerConnection, transceiver: RTCRtpTransceiver): RTCSessionDescriptionInit {
  const parts = (offer.sdp ?? '').split(/(?=^m=)/m);
  const midOf = (part: string): string | undefined => /^a=mid:([^\r\n]+)/m.exec(part)?.[1];
  let at: number;
  if (transceiver.mid !== null) {
    at = parts.findIndex(part => midOf(part) === transceiver.mid);
  } else {
    const transceivers = pc.getTransceivers();
    const taken = new Set(transceivers.map(other => other.mid));
    const unplaced = transceivers.filter(other => other.mid === null && other.currentDirection !== 'stopped' && other.receiver.track.kind === 'audio');
    const open = parts.flatMap((part, index) => part.startsWith('m=audio ') && !taken.has(midOf(part) ?? '')
      // A rejected section has port 0; so does one that is only in the bundle, which lives.
      && (!part.startsWith('m=audio 0 ') || /^a=bundle-only/m.test(part)) ? [index] : []);
    at = open[unplaced.indexOf(transceiver)] ?? -1;
  }
  const part = parts[at];
  const opus = part === undefined ? null : /^a=rtpmap:(\d+) opus\/[^\r\n]*/im.exec(part);
  if (part === undefined || !opus) {
    return offer;
  }
  const fmtp = new RegExp(`^a=fmtp:${opus[1]} ([^\r\n]*)`, 'm');
  const stated = fmtp.exec(part)?.[1];
  parts[at] = stated === undefined
    ? part.replace(opus[0], `${opus[0]}\r\na=fmtp:${opus[1]} stereo=1`)
    : part.replace(fmtp, `a=fmtp:${opus[1]} ${[...stated.split(';').filter(value => !value.trim().startsWith('stereo=')), 'stereo=1'].join(';')}`);
  return { type: offer.type, sdp: parts.join('') };
}

/** Whether a picture plays in a small window of its own, which is seen while the page is not. */
function inPictureInPicture(element: HTMLVideoElement): boolean {
  const own = globalThis as { documentPictureInPicture?: { window: Window | null } };
  return globalThis.document?.pictureInPictureElement === element
    || own.documentPictureInPicture?.window?.document.contains(element) === true
    || (element as { webkitPresentationMode?: string }).webkitPresentationMode === 'picture-in-picture';
}

function refusal(kind: MediaKind): RealtimeMediaError {
  return new RealtimeMediaError('media_not_supported', `The server does not accept ${kind === 'audio' ? 'audio' : 'video'} on this call.`);
}

/** The endpoint path the server maps by default. */
export const defaultEndpoint = signalingPath;
