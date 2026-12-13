import type {
  ClientToolDefinition,
  ClientToolHarnessDefinition,
} from './generated/models.js';

export interface ClientOptions {
  fetch?: typeof globalThis.fetch;
  headers?: Record<string, string>;
  maxRetries?: number;
  /**
   * How many times a stream resumes after the server ends it with a `fell-behind` or retryable `error` event.
   * Defaults to 5; zero disables resuming and forwards those events like any other.
   */
  sseMaxReconnects?: number;
  timeoutMs?: number;
  abortSignal?: AbortSignal;
}

export interface RequestOptions {
  signal?: AbortSignal;
  timeoutMs?: number;
  headers?: Record<string, string>;
}

/**
 * The id of the last applied committed SSE event, which observation resumes after. It is the observed thread's
 * journal sequence number while only that thread has a position, otherwise an opaque token holding a position per
 * thread. Store and send `value` back verbatim.
 */
export interface HpdSseAppliedCursor {
  value: string;
}

export interface HpdSseMessage {
  event: string;
  id?: string;
  data: unknown;
}

export class HpdApiError extends Error {
  public constructor(
    public readonly status: number,
    public readonly code: string,
    message: string,
    public readonly problem?: unknown,
  ) {
    super(message);
    this.name = 'HpdApiError';
  }
}

function isCursorPayload(value: unknown): value is { cursor: string } {
  return typeof value === 'object' && value !== null
    && typeof (value as { cursor?: unknown }).cursor === 'string';
}

function readStreamError(value: unknown): { code?: string; message: string } {
  const record = typeof value === 'object' && value !== null ? value as Record<string, unknown> : {};
  const code = typeof record.code === 'string' ? record.code : undefined;
  const message = typeof record.message === 'string' && record.message
    ? record.message : `The event stream failed (${code ?? 'unknown'}).`;
  return { code, message };
}

export class HpdStreamError extends Error {
  /** The server's error code, such as `CursorBeyondHead`, when the stream ended with an `error` event. */
  public readonly code?: string;

  public constructor(message?: string, options?: ErrorOptions & { code?: string }) {
    super(message, options);
    this.code = options?.code;
  }
}

/**
 * Validates and advances committed SSE cursors. Committed events are compared per origin thread, read from the
 * delivery's `route.origin`; an event at or before its thread's applied position is a duplicate.
 */
export class HpdSseState {
  private readonly positions = new Map<string, number>();
  private observedThreadPosition: number | undefined;
  private applied: HpdSseAppliedCursor;

  public constructor(cursor: Readonly<HpdSseAppliedCursor> = { value: '0' }) {
    const value: unknown = cursor?.value;
    if (typeof value !== 'string') throw new HpdStreamError('invalid SSE cursor');
    const sequence = readCursorSequence(value);
    if (sequence !== undefined) {
      this.observedThreadPosition = sequence;
    } else {
      const positions = decodeThreadPositions(value);
      if (positions === undefined) throw new HpdStreamError(`invalid SSE cursor ${value}`);
      for (const [thread, position] of positions) this.positions.set(thread, position);
    }
    this.applied = { value };
  }

  /** The last applied committed cursor. */
  public get cursor(): HpdSseAppliedCursor {
    return { value: this.applied.value };
  }

  public apply(message: HpdSseMessage, sequence?: number): 'live' | 'duplicate' | 'committed' {
    const id = message.id;
    if (!id) return 'live';
    const origin = readOrigin(message.data);
    let position: number;
    let positions: Map<string, number> | undefined;
    if (/^\d+$/.test(id)) {
      const plain = readCursorSequence(id);
      if (plain === undefined || plain === 0) throw new HpdStreamError(`invalid event cursor ${id}`);
      position = plain;
    } else {
      positions = decodeThreadPositions(id);
      if (positions === undefined) throw new HpdStreamError(`invalid event cursor ${id}`);
      const own = positions.get(origin);
      if (own === undefined) throw new HpdStreamError(`event cursor ${id} did not match the event's thread`);
      position = own;
    }
    if (sequence !== undefined && sequence !== position) {
      throw new HpdStreamError(`event sequence ${sequence} did not match cursor ${id}`);
    }
    // A plain number is the observed thread's position, so it is this event's thread.
    const applied = this.positions.get(origin)
      ?? (positions === undefined ? this.observedThreadPosition ?? 0 : 0);
    if (position <= applied) return 'duplicate';
    this.observedThreadPosition = undefined;
    if (positions === undefined) {
      this.positions.set(origin, position);
    } else {
      this.positions.clear();
      for (const [thread, value] of positions) this.positions.set(thread, value);
    }
    this.applied = { value: id };
    return 'committed';
  }
}

