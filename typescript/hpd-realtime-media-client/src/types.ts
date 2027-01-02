// Hand-written runtime: the public types of a call. The generator copies this file unchanged.
import type { RealtimeMediaError, SignalingOptions } from './http.js';

/** The call's state; the same names as the server's `CallState`. */
export type RealtimeCallState = 'new' | 'connecting' | 'connected' | 'disconnected' | 'failed' | 'closed';

/**
 * What a section carries: the voice (`audio`), the camera or avatar (`video`), the screen share (`screen`), or the sound of
 * what is shared (`screenAudio`).
 */
export type MediaKind = 'audio' | 'video' | 'screen' | 'screenAudio';

/**
 * What to send for a microphone or camera: `false` nothing; `true` the default device; constraints for
 * `getUserMedia`; or a stream of your own, whose first track of the kind is sent and never stopped by the call.
 */
export type MediaRequest = boolean | MediaTrackConstraints | MediaStream;

/** How to share the screen. */
export interface ScreenShareOptions {
  /**
   * `true` (default) asks for the sound of what is shared too; the user decides in the browser's dialog. A browser that
   * gives none, or a server that takes none, leaves the share with its picture alone.
   */
  audio?: boolean;
}

/** A picture that can be asked for: the server's camera or avatar, or its screen. */
export type VideoRequestSource = 'camera' | 'screen';

/**
 * What is wanted of a picture. One value is the whole wish: the newest one replaces the one before, and what it leaves out
 * is not limited. The sender gives the nearest it has.
 */
export interface VideoRequest {
  /** The widest picture wanted, a whole number from 16 to 8192. */
  maxWidth?: number;
  /** The highest picture wanted, a whole number from 16 to 8192. */
  maxHeight?: number;
  /** The most frames a second wanted, from 0.1 to 120. */
  maxFrameRate?: number;
  /** No picture for now. */
  paused?: boolean;
}

/** Whether media of a kind is there now: its stream, or `null` when it has ended. */
export interface MediaEvent {
  kind: MediaKind;
  stream: MediaStream | null;
}

/** What this page sends of one kind, as the `local` event reports it. */
export interface LocalMediaEvent extends MediaEvent {
  /**
   * The browser has muted the track: the system or a switch on the device took it away for a while, as during a phone
   * call. `false` again when it is back.
   */
  interrupted: boolean;
}

/** The server no longer had the call and a new one was made in its place, under `pcId`. */
export interface RestartedEvent {
  pcId: string;
}

/** `blocked`: the browser refused to play until the user clicks; call {@link RealtimeCall.startPlayback} from the click. */
export type PlaybackState = 'blocked' | 'playing';

/** The events of a call. */
export interface RealtimeCallEvents {
  state: RealtimeCallState;
  /**
   * The server's media of one kind started (`stream`) or ended (`null`). A picture the server ends is `null` until it
   * starts another.
   */
  track: MediaEvent;
  /**
   * What this page sends of one kind started, ended or was interrupted; for a self view, and for a camera unplugged or a
   * share stopped by the browser.
   */
  local: LocalMediaEvent;
  /** The server had ended the call meanwhile: what runs on it now is a new call, and its handler started anew. */
  restarted: RestartedEvent;
  playback: PlaybackState;
  error: RealtimeMediaError;
}

/** Handlers given to `connect`, so events raised during it are not missed. */
export type RealtimeCallHandlers = { [K in keyof RealtimeCallEvents]?: (value: RealtimeCallEvents[K]) => void };

/** When and how long to restart ICE after the connection drops. */
export interface ReconnectPolicy {
  /**
   * How long to go on trying after a drop before the call is `failed`. Default 120000 ms. Later the tries start anew when the browser
   * says that it is online, or the page wakes or is seen again.
   */
  limitMs?: number;
  /**
   * The wait before the first try. It is doubled for the second and the third; every later wait is ten times this.
   * Default 500 ms: tries after 0.5, 1, 2 and then every 5 s. Each wait is drawn at random from half to one and a half times
   * that, so that pages that lost the same server do not all come back at once.
   */
  delayMs?: number;
  /** How long `disconnected` may last before it counts as a drop. Default 2000 ms. */
  disconnectedGraceMs?: number;
}

/** One event of how the call's connection dropped and came back, in {@link RealtimeCallStats.reconnects}. */
export interface ReconnectEvent {
  /** When, as `Date.now()` gives it. */
  at: number;
  /**
   * `dropped`: the tries began. `answered`, `failed` (with `reason`) and `given_up` (for a newer one): how a try ended.
   * `returned`: the server still had the call, and it goes on over a new connection. `restarted`: the call was gone, and the server
   * answered a new one. `online`, `woke` and `seen`: what the browser said. `connected`:
   * the connection is back. `stopped`: the tries ended in vain.
   */
  what: 'dropped' | 'answered' | 'failed' | 'given_up' | 'returned' | 'restarted' | 'online' | 'woke' | 'seen' | 'connected' | 'stopped';
  /** Why a try failed. */
  reason?: string;
  /** How long a try took, in milliseconds. */
  tookMs?: number;
  /** Whether the browser said then that it has a network. */
  online: boolean;
  /** Whether the page was seen then. */
  visible: boolean;
}

