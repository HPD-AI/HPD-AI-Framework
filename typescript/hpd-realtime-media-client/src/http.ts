// Hand-written runtime: the HTTP half of signaling. The generator copies this file unchanged.
import type { CallFailure } from './generated/models.js';
import { CallFailureValues } from './generated/models.js';

/** A `fetch`-compatible function. */
export type FetchLike = (input: string, init: RequestInit) => Promise<Response>;

/** Where and how to reach the signaling endpoint. */
export interface SignalingOptions {
  /** The endpoint URL that takes `POST` offers, `PATCH` candidates, and `DELETE` hang-ups. Defaults to `/offer`. */
  endpoint?: string;
  /** Headers for every request, such as authorization; a function is called per request. */
  headers?: Record<string, string> | (() => Record<string, string> | Promise<Record<string, string>>);
  /** The fetch implementation; defaults to the global `fetch`. */
  fetch?: FetchLike;
  /** Passed to `fetch` as `keepalive`, so the request outlives the page; the hang-up on close sets it. */
  keepalive?: boolean;
}

/**
 * Why a call failed on the client side, beyond the server's reasons. `dtmf_unavailable`: the call cannot send DTMF
 * now (closed, receive-only, or the browser negotiated no telephone-event). `media_denied`: a lost microphone or camera
 * is not opened again, because the permission to use it was taken away.
 */
export type RealtimeMediaClientReason = 'network' | 'unexpected_response' | 'media_unavailable' | 'dtmf_unavailable' | 'media_denied';

/**
 * A refused or failed signaling request. `reason` is the server's reason from its
 * `application/problem+json` body, or a client-side reason when there was none.
 */
export class RealtimeMediaError extends Error {
  readonly reason: CallFailure | RealtimeMediaClientReason;
  readonly status: number | undefined;
  readonly problem: unknown;
  /** The browser's own name for why a device or screen could not be opened, such as `NotReadableError`. */
  readonly browserError: string | undefined;

  constructor(reason: CallFailure | RealtimeMediaClientReason, message: string, status?: number, problem?: unknown, browserError?: string) {
    super(message);
    this.name = 'RealtimeMediaError';
    this.reason = reason;
    this.status = status;
    this.problem = problem;
    this.browserError = browserError;
  }
}

/** Turns a non-success response into a typed error. Pure, so the conformance fixtures can drive it. */
export function errorFromResponse(status: number, contentType: string | null, body: string): RealtimeMediaError {
  let problem: unknown = body;
  if (contentType?.toLowerCase().startsWith('application/problem+json') || contentType?.toLowerCase().startsWith('application/json')) {
    try {
      problem = body ? JSON.parse(body) : undefined;
    } catch {
      problem = body;
    }
  }

  const record = typeof problem === 'object' && problem !== null ? (problem as Record<string, unknown>) : undefined;
  const reason = typeof record?.['reason'] === 'string' && (CallFailureValues as readonly string[]).includes(record['reason'])
    ? (record['reason'] as CallFailure)
    : 'unexpected_response';
  const detail = typeof record?.['detail'] === 'string' ? record['detail'] : typeof record?.['title'] === 'string' ? record['title'] : undefined;
  return new RealtimeMediaError(reason, detail ?? `The signaling request failed with HTTP ${status}.`, status, problem);
}

/** Sends one signaling request; used by the generated operations. */
export async function sendSignaling<T>(
  options: SignalingOptions,
  defaultEndpoint: string,
  method: string,
  body: unknown,
  successStatus: number,
  signal?: AbortSignal,
): Promise<T> {
  const fetcher: FetchLike | undefined = options.fetch ?? (globalThis.fetch?.bind(globalThis) as FetchLike | undefined);
  if (!fetcher) {
    throw new RealtimeMediaError('network', 'No fetch implementation is available; pass options.fetch.');
  }

  const extra = typeof options.headers === 'function' ? await options.headers() : options.headers;
  let response: Response;
  try {
    const init: RequestInit = {
      method,
      headers: { 'Content-Type': 'application/json', Accept: 'application/json, application/problem+json', ...extra },
      body: JSON.stringify(body),
    };
    if (signal) {
      init.signal = signal;
    }
    if (options.keepalive) {
      init.keepalive = true;
    }
    response = await fetcher(options.endpoint ?? defaultEndpoint, init);
  } catch (error) {
    if (signal?.aborted) {
      throw error;
    }
    throw new RealtimeMediaError('network', `The signaling request could not be sent: ${String(error)}`);
  }

  const text = await response.text();
  if (response.status !== successStatus) {
    throw errorFromResponse(response.status, response.headers.get('content-type'), text);
  }

  if (!text) {
    return undefined as T;
  }

  try {
    return JSON.parse(text) as T;
  } catch {
    throw new RealtimeMediaError('unexpected_response', 'The signaling response was not JSON.', response.status, text);
  }
}
