// Hand-written runtime: negotiations one after another, the time each request may take, and the tries after a drop. The
// generator copies this file unchanged.
import { RealtimeMediaError } from './http.js';
import type { ReconnectEvent, ReconnectPolicy } from './types.js';

interface Waiting {
  iceRestart: boolean;
  promise: Promise<void>;
  resolve: () => void;
  reject: (error: unknown) => void;
}

const ignore = (): void => undefined;

/** The most of the record that is kept. */
const RECORD_LENGTH = 60;
/** How much later than its wait a first try may come after the browser says that it is online. */
const HINT_SPREAD_MS = 500;

/**
 * Runs one negotiation at a time. A request made while one runs joins the next, which offers the newest state; every
 * caller that joined it gets its result. A requested ICE restart is kept by the join.
 */
export class NegotiationQueue {
  private running: Promise<void> | null = null;
  private waiting: Waiting | null = null;
  private stopped = false;

  constructor(private readonly run: (iceRestart: boolean) => Promise<void>) {}

  negotiate(iceRestart = false): Promise<void> {
    if (this.stopped) {
      return Promise.resolve();
    }
    if (this.waiting) {
      this.waiting.iceRestart ||= iceRestart;
      return this.waiting.promise;
    }
    if (this.running) {
      let resolve!: () => void;
      let reject!: (error: unknown) => void;
      const promise = new Promise<void>((yes, no) => { resolve = yes; reject = no; });
      promise.catch(ignore);
      this.waiting = { iceRestart, promise, resolve, reject };
      return promise;
    }
    return this.start(iceRestart);
  }

  /** Resolves when no negotiation is running or waiting. */
  settled(): Promise<void> {
    return (this.waiting?.promise ?? this.running ?? Promise.resolve()).catch(ignore);
  }

  /** The call is over: what waits has nothing left to do, and nothing more starts. */
  stop(): void {
    this.stopped = true;
    this.waiting?.resolve();
    this.waiting = null;
  }

  private start(iceRestart: boolean): Promise<void> {
    const result = this.run(iceRestart);
    const next = (): void => {
      this.running = null;
      const waiting = this.waiting;
      if (waiting) {
        this.waiting = null;
        this.negotiate(waiting.iceRestart).then(waiting.resolve, waiting.reject);
      }
    };
    this.running = result.then(next, next);
    return result;
  }
}

/** How long one signaling request may take once there is a call. */
export const REQUEST_LIMIT_MS = 5000;
/** The most for an offer that makes a new call in place of a lost one: the server gathers its candidates before it answers. */
export const NEW_CALL_LIMIT_MS = 15_000;
/** How long the connection has to recover by itself after the browser says that something changed. */
export const HINT_WAIT_MS = 2000;

/** The request was given up for a newer one, which is not an error to report. */
export class GivenUp extends RealtimeMediaError {
  constructor() {
    super('network', 'The signaling request was given up for a newer one.');
  }
}

interface Running {
  controller: AbortController;
  restart: boolean;
  order: number;
}

/** The signaling requests under way, each with its limit. */
export class Requests {
  private readonly running = new Set<Running>();
  private made = 0;
  /** The order of the newest ICE restart that was answered. */
  answered = 0;
  /** Whether the last request got an answer, be it a refusal, and how many new calls were asked for in vain since one did. */
  private heard = true;
  private unheard = 0;

  /**
   * How long an offer that makes a new call may take. A server that was just heard has the whole time; on a network that is
   * gone the first is given up like any other request, and each further one later, for a server that is slow.
   */
  newCallLimit(): number {
    return this.heard ? NEW_CALL_LIMIT_MS : Math.min(NEW_CALL_LIMIT_MS, REQUEST_LIMIT_MS * ++this.unheard);
  }

  /** How many requests were made; one made later has a higher order. */
  get count(): number {
    return this.made;
  }