function threadPositionKey(sessionId: string, threadId: string): string {
  return JSON.stringify([sessionId, threadId]);
}

function readCursorSequence(value: string): number | undefined {
  if (!/^\d+$/.test(value)) return undefined;
  const sequence = Number(value);
  return Number.isSafeInteger(sequence) ? sequence : undefined;
}

function readOrigin(data: unknown): string {
  const route = typeof data === 'object' && data !== null ? (data as Record<string, unknown>).route : undefined;
  const origin = typeof route === 'object' && route !== null ? (route as Record<string, unknown>).origin : undefined;
  if (typeof origin === 'object' && origin !== null) {
    const { sessionId, threadId } = origin as Record<string, unknown>;
    if (typeof sessionId === 'string' && typeof threadId === 'string') return threadPositionKey(sessionId, threadId);
  }
  return threadPositionKey('', '');
}

/** Reads a cursor token: the unpadded base64url of a JSON array of `[sessionId, threadId, sequence]`. */
function decodeThreadPositions(value: string): Map<string, number> | undefined {
  if (!/^[A-Za-z0-9_-]+$/.test(value) || value.length % 4 === 1) return undefined;
  let entries: unknown;
  try {
    const base64 = value.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(value.length / 4) * 4, '=');
    const bytes = Uint8Array.from(atob(base64), character => character.charCodeAt(0));
    entries = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
  } catch {
    return undefined;
  }
  if (!Array.isArray(entries)) return undefined;
  const positions = new Map<string, number>();
  for (const entry of entries as unknown[]) {
    if (!Array.isArray(entry) || entry.length !== 3) return undefined;
    const [sessionId, threadId, sequence] = entry as unknown[];
    if (typeof sessionId !== 'string' || typeof threadId !== 'string'
      || typeof sequence !== 'number' || !Number.isSafeInteger(sequence) || sequence <= 0) return undefined;
    const key = threadPositionKey(sessionId, threadId);
    if (positions.has(key)) return undefined;
    positions.set(key, sequence);
  }
  return positions;
}

export interface ClientToolInvocation {
  requestId: string;
  toolName: string;
  callId: string;
  arguments: Record<string, unknown>;
}

export interface ClientToolResult {
  outcome: 'Completed' | 'AcceptedBackground' | 'Rejected' | 'Failed';
  content?: Array<Record<string, unknown>>;
  errorMessage?: string;
  clientOperationId?: string;
  operationKind?: number;
  operationCapabilities?: number;
  augmentation?: unknown;
}

export type ClientToolHandlerResult =
  | string
  | unknown
  | ClientToolResult;

export type ClientToolHandler = (invocation: ClientToolInvocation) =>
  ClientToolHandlerResult | Promise<ClientToolHandlerResult>;

export type PortableClientToolDefinition = ClientToolDefinition;

export type PortableClientToolHarness = ClientToolHarnessDefinition;

export class ClientToolRegistry {
  private readonly handlers = new Map<string, ClientToolHandler>();
  private readonly harnesses = new Map<string, PortableClientToolHarness>();
  private fallback?: ClientToolHandler;

  public register(name: string, handler: ClientToolHandler): this {
    this.handlers.set(normalizeClientToolName(name), handler);
    return this;
  }

  public registerFallback(handler: ClientToolHandler): this {
    this.fallback = handler;
    return this;
  }

  public registerHarness(
    harness: PortableClientToolHarness,
    handler?: ClientToolHandler,
  ): this {
    this.harnesses.set(harness.name, harness);
    if (handler) {
      for (const tool of harness.tools) this.register(tool.name, handler);
    }
    return this;
  }

  public get clientToolHarnesses(): PortableClientToolHarness[] {
    return [...this.harnesses.values()];
  }

  public canHandle(name: string): boolean {
    return this.handlers.has(normalizeClientToolName(name)) || this.fallback !== undefined;
  }