/** Options for {@link RealtimeCall.connect}. */
export interface RealtimeCallOptions extends SignalingOptions {
  /** What to send as the voice. Default `true`. */
  microphone?: MediaRequest;
  /** What to send as the camera. Default `false`. */
  camera?: MediaRequest;
  /**
   * `true` (default) receives the server's voice. `false` offers no audio section unless there is a microphone, and
   * the elements play muted. {@link RealtimeCall.setReceiveAudio} changes it during the call.
   */
  receiveAudio?: boolean;
  /**
   * `true` receives the server's camera or avatar and its screen. Default `false`. {@link RealtimeCall.setReceiveVideo}
   * changes it during the call.
   */
  receiveVideo?: boolean;
  /**
   * Plays the server's voice and camera or avatar. With it the client makes no audio element, and a `playback`
   * element is not used.
   */
  videoElement?: HTMLVideoElement;
  /**
   * Plays the server's screen, muted. The screen's sound plays in an audio element of the client's own, so that a browser
   * that blocks sound does not block the picture too.
   */
  screenElement?: HTMLVideoElement;
  /** STUN and TURN servers for the browser side. */
  iceServers?: RTCIceServer[];
  /**
   * `true` (default) plays the remote voice through a hidden audio element (or `videoElement`); or pass your own audio
   * element; `false` means the client plays nothing, in no element. It says nothing of the element the screen's sound
   * plays in, which the client always makes, except with `false`.
   */
  playback?: boolean | HTMLAudioElement;
  /** Handlers subscribed before anything happens, so events raised during `connect` arrive. */
  on?: RealtimeCallHandlers;
  /** How long to gather candidates into the offer before sending it; later ones trickle. Default 1000 ms. */
  gatheringTimeoutMs?: number;
  /** Automatic ICE restart after a drop; `false` turns it off. */
  reconnect?: ReconnectPolicy | false;
  /** Creates the peer connection; for tests and non-browser runtimes. */
  createPeerConnection?: (configuration: RTCConfiguration) => RTCPeerConnection;
  /** Opens the microphone and camera; for tests and non-browser runtimes. */
  getUserMedia?: (constraints: MediaStreamConstraints) => Promise<MediaStream>;
  /** Opens a screen share; for tests and non-browser runtimes. */
  getDisplayMedia?: (options: DisplayMediaStreamOptions) => Promise<MediaStream>;
  /** Lists the devices, to see that one in use is gone; for tests and non-browser runtimes. */
  enumerateDevices?: () => Promise<MediaDeviceInfo[]>;
  /**
   * Says whether the microphone or camera may be used, without asking the user; read before a lost device is opened
   * again. For tests and non-browser runtimes.
   */
  queryPermission?: (descriptor: PermissionDescriptor) => Promise<PermissionStatus>;
  /** What raises `devicechange`. Default `navigator.mediaDevices`; for tests and non-browser runtimes. */
  deviceChanges?: EventTarget;
  /**
   * `true` (default) asks the server for no pictures while the page has been hidden for 5 s, and for what was wanted
   * before as soon as it is visible: only for pictures this client plays in `videoElement` or `screenElement`, and not
   * for one in picture-in-picture.
   */
  pauseWhenHidden?: boolean;
  /**
   * `true` (default) hangs up when the page goes away (`pagehide`: the tab closes, the page navigates or reloads), so
   * the server ends the call at once instead of when ICE consent lapses seconds later. The hang-up is sent with
   * `keepalive` and the connection closes without waiting for the reply. `false` leaves the page lifecycle to you.
   */
  closeOnPageHide?: boolean;
}

/** One sound, both directions: the voice or the screen's sound. Counters are totals for the call and never go back. */
export interface RealtimeAudioStats {
  receivedPackets: number;
  lostPackets: number;
  /** Packets that arrived too late or too early to be played. */
  droppedPackets: number;
  sentPackets: number;
  /** Seconds, of what is received now. */
  jitter?: number;
  /** The MIME type in use. */
  codec?: string;
}

/** Video received. Counters are totals for the call and never go back. */
export interface RealtimeVideoInboundStats {
  /** Frames decoded. */
  frames: number;
  droppedFrames: number;
  keyFrames: number;
  freezes: number;
  /** Seconds. */
  totalFreezesDuration: number;
  width?: number;
  height?: number;
  frameRate?: number;
  /** Bits per second between the browser's last two samples read by `stats()`. */
  bitrate?: number;
  codec?: string;
}

/** The camera or screen as captured, before encoding. */
export interface RealtimeVideoSourceStats {
  /** Frames captured. */
  frames: number;
  width?: number;
  height?: number;
  frameRate?: number;
}

/** One encoding sent; one until simulcast. */
export interface RealtimeVideoEncodingStats {
  rid?: string;
  ssrc?: number;
  /** Whether it is being sent now. */
  active: boolean;
  codec?: string;
  scalabilityMode?: string;
  /** Frames encoded. */
  frames: number;
  keyFrames: number;
  width?: number;
  height?: number;
  /** Bits per second between the browser's last two samples read by `stats()`. */
  bitrate?: number;
  /** What limits its quality now: `none`, `cpu`, `bandwidth`, or `other`. */
  limitation?: string;
}

/** Video of one role, both directions. */
export interface RealtimeVideoStats {
  inbound: RealtimeVideoInboundStats;
  outbound: {
    source: RealtimeVideoSourceStats;
    encodings: RealtimeVideoEncodingStats[];
  };
}

/** Call quality from the browser's `getStats()`, by section. */
export interface RealtimeCallStats {
  /** Seconds. */
  roundTripTime?: number;
  audio: RealtimeAudioStats;
  video: RealtimeVideoStats;
  screen: RealtimeVideoStats;
  screenAudio: RealtimeAudioStats;
  /** How the connection dropped and came back, the latest last; the last 60 events. Nothing in it is an address or secret. */
  reconnects: ReconnectEvent[];
}
