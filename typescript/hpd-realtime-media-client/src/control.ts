// Hand-written runtime: the control channel of a call with video, how a request is applied to what the page sends, and
// what the server says of the pictures it sends.
// The generator copies this file unchanged.
import { sourceSize } from './browser.js';
import type { PictureSize } from './browser.js';
import type { VideoRequest, VideoRequestSource } from './types.js';

/** The channel both sides open, agreed in advance. */
export const CONTROL_LABEL = 'hpd';
export const CONTROL_ID = 100;
/** A larger message is ignored. */
export const MAX_MESSAGE_BYTES = 1024;
/** More messages than this within a second close the channel. */
export const MAX_MESSAGES_PER_SECOND = 20;
// Between two sends, which keeps this side far under the server's limit however often the page changes its mind.
const SEND_SPACING_MS = 150;

const Sources: readonly VideoRequestSource[] = ['camera', 'screen'];

const isSize = (value: unknown): value is number => Number.isInteger(value) && (value as number) >= 16 && (value as number) <= 8192;
const isRate = (value: unknown): value is number => typeof value === 'number' && value >= 0.1 && value <= 120;

/** Throws a `RangeError` for a request the server would not read, and returns a copy of one it would. */
export function checkRequest(request: VideoRequest): VideoRequest {
  const { maxWidth, maxHeight, maxFrameRate, paused } = request;
  for (const size of [maxWidth, maxHeight]) {
    if (size !== undefined && !isSize(size)) {
      throw new RangeError('maxWidth and maxHeight are whole numbers from 16 to 8192.');
    }
  }
  if (maxFrameRate !== undefined && !isRate(maxFrameRate)) {
    throw new RangeError('maxFrameRate is from 0.1 to 120.');
  }
  return { maxWidth, maxHeight, maxFrameRate, paused: paused === true };
}

/** What the server says of a picture it sends: it ended, or one began again; a higher number is newer. */
export interface PictureMessage {
  source: VideoRequestSource;
  number: number;
  ended: boolean;
}

// The object a message holds and the source it names, or null when it is too large or neither.
function parseMessage(data: unknown): { source: VideoRequestSource; message: Record<string, unknown> } | null {
  // A character takes at least a byte, so the first test spares encoding what is far too large.
  if (typeof data !== 'string' || data.length > MAX_MESSAGE_BYTES || new TextEncoder().encode(data).length > MAX_MESSAGE_BYTES) {
    return null;
  }
  let message: Record<string, unknown>;
  try {
    message = JSON.parse(data) as Record<string, unknown>;
  } catch {
    return null;
  }
  const source = Sources.find(known => known === message?.source);
  return source ? { source, message } : null;
}

/** A message read: null when it is not a video request for a source. A value out of bounds counts as not set. */
export function parseRequest(data: unknown): { source: VideoRequestSource; request: VideoRequest } | null {
  const read = parseMessage(data);
  if (read?.message.type !== 'video-request') {
    return null;
  }
  const { source, message } = read;
  return {
    source,
    request: {
      maxWidth: isSize(message.maxWidth) ? message.maxWidth : undefined,
      maxHeight: isSize(message.maxHeight) ? message.maxHeight : undefined,
      maxFrameRate: isRate(message.maxFrameRate) ? message.maxFrameRate : undefined,
      paused: message.paused === true,
    },
  };
}

/** A message read: null when it says nothing whole about a picture of the server's. */
export function parsePicture(data: unknown): PictureMessage | null {
  const read = parseMessage(data);
  if (read?.message.type !== 'video-picture') {
    return null;
  }
  const { number, ended } = read.message;
  return Number.isSafeInteger(number) && (number as number) > 0 && typeof ended === 'boolean'
    ? { source: read.source, number: number as number, ended }
    : null;
}

/** The data channel `hpd` of one connection. Both sides open it, so nobody asks or accepts. */
export class ControlChannel {
  private readonly channel: RTCDataChannel;
  private readonly unsent = new Set<VideoRequestSource>();
  private readonly arrivals: number[] = [];
  private spacing: ReturnType<typeof setTimeout> | null = null;
  private closed = false;