  public get capabilities(): string[] {
    return [...this.handlers.keys()].sort().map(name => `client-tool:${name}`);
  }

  public async invoke(invocation: ClientToolInvocation): Promise<ClientToolResult> {
    const handler = this.handlers.get(normalizeClientToolName(invocation.toolName)) ?? this.fallback;
    if (!handler) return { outcome: 'Failed', errorMessage: `Unknown client tool: ${invocation.toolName}` };
    try {
      const result = await handler(invocation);
      if (typeof result === 'string') return clientToolText(result);
      if (isClientToolResult(result)) return result;
      if (Array.isArray(result)) return { outcome: 'Completed', content: result as Array<Record<string, unknown>> };
      return clientToolJson(result);
    } catch (error) {
      return {
        outcome: 'Failed',
        errorMessage: error instanceof Error ? error.message : String(error || 'Client tool failed.'),
      };
    }
  }
}

export function normalizeClientToolName(value: string): string {
  const trimmed = value.trim();
  const index = trimmed.lastIndexOf('.');
  return index >= 0 && index < trimmed.length - 1 ? trimmed.slice(index + 1) : trimmed;
}

export function clientToolText(text: string): ClientToolResult {
  return { outcome: 'Completed', content: [{ type: 'text', text }] };
}

export function clientToolJson(value: unknown): ClientToolResult {
  return { outcome: 'Completed', content: [{ type: 'json', value }] };
}

export function createCollapsedToolHarness(
  name: string,
  description: string,
  tools: PortableClientToolDefinition[],
  options: Omit<PortableClientToolHarness, 'name' | 'description' | 'tools' | 'startCollapsed'> = {},
): PortableClientToolHarness {
  return { name, description, tools, ...options, startCollapsed: true };
}

export function createExpandedToolHarness(
  name: string,
  description: string,
  tools: PortableClientToolDefinition[],
  options: Omit<PortableClientToolHarness, 'name' | 'description' | 'tools' | 'startCollapsed'> = {},
): PortableClientToolHarness {
  return { name, description, tools, ...options, startCollapsed: false };
}

function isClientToolResult(value: unknown): value is ClientToolResult {
  return typeof value === 'object' && value !== null
    && 'outcome' in value
    && (value.outcome === 'Completed'
      || value.outcome === 'AcceptedBackground'
      || value.outcome === 'Rejected'
      || value.outcome === 'Failed');
}

export class HpdTransport {
  private readonly baseUrl: string;
  private readonly fetchImpl: typeof globalThis.fetch;
  private readonly headers: Record<string, string>;
  private readonly maxRetries: number;
  private readonly sseMaxReconnects: number;
  private readonly timeoutMs: number;
  private readonly abortSignal?: AbortSignal;

  public constructor(baseUrl: string, options: ClientOptions = {}) {
    this.baseUrl = baseUrl.replace(/\/+$/, '') + '/';
    this.fetchImpl = options.fetch ?? globalThis.fetch.bind(globalThis);
    this.headers = { Accept: 'application/json', ...(options.headers ?? {}) };
    this.maxRetries = Math.max(0, options.maxRetries ?? 3);
    this.sseMaxReconnects = options.sseMaxReconnects ?? 5;
    this.timeoutMs = options.timeoutMs ?? 60_000;
    this.abortSignal = options.abortSignal;
    if (!Number.isSafeInteger(this.sseMaxReconnects) || this.sseMaxReconnects < 0) {
      throw new RangeError('sseMaxReconnects must be a non-negative integer');
    }
    if (!Number.isSafeInteger(this.maxRetries) || this.maxRetries > 10) {
      throw new RangeError('maxRetries must be an integer between zero and ten');
    }
    if (!Number.isFinite(this.timeoutMs) || this.timeoutMs <= 0) {
      throw new RangeError('timeoutMs must be a positive finite number');
    }
  }

  public async requestJson<T>(
    method: string,
    path: string,
    query: URLSearchParams,
    body: unknown,
    replaySafe: boolean,
    options: RequestOptions = {},
  ): Promise<T> {
    const lease = await this.request(
      method,
      path,
      query,
      body,
      replaySafe,
      'application/json',
      options,
      'json');
    try {
      const text = await lease.response.text();
      return text.length === 0 ? undefined as T : JSON.parse(text) as T;
    } finally {
      lease.dispose();
    }
  }

