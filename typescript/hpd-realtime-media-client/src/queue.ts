// Hand-written runtime: negotiations one after another. The generator copies this file unchanged.

interface Waiting {
  iceRestart: boolean;
  promise: Promise<void>;
  resolve: () => void;
  reject: (error: unknown) => void;
}

const ignore = (): void => undefined;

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