  /**
   * @param wishes What the page wants of the server's pictures; read when a message is sent, so the newest goes.
   * @param asked Called with what the server asks of the page's picture.
   * @param pictured Called when the server says that one of its pictures ended or began again.
   * @param lost Called when the channel closes while the call goes on: what was asked and said over it ends.
   */
  constructor(
    pc: RTCPeerConnection,
    private readonly wishes: ReadonlyMap<VideoRequestSource, VideoRequest>,
    asked: (source: VideoRequestSource, request: VideoRequest) => void,
    pictured: (message: PictureMessage) => void,
    lost: () => void,
  ) {
    this.channel = pc.createDataChannel(CONTROL_LABEL, { negotiated: true, id: CONTROL_ID });
    this.channel.addEventListener('open', () => {
      for (const source of this.wishes.keys()) {
        this.unsent.add(source);
      }
      this.flush();
    });
    this.channel.addEventListener('message', event => {
      if (this.closed || !this.takeArrival()) {
        return;
      }
      const data = (event as MessageEvent).data;
      const message = parseRequest(data);
      if (message) {
        asked(message.source, message.request);
        return;
      }
      const picture = parsePicture(data);
      if (picture) {
        pictured(picture);
      }
    });
    this.channel.addEventListener('close', () => {
      if (!this.closed) {
        this.close();
        lost();
      }
    });
  }

  /** Sends what the page wants of a source now, at once or as soon as the spacing allows. */
  send(source: VideoRequestSource): void {
    this.unsent.add(source);
    this.flush();
  }

  /** Stops sending and reading, without telling anybody: the connection is closing. */
  close(): void {
    this.closed = true;
    if (this.spacing) {
      clearTimeout(this.spacing);
      this.spacing = null;
    }
  }

  private flush(): void {
    if (this.closed || this.spacing || this.channel.readyState !== 'open' || this.unsent.size === 0) {
      return;
    }
    for (const source of this.unsent) {
      this.channel.send(JSON.stringify({ type: 'video-request', source, ...this.wishes.get(source) }));
    }
    this.unsent.clear();
    this.spacing = setTimeout(() => {
      this.spacing = null;
      this.flush();
    }, SEND_SPACING_MS);
  }

  // False for the message that is one too many within a second, which closes the channel.
  private takeArrival(): boolean {
    const now = performance.now();
    if (this.arrivals.length === MAX_MESSAGES_PER_SECOND) {
      if (now - this.arrivals[0]! < 1000) {
        this.channel.close();
        return false;
      }
      this.arrivals.shift();
    }
    this.arrivals.push(now);
    return true;
  }
}

// How much a source is scaled down to fit a request: 1 when it fits.
function scaleFor(request: VideoRequest, size: PictureSize | null): number {
  if (!size) {
    return 1;
  }
  const scale = Math.max(1, size.width / (request.maxWidth ?? Infinity), size.height / (request.maxHeight ?? Infinity));
  // A hair under, so that a division that rounds up does not lose two columns of the size asked for.
  return scale > 1 ? scale * (1 - 1e-9) : 1;
}

/**
 * Puts a request into a sender's parameters. One call at a time for each sender. The size is read before the parameters,
 * since `setParameters` takes only those read last.
 */
export async function applyRequest(sender: RTCRtpSender, request: VideoRequest): Promise<void> {
  const limited = request.maxWidth !== undefined || request.maxHeight !== undefined;
  const size = limited && sender.track ? await sourceSize(sender) : null;
  const parameters = sender.getParameters();
  const encoding = parameters.encodings?.[0];
  if (!encoding) {
    return;
  }
  const active = request.paused !== true;
  // While the size is unknown, what was applied before stays.
  const scale = !limited ? 1 : size ? scaleFor(request, size) : encoding.scaleResolutionDownBy ?? 1;
  if ((encoding.active ?? true) === active && (encoding.scaleResolutionDownBy ?? 1) === scale
    && encoding.maxFramerate === request.maxFrameRate) {
    return;
  }
  encoding.active = active;
  encoding.scaleResolutionDownBy = scale;
  if (request.maxFrameRate === undefined) {
    delete encoding.maxFramerate;
  } else {
    encoding.maxFramerate = request.maxFrameRate;
  }
  await sender.setParameters(parameters);
}