  public async requestMultipart<T>(
    method: string,
    path: string,
    query: URLSearchParams,
    body: FormData,
    options: RequestOptions = {},
  ): Promise<T> {
    const lease = await this.request(
      method,
      path,
      query,
      body,
      false,
      'application/json',
      options,
      'form');
    try {
      return await lease.response.json() as T;
    } finally {
      lease.dispose();
    }
  }

  public async requestBytes(
    method: string,
    path: string,
    query: URLSearchParams,
    body: unknown,
    replaySafe: boolean,
    options: RequestOptions = {},
  ): Promise<ArrayBuffer> {
    const lease = await this.request(
      method,
      path,
      query,
      body,
      replaySafe,
      'application/octet-stream',
      options,
      'json');
    try {
      return await lease.response.arrayBuffer();
    } finally {
      lease.dispose();
    }
  }

  /**
   * Streams server-sent events. The server ends an abnormal read with a terminal event and a normal end of
   * response: `fell-behind` carries the cursor to resume after, and `error` carries a code. Unless
   * `sseMaxReconnects` is zero, a `fell-behind` or `StreamFailed` ends the response and the stream resumes with
   * `after=<cursor>` (never `from`) within that budget; `CursorBeyondHead`, or an exhausted budget, throws an
   * {@link HpdStreamError} carrying the code. Terminal events are not yielded while resuming is enabled. A response
   * that ends with no terminal event is a dropped connection and resumes the same way, after the last id seen (or
   * with the original query when none was); once the budget is spent that plain end just ends the stream. The budget and backoff restart after any attempt that
   * delivered a message, so only attempts that deliver nothing consume it.
   */
  public async *streamSse(
    method: string,
    path: string,
    query: URLSearchParams,
    lastEventId?: string,
    options: RequestOptions & { onConnect?: () => void } = {},
  ): AsyncGenerator<HpdSseMessage> {
    if (this.sseMaxReconnects === 0) {
      yield* this.streamSseOnce(method, path, query, lastEventId, options);
      return;
    }
    let after: string | undefined;
    let reconnects = 0;
    while (true) {
      let attemptQuery = query;
      if (after !== undefined) {
        // The server refuses `from` and `after` together; a resume position replaces the start selector.
        attemptQuery = new URLSearchParams(query);
        attemptQuery.delete('from');
        attemptQuery.set('after', after);
      }
      let failure: HpdStreamError | undefined;
      let ended = false;
      let progressed = false;
      for await (const message of this.streamSseOnce(
        method, path, attemptQuery, after === undefined ? lastEventId : undefined, options)) {
        if (message.event === 'fell-behind') {
          const cursor = isCursorPayload(message.data) ? message.data.cursor : undefined;
          if (!cursor) throw new HpdStreamError('The server\'s fell-behind event did not carry a cursor');
          after = cursor;
          failure = new HpdStreamError('The stream fell behind', { code: 'FellBehind' });
          break;
        }
        if (message.event === 'error') {
          const { code, message: text } = readStreamError(message.data);
          // The same cursor fails again, so resuming cannot help.
          if (code === 'CursorBeyondHead') throw new HpdStreamError(text, { code });
          failure = new HpdStreamError(text, { code });
          break;
        }
        progressed = true;
        if (message.id) after = message.id;
        yield message;
      }
      if (failure === undefined) ended = true;
      // An attempt that delivered something was healthy: the budget and the backoff start over.
      if (progressed) reconnects = 0;
      if (reconnects >= this.sseMaxReconnects) {
        if (ended) return;
        throw failure;
      }
      await new Promise<void>((resolve, reject) => {
        const signal = options.signal;
        const timer = setTimeout(() => { signal?.removeEventListener('abort', abort); resolve(); },
          Math.min(250 * 2 ** reconnects, 5_000));
        const abort = () => { clearTimeout(timer); reject(signal?.reason); };
        if (signal?.aborted) abort(); else signal?.addEventListener('abort', abort, { once: true });
      });
      reconnects++;
    }
  }

