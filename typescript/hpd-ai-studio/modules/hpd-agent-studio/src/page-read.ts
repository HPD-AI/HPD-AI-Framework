/**
 * What a page can read now. A page about one record (a session, thread, execution, or trace) is mounted before the
 * shell has resolved the record its address names, and stays mounted when the address changes to another record.
 */
export type PageRead =
  | Readonly<{ kind: "read"; key: string }>
  | Readonly<{ kind: "waiting" }>
  | Readonly<{ kind: "unavailable" }>;

const waiting = Object.freeze({ kind: "waiting" } as const);
const unavailable = Object.freeze({ kind: "unavailable" } as const);
const endedWithoutRecord = new Set(["denied", "failed", "unavailable", "unsupported"]);

/** The reads of one page: a new one ends the one before, so that an older answer never replaces a newer one. */
export function pageReads(): Readonly<{ start(): AbortSignal; stop(): void }> {
  let current: AbortController | null = null;
  return Object.freeze({
    start() {
      current?.abort();
      current = new AbortController();
      return current.signal;
    },
    stop() {
      current?.abort();
    },
  });
}

/** The key changes when the page is about something else, and stays the same when the shell only renews its authority. */
export function pageRead(
  parameters: Readonly<Record<string, string>>,
  resource: Readonly<{ authorityChecksum: string }> | null,
  observation: unknown,
): PageRead {
  if (!parameters.resource) return Object.freeze({ kind: "read", key: "" });
  if (resource) return Object.freeze({ kind: "read", key: resource.authorityChecksum });
  const state = observation !== null && typeof observation === "object" ? (observation as { state?: unknown }).state : undefined;
  return typeof state === "string" && endedWithoutRecord.has(state) ? unavailable : waiting;
}