  /** Runs `send` and rejects when it is aborted or takes too long, whether or not it follows its signal. */
  async run<T>(restart: boolean, send: (signal: AbortSignal) => Promise<T>, limitMs = REQUEST_LIMIT_MS): Promise<T> {
    const entry: Running = { controller: new AbortController(), restart, order: ++this.made };
    const { signal } = entry.controller;
    const aborted = new Promise<never>((_, reject) => signal.addEventListener('abort', () => reject(signal.reason)));
    const timer = setTimeout(
      () => entry.controller.abort(new RealtimeMediaError('network', 'The server did not answer the signaling request in time.')),
      limitMs);
    this.running.add(entry);
    try {
      const result = await Promise.race([send(signal), aborted]);
      if (restart) {
        this.answered = Math.max(this.answered, entry.order);
      }
      this.heard = true;
      this.unheard = 0;
      return result;
    } catch (error) {
      if (!(error instanceof GivenUp)) {
        this.heard = error instanceof RealtimeMediaError && error.status !== undefined;
        this.unheard = this.heard ? 0 : this.unheard;
      }
      throw error;
    } finally {
      clearTimeout(timer);
      this.running.delete(entry);
    }
  }

  /** Whether an ICE restart made after `order` is under way or was answered. */
  restartedSince(order: number): boolean {
    return this.answered > order || [...this.running].some(entry => entry.restart && entry.order > order);
  }

  /** Gives up the ICE restarts under way that were made no later than `order`. */
  giveUp(order = this.made): void {
    for (const entry of this.running) {
      if (entry.restart && entry.order <= order) {
        entry.controller.abort(new GivenUp());
      }
    }
  }

  /** The call is over. */
  abort(): void {
    for (const entry of this.running) {
      entry.controller.abort(new GivenUp());
    }
  }
}

/** Whether the server answered and said no, which further tries would not change. */
function isRefusal(error: unknown): boolean {
  if (!(error instanceof RealtimeMediaError) || error.status === undefined) {
    return false;
  }
  // A failing proxy answers too: without the server's reason only a client error counts.
  return error.reason !== 'unexpected_response' || (error.status >= 400 && error.status < 500 && error.status !== 408 && error.status !== 429);
}

/** What the tries need of the call. */
export interface Reconnecting {
  restart(): Promise<void>;
  connected(): boolean;
  broken(): boolean;
  began(): void;
  report(error: unknown): void;
  failed(): void;
}

/**
 * The ICE restarts after a drop: until the connection is back, the server refuses, or the time is up. After that, only a
 * sign that something changed (the browser is online, the page woke or is seen again) starts them anew.
 *
 * Each wait is drawn at random around its length: pages that lost the same server do not all come back at once.
 */
export class Reconnection {
  /** The tries ended without success; nothing more is tried by itself. */
  over = false;
  /** They ended because the server said no, which a better network does not change. */
  private refused = false;
  private readonly events: ReconnectEvent[] = [];
  private active = false;
  private running = false;
  private immediate = false;
  private round = 0;
  private tries = 0;
  private since = 0;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private hinted: ReturnType<typeof setTimeout> | null = null;
  private woken = false;

  constructor(private readonly policy: Required<ReconnectPolicy>, private readonly requests: Requests, private readonly call: Reconnecting) {}

  get busy(): boolean {
    return this.active;
  }

  /** The connection dropped: the first try follows after its wait. */
  start(): void {
    if (this.active || this.over) {
      return;
    }
    this.begin();
    this.schedule(this.waitBefore(0));
  }

  /**
   * The browser says that it is online, or the page woke or was seen again. ICE gets a moment to recover by itself; then
   * a try follows at once. After `woke`, a try already under way was sent before and is given up.
   */
  hint(woke: boolean, what: ReconnectEvent['what']): void {
    if (!(this.active || this.over || this.call.broken())) {
      return;
    }
    this.note(what);
    if (this.refused) {
      return;
    }
    this.woken ||= woke;
    if (this.hinted) {
      return;
    }
    const before = this.requests.count;
    this.hinted = setTimeout(() => {
      this.hinted = null;
      const woken = this.woken;
      this.woken = false;
      if (this.call.connected()) {
        return;
      }
      if (woken) {
        this.requests.giveUp(before);
      }
      if (!this.requests.restartedSince(before)) {
        this.over = false;
        this.tryNow();
      }
    }, HINT_WAIT_MS + HINT_SPREAD_MS * Math.random());
  }