  private async *streamSseOnce(
    method: string,
    path: string,
    query: URLSearchParams,
    lastEventId: string | undefined,
    options: RequestOptions & { onConnect?: () => void },
  ): AsyncGenerator<HpdSseMessage> {
    const requestOptions = {
      ...options,
      headers: {
        ...(options.headers ?? {}),
        ...(lastEventId ? { 'Last-Event-ID': lastEventId } : {}),
      },
    };
    const lease = await this.request(
      method,
      path,
      query,
      undefined,
      true,
      'text/event-stream',
      requestOptions,
      'json');
    try {
      const response = lease.response;
      if (!response.body) throw new HpdStreamError('SSE response has no body');
      lease.clearTimeout();
      options.onConnect?.();
      const reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = '';
      let eventName = 'message';
      let eventId: string | undefined;
      let data: string[] = [];
      const flush = (): HpdSseMessage | undefined => {
        if (data.length === 0) return undefined;
        const raw = data.join('\n');
        data = [];
        try {
          return { event: eventName, ...(eventId ? { id: eventId } : {}), data: JSON.parse(raw) };
        } catch (cause) {
          throw new HpdStreamError('Invalid SSE JSON', { cause });
        } finally {
          eventName = 'message';
          eventId = undefined;
        }
      };
      try {
        while (true) {
          const { done, value } = await reader.read();
          buffer += decoder.decode(value, { stream: !done });
          const lines = buffer.split(/\r?\n/);
          buffer = lines.pop() ?? '';
          for (const line of lines) {
            if (line === '') {
              const message = flush();
              if (message) yield message;
            } else if (line.startsWith(':')) {
              continue;
            } else {
              const separator = line.indexOf(':');
              const field = separator < 0 ? line : line.slice(0, separator);
              const rawValue = separator < 0 ? '' : line.slice(separator + 1).replace(/^ /, '');
              if (field === 'event') eventName = rawValue;
              else if (field === 'id') eventId = rawValue;
              else if (field === 'data') data.push(rawValue);
            }
          }
          if (done) {
            const message = flush();
            if (message) yield message;
            break;
          }
        }
      } finally {
        void reader.cancel().catch(() => {});
        reader.releaseLock();
      }
    } finally {
      lease.dispose();
    }
  }

  private async request(
    method: string,
    path: string,
    query: URLSearchParams,
    body: unknown,
    replaySafe: boolean,
    accept: string,
    options: RequestOptions,
    bodyKind: 'json' | 'form',
  ): Promise<ResponseLease> {
    const idempotent = ['GET', 'HEAD', 'OPTIONS', 'PUT', 'DELETE'].includes(method);
    const attempts = idempotent || replaySafe ? this.maxRetries + 1 : 1;
    let lastError: unknown;
    for (let attempt = 0; attempt < attempts; attempt++) {
      const requestSignal = this.createRequestSignal(options);
      try {
        const headers = new Headers({
          ...this.headers,
          ...(options.headers ?? {}),
          Accept: accept,
          ...(body !== undefined && bodyKind === 'json' ? { 'Content-Type': 'application/json' } : {}),
        });
        if (bodyKind === 'form') headers.delete('Content-Type');
        const response = await this.fetchImpl(this.url(path, query), {
          method,
          headers,
          body: body === undefined ? undefined : bodyKind === 'json' ? JSON.stringify(body) : body as BodyInit,
          signal: requestSignal.signal,
        });
        if (response.ok) return {
          response,
          clearTimeout: requestSignal.clearTimeout,
          dispose: requestSignal.dispose,
        };
        if (attempt + 1 < attempts && [409, 429, 502, 503, 504].includes(response.status)) {
          try {
            await delay(response.headers.get('Retry-After'), attempt, requestSignal.signal);
          } finally {
            requestSignal.dispose();
          }
          continue;
        }
        const error = await this.apiError(response);
        requestSignal.dispose();
        throw error;
      } catch (error) {
        if (error instanceof HpdApiError) throw error;
        lastError = error;
        if (requestSignal.signal?.aborted) {
          requestSignal.dispose();
          throw requestSignal.signal.reason;
        }
        if (attempt + 1 < attempts) {
          try {
            await delay(null, attempt, requestSignal.signal);
          } finally {
            requestSignal.dispose();
          }
          continue;
        }
        requestSignal.dispose();
        throw new HpdApiError(0, 'transport-error', error instanceof Error ? error.message : String(error));
      }
    }
    throw new HpdApiError(
      0,
      'retry-exhausted',
      lastError instanceof Error ? lastError.message : 'request failed');
  }

