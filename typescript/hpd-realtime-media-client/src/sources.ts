// Hand-written runtime: what the page sends, and how it is captured. The generator copies this file unchanged.
import { RealtimeMediaError } from './http.js';
import type { MediaKind, MediaRequest, RealtimeCallOptions } from './types.js';

/** Whether a section of this kind carries sound, and not a picture. */
export const isSound = (kind: MediaKind): boolean => kind === 'audio' || kind === 'screenAudio';

/** What the page wants to send in one role, and the track that carries it now. */
export class LocalSource {
  /** The page asked for it and has not turned it off; a camera that ended stays wanted, a screen does not. */
  wanted = false;
  /** What was last asked for, to open the same thing again. */
  last: Exclude<MediaRequest, false> = true;
  /** The device last opened, tried first when it is lost. */
  deviceId: string | undefined;
  /** The device the page's own last choice opened, which `true` opens: not one that only stood in for a lost one. */
  chosen: string | undefined;
  track: MediaStreamTrack | null = null;
  /** The self view. */
  stream: MediaStream | null = null;
  /** Whether this call opened the track, and so stops it. */
  owned = false;
  /** Raised by everything that changes what is wanted, so a slow capture knows it was overtaken. */
  generation = 0;
  opening = false;
  /** The newest operation and the generation it took, which an overtaken one waits for. */
  latest: Promise<void> = Promise.resolve();
  latestGeneration = 0;

  // A device of the call's own that ended while it was wanted, and what is known about getting it back.
  lost = false;
  /** Set while the source is `recovering`: its section keeps its direction, so a device back in time needs no offer. */
  recovering: ReturnType<typeof setTimeout> | null = null;
  /** The generation a try to open it again runs for. */
  attempt: number | null = null;
  /** Something changed while a try ran, so another follows one that fails. */
  again = false;
  /** `denied`: the browser said the permission is gone; `refused`: opening was refused. */
  denied: 'denied' | 'refused' | null = null;
  failure: RealtimeMediaError | null = null;
  reported = false;
  /** Stops watching the permission. */
  unwatch: (() => void) | null = null;
  /** When it was last got back, and how many times in a row that track ended at once. */
  regainedAt = -Infinity;
  shortLived = 0;

  constructor(readonly kind: MediaKind) {}
}

/** A track just captured, not yet adopted. */
export interface Captured {
  track: MediaStreamTrack;
  owned: boolean;
  /** The sound captured with a screen's picture. */
  sound?: Captured;
}

export function isStream(value: unknown): value is MediaStream {
  return typeof MediaStream !== 'undefined' && value instanceof MediaStream;
}

export function stopCaptured(captured: Captured): void {
  if (captured.owned) {
    captured.track.stop();
  }
  if (captured.sound) {
    stopCaptured(captured.sound);
  }
}

/** The first live track of the kind in a stream the page passed. */
export function trackOf(stream: MediaStream, kind: MediaKind, owned: boolean): Captured {
  const track = (isSound(kind) ? stream.getAudioTracks() : stream.getVideoTracks())[0];
  if (!track || track.readyState === 'ended') {
    throw new RealtimeMediaError('media_unavailable', `The stream has no live ${isSound(kind) ? 'audio' : 'video'} track.`);
  }
  return { track, owned };
}

/** A microphone or camera the call opened, so it may open one again: never a screen, never a stream of the page's. */
export function recoverable(source: LocalSource): boolean {
  return (source.kind === 'audio' || source.kind === 'video') && source.owned && !isStream(source.last);
}

/** The constraints to open a source with: what was asked, on the device the page had unless it names one. */
export function constraintsFor(source: LocalSource, request: true | MediaTrackConstraints): true | MediaTrackConstraints {
  if (!source.chosen || (request !== true && request.deviceId !== undefined)) {
    return request;
  }
  // `ideal`, not `exact`: a camera that was unplugged must not stop another from opening.
  return { ...(request === true ? {} : request), deviceId: { ideal: source.chosen } };
}

const nameOf = (error: unknown): string | undefined => (error as { name?: string } | null)?.name;

/** Whether the browser refused to open a device because it may not. */
export function isRefusal(error: unknown): boolean {
  const name = (error as RealtimeMediaError | null)?.browserError;
  return name === 'NotAllowedError' || name === 'SecurityError';
}

/**
 * Opens a lost or interrupted device: the one used last, then any other. A page that named one device exactly gets that
 * one or nothing.
 */
export async function captureAgain(options: RealtimeCallOptions, source: LocalSource): Promise<Captured> {
  const last = source.last as true | MediaTrackConstraints;
  const named = last === true ? undefined : last.deviceId;
  const open = async (constraints: true | MediaTrackConstraints): Promise<Captured> => {
    const stream = await openDevices(options, source.kind === 'audio' ? { audio: constraints } : { video: constraints });
    return trackOf(stream, source.kind, true);
  };
  if (typeof named === 'object' && !Array.isArray(named) && named.exact !== undefined) {
    return open(last);
  }
  const any: MediaTrackConstraints = last === true ? {} : { ...last };
  delete any.deviceId;
  if (source.deviceId) {
    try {
      return await open({ ...any, deviceId: { ideal: source.deviceId } });
    } catch (error) {
      if (isRefusal(error)) {
        throw error;
      }
    }
  }
  return open(Object.keys(any).length > 0 ? any : true);
}