  /** The page restarts itself: what runs is given up for it. */
  overtake(): void {
    this.over = this.refused = false;
    this.requests.giveUp();
  }

  /** The connection is back. */
  recovered(): void {
    if (this.active || this.over) {
      this.note('connected');
    }
    this.stop();
    this.over = this.refused = false;
  }

  /** What happened since the call began, the latest last. */
  get record(): ReconnectEvent[] {
    return this.events.map(event => ({ ...event }));
  }

  /** Writes an event down: no address, no id and nothing that is secret. */
  note(what: ReconnectEvent['what'], error?: unknown, tookMs?: number): void {
    const event: ReconnectEvent = {
      at: Date.now(),
      what,
      online: globalThis.navigator?.onLine ?? true,
      visible: globalThis.document?.visibilityState !== 'hidden',
    };
    if (error !== undefined) {
      event.reason = error instanceof RealtimeMediaError ? error.reason : 'unexpected_response';
    }
    if (tookMs !== undefined) {
      event.tookMs = tookMs;
    }
    this.events.push(event);
    if (this.events.length > RECORD_LENGTH) {
      this.events.shift();
    }
  }

  stop(): void {
    this.round++;
    this.active = false;
    this.running = false;
    this.immediate = false;
    this.woken = false;
    if (this.timer) clearTimeout(this.timer);
    if (this.hinted) clearTimeout(this.hinted);
    this.timer = this.hinted = null;
  }

  private begin(): void {
    this.active = true;
    this.tries = 0;
    this.since = Date.now();
    this.note('dropped');
    this.call.began();
  }

  private waitBefore(attempt: number): number {
    return this.policy.delayMs * (attempt < 3 ? 2 ** attempt : 10) * (0.5 + Math.random());
  }

  private tryNow(): void {
    if (!this.active) {
      this.begin();
    }
    if (this.timer) {
      clearTimeout(this.timer);
      this.timer = null;
    }
    if (this.running) {
      this.immediate = true;
    } else {
      void this.attempt();
    }
  }

  private schedule(wait: number): void {
    const due = Date.now() + wait;
    this.timer = setTimeout(() => {
      this.timer = null;
      // A computer that slept did not try meanwhile.
      this.since += Math.max(0, Date.now() - due);
      void this.attempt();
    }, wait);
  }

  private async attempt(): Promise<void> {
    if (!this.active || this.running) {
      return;
    }
    const round = this.round;
    this.running = true;
    this.immediate = false;
    this.tries++;
    const began = Date.now();
    let answered = false;
    try {
      await this.call.restart();
      answered = true;
      this.note('answered', undefined, Date.now() - began);
    } catch (error) {
      this.note(error instanceof GivenUp ? 'given_up' : 'failed', error instanceof GivenUp ? undefined : error, Date.now() - began);
      if (round === this.round && !(error instanceof GivenUp)) {
        this.call.report(error);
        if (isRefusal(error)) {
          this.refused = true;
          this.giveUp();
        }
      }
    }
    if (round !== this.round) {
      return;
    }
    this.running = false;
    if (this.call.connected()) {
      this.stop();
    } else if (this.immediate) {
      this.schedule(0);
    } else {
      // An answered restart is given the long wait, so that ICE is not restarted while it checks the new paths.
      // One that waited in vain for its answer has waited already.
      const wait = answered
        ? this.waitBefore(3)
        : Math.max(this.policy.delayMs, this.waitBefore(this.tries) - (Date.now() - began));
      if (Date.now() - this.since + wait > this.policy.limitMs) {
        this.giveUp();
      } else {
        this.schedule(wait);
      }
    }
  }

  private giveUp(): void {
    this.stop();
    this.over = true;
    this.note('stopped');
    this.call.failed();
  }
}
