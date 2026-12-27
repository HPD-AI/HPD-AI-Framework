// Hand-written runtime: what the page sends, and how it is captured. The generator copies this file unchanged.
import { RealtimeMediaError } from './http.js';
import type { MediaKind, MediaRequest, RealtimeCallOptions } from './types.js';

/** What the page wants to send in one role, and the track that carries it now. */
export class LocalSource {
  /** The page asked for it and has not turned it off; a camera that ended stays wanted, a screen does not. */
  wanted = false;
  /** What was last asked for, to open the same thing again. */
  last: Exclude<MediaRequest, false> = true;
  /** The device last opened, preferred when it is opened again. */
  deviceId: string | undefined;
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

  constructor(readonly kind: MediaKind) {}
}

/** A track just captured, not yet adopted. */
export interface Captured {
  track: MediaStreamTrack;
  owned: boolean;
}

export function isStream(value: unknown): value is MediaStream {
  return typeof MediaStream !== 'undefined' && value instanceof MediaStream;
}

export function stopCaptured(captured: Captured): void {
  if (captured.owned) {
    captured.track.stop();
  }
}

/** The first live track of the kind in a stream the page passed. */
export function trackOf(stream: MediaStream, kind: MediaKind, owned: boolean): Captured {
  const track = (kind === 'audio' ? stream.getAudioTracks() : stream.getVideoTracks())[0];
  if (!track || track.readyState === 'ended') {
    throw new RealtimeMediaError('media_unavailable', `The stream has no live ${kind === 'audio' ? 'audio' : 'video'} track.`);
  }
  return { track, owned };
}

/** The constraints to open a source with: what was asked, on the device used last unless it names one. */
export function constraintsFor(source: LocalSource, request: true | MediaTrackConstraints): true | MediaTrackConstraints {
  if (!source.deviceId || (request !== true && request.deviceId !== undefined)) {
    return request;
  }
  // `ideal`, not `exact`: a camera that was unplugged must not stop another from opening.
  return { ...(request === true ? {} : request), deviceId: { ideal: source.deviceId } };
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
    throw new RealtimeMediaError('media_unavailable', `The ${what} could not be opened: ${String(error)}`);
  }
}

/** Captures one source. Nothing is awaited before the browser's capture call: `getDisplayMedia` needs the click. */
export async function capture(options: RealtimeCallOptions, source: LocalSource, request: Exclude<MediaRequest, false>): Promise<Captured> {
  if (source.kind === 'screen') {
    const getDisplayMedia = options.getDisplayMedia ?? globalThis.navigator?.mediaDevices?.getDisplayMedia?.bind(globalThis.navigator.mediaDevices);
    if (!getDisplayMedia) {
      throw new RealtimeMediaError('media_unavailable', 'No screen capture API is available; pass options.getDisplayMedia.');
    }
    let stream: MediaStream;
    try {
      stream = await getDisplayMedia({ video: true });
    } catch (error) {
      throw new RealtimeMediaError('media_unavailable', `The screen could not be shared: ${String(error)}`);
    }
    const captured = trackOf(stream, 'screen', true);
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