/** The devices there are, or null when nobody can say. */
export async function listDevices(options: RealtimeCallOptions): Promise<MediaDeviceInfo[] | null> {
  const list = options.enumerateDevices ?? globalThis.navigator?.mediaDevices?.enumerateDevices?.bind(globalThis.navigator.mediaDevices);
  try {
    return list ? await list() : null;
  } catch {
    return null;
  }
}

/** Whether the list shows that the device of this track is gone. A list that hides its ids shows nothing. */
export function isGone(devices: MediaDeviceInfo[], kind: MediaKind, track: MediaStreamTrack): boolean {
  const id = track.getSettings?.().deviceId;
  const wanted = kind === 'audio' ? 'audioinput' : 'videoinput';
  return !!id && devices.filter(device => device.kind === wanted).every(device => !!device.deviceId && device.deviceId !== id);
}

/** Reads the permission without asking the user; null when the browser cannot say. */
export async function readPermission(options: RealtimeCallOptions, kind: MediaKind): Promise<PermissionStatus | null> {
  const query = options.queryPermission ?? globalThis.navigator?.permissions?.query?.bind(globalThis.navigator.permissions);
  try {
    return query ? await query({ name: (kind === 'audio' ? 'microphone' : 'camera') as PermissionName }) : null;
  } catch {
    // Not every browser knows the names.
    return null;
  }
}

/** Calls `getUserMedia`, synchronously up to the browser's own wait, so a click's activation still counts. */
export async function openDevices(options: RealtimeCallOptions, constraints: MediaStreamConstraints): Promise<MediaStream> {
  const getUserMedia = options.getUserMedia ?? globalThis.navigator?.mediaDevices?.getUserMedia?.bind(globalThis.navigator.mediaDevices);
  const what = [constraints.audio ? 'microphone' : null, constraints.video ? 'camera' : null].filter(Boolean).join(' and ');
  if (!getUserMedia) {
    throw new RealtimeMediaError('media_unavailable', `No capture API is available for the ${what}; pass a stream or options.getUserMedia.`);
  }
  try {
    return await getUserMedia(constraints);
  } catch (error) {
    throw new RealtimeMediaError('media_unavailable', `The ${what} could not be opened: ${String(error)}`, undefined, undefined, nameOf(error));
  }
}

/**
 * What is asked of the sound of a shared screen. Every setting is stated: left to itself, a browser takes the sound for a
 * voice, and processes it and makes it mono. The call's own sound is kept out of what is shared where the browser can do
 * that (`restrictOwnAudio`); where it cannot, echo cancellation is on, which sounds worse and still sends nobody their own voice.
 */
function sharedSound(): MediaTrackConstraints {
  const supported = globalThis.navigator?.mediaDevices?.getSupportedConstraints?.() as { restrictOwnAudio?: boolean } | undefined;
  const restricts = supported?.restrictOwnAudio === true;
  const constraints = {
    echoCancellation: !restricts,
    noiseSuppression: false,
    autoGainControl: false,
    channelCount: 2,
    ...(restricts && { restrictOwnAudio: true }),
  };
  return constraints;
}

/** A shared screen's picture, and its sound when the stream has one that is live. */
function shareOf(stream: MediaStream, owned: boolean): Captured {
  const picture = trackOf(stream, 'screen', owned);
  const sound = stream.getAudioTracks().find(track => track.readyState !== 'ended');
  return sound ? { ...picture, sound: { track: sound, owned } } : picture;
}

/**
 * Captures one source; a screen with its sound, where `sound` asks for it. Nothing is awaited before the browser's capture
 * call: `getDisplayMedia` needs the click.
 */
export async function capture(
  options: RealtimeCallOptions, source: LocalSource, request: Exclude<MediaRequest, false>, sound: boolean,
): Promise<Captured> {
  if (source.kind === 'screen') {
    if (isStream(request)) {
      return shareOf(request, false);
    }
    const getDisplayMedia = options.getDisplayMedia ?? globalThis.navigator?.mediaDevices?.getDisplayMedia?.bind(globalThis.navigator.mediaDevices);
    if (!getDisplayMedia) {
      throw new RealtimeMediaError('media_unavailable', 'No screen capture API is available; pass options.getDisplayMedia.');
    }
    let stream: MediaStream;
    try {
      stream = await getDisplayMedia({ video: true, audio: sound ? sharedSound() : false });
    } catch (error) {
      throw new RealtimeMediaError('media_unavailable', `The screen could not be shared: ${String(error)}`, undefined, undefined, nameOf(error));
    }
    // A function of the page's may give sound that was not asked for.
    if (!sound) {
      stream.getAudioTracks().forEach(track => track.stop());
    }
    const captured = shareOf(stream, true);
    // Text stays readable: the encoder gives up frame rate before size.
    captured.track.contentHint = 'detail';
    return captured;
  }

  if (isStream(request)) {
    return trackOf(request, source.kind, false);
  }

  const constraints = constraintsFor(source, request);
  const stream = await openDevices(options, source.kind === 'audio' ? { audio: constraints } : { video: constraints });
  return trackOf(stream, source.kind, true);
}