  private createRequestSignal(options: RequestOptions): RequestSignal {
    const timeoutMs = options.timeoutMs ?? this.timeoutMs;
    if (!Number.isFinite(timeoutMs) || timeoutMs <= 0) {
      throw new RangeError('timeoutMs must be a positive finite number');
    }
    const signals = [this.abortSignal, options.signal].filter(
      (signal): signal is AbortSignal => signal !== undefined);
    const controller = signals.length > 0 || timeoutMs > 0 ? new AbortController() : undefined;
    if (!controller) {
      return {
        signal: undefined,
        clearTimeout() {},
        dispose() {},
      };
    }
    const abort = (signal: AbortSignal) => controller.abort(signal.reason);
    const listeners = new Map<AbortSignal, () => void>();
    for (const signal of signals) {
      const listener = () => abort(signal);
      listeners.set(signal, listener);
      signal.addEventListener('abort', listener, { once: true });
      if (signal.aborted) abort(signal);
    }
    const timeout = setTimeout(() => controller.abort(abortError(
      `Request timed out after ${timeoutMs}ms`)), timeoutMs);
    if (controller.signal.aborted) {
      clearTimeout(timeout);
      for (const [signal, listener] of listeners) signal.removeEventListener('abort', listener);
      throw controller.signal.reason;
    }
    let disposed = false;
    return {
      signal: controller.signal,
      clearTimeout() {
        clearTimeout(timeout);
      },
      dispose() {
        if (disposed) return;
        disposed = true;
        clearTimeout(timeout);
        for (const [signal, listener] of listeners) signal.removeEventListener('abort', listener);
      },
    };
  }

  /**
   * The absolute URL of `path` under the base URL, for a request another client sends to the same host, such as a
   * call's WebRTC signaling (`@hpd-research/hpd-agent-client/voice`).
   */
  public resolveUrl(path: string, query: URLSearchParams = new URLSearchParams()): string {
    return this.url(path, query).toString();
  }

  /** The client-wide headers, such as authorization, without `Accept`, for a request another client sends. */
  public clientHeaders(): Record<string, string> {
    const { Accept: _accept, ...rest } = this.headers;
    return { ...rest };
  }

  /** The fetch implementation this transport uses, for a request another client sends. */
  public clientFetch(): typeof globalThis.fetch {
    return this.fetchImpl;
  }

  private url(path: string, query: URLSearchParams): URL {
    const url = new URL(path.replace(/^\/+/, ''), this.baseUrl);
    url.search = query.toString();
    return url;
  }

  private async apiError(response: Response): Promise<HpdApiError> {
    const text = await response.text();
    let problem: unknown;
    try {
      problem = text ? JSON.parse(text) : undefined;
    } catch {
      problem = text;
    }
    const record = problem as Record<string, unknown> | undefined;
    // A problem's `code` extension is the stable error code; `type` is the fallback.
    const code = typeof record?.code === 'string'
      ? record.code
      : typeof record?.type === 'string' ? record.type : `http-${response.status}`;
    const message = typeof record?.detail === 'string'
      ? record.detail
      : typeof record?.title === 'string' ? record.title : text || response.statusText;
    return new HpdApiError(response.status, code, message, problem);
  }
}

interface RequestSignal {
  readonly signal?: AbortSignal;
  clearTimeout(): void;
  dispose(): void;
}

interface ResponseLease {
  readonly response: Response;
  clearTimeout(): void;
  dispose(): void;
}

function abortError(message: string): Error {
  const error = new Error(message);
  error.name = 'AbortError';
  return error;
}

async function delay(
  retryAfter: string | null,
  attempt: number,
  signal?: AbortSignal,
): Promise<void> {
  const seconds = retryAfter ? Number(retryAfter) : Number.NaN;
  const milliseconds = Number.isFinite(seconds)
    ? seconds * 1_000
    : Math.min(250 * 2 ** attempt, 4_000);
  signal?.throwIfAborted();
  await new Promise<void>((resolve, reject) => {
    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', abort);
      resolve();
    }, milliseconds);
    const abort = () => {
      clearTimeout(timer);
      reject(signal?.reason);
    };
    signal?.addEventListener('abort', abort, { once: true });
  });
}
