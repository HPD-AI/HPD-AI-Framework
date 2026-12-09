import type { AgentEvent, ThreadEventExtension, ThreadExtensionEventContext, ThreadProjectionSnapshot } from './types.js';

export const THREAD_EVENT_LOG_EXTENSION_KEY = 'eventLog';

export interface ThreadEventLogEntry {
  /** Position in this log, from 0; stable while the entry is kept. */
  index: number;
  type: string;
  /** The event's own time, when it carries one. */
  timestamp: string | null;
  /** The thread journal's sequence number, for events the journal kept. */
  sequenceNumber: number | null;
  phase: ThreadExtensionEventContext['phase'];
  event: AgentEvent;
}

export interface ThreadEventLogState {
  /** The newest entries, oldest first, at most the log's limit. */
  entries: readonly ThreadEventLogEntry[];
  /** Every event seen, by type, including ones the limit has dropped. */
  counts: Readonly<Record<string, number>>;
  total: number;
  /** The highest journal sequence number seen: a replayed event at or below it is not counted again. */
  lastSequenceNumber: number;
}

export interface ThreadEventLogOptions {
  /** How many entries to keep. Default 500. */
  limit?: number;
}

/**
 * Keeps the thread's raw events, newest last, with a count per type: a developer's view of what the runtime sent.
 * Add it to the projection's `extensions` and read it with `getThreadEventLog`. Journal events replayed after a
 * reconnect are recognized by sequence number and not counted twice.
 */
export function createThreadEventLogExtension(options: ThreadEventLogOptions = {}): ThreadEventExtension<ThreadEventLogState> {
  const limit = Math.max(1, options.limit ?? 500);
  return {
    key: THREAD_EVENT_LOG_EXTENSION_KEY,
    initialState: { entries: [], counts: {}, total: 0, lastSequenceNumber: 0 },
    matches: () => true,
    reduce(state, event, context) {
      const sequenceNumber = typeof event.threadSequenceNumber === 'number' ? event.threadSequenceNumber : null;
      if (sequenceNumber !== null && sequenceNumber <= state.lastSequenceNumber) return state;
      const entry: ThreadEventLogEntry = {
        index: state.total,
        type: event.type,
        timestamp: typeof event.timestamp === 'string' ? event.timestamp : null,
        sequenceNumber,
        phase: context.phase,
        event,
      };
      const entries = state.entries.length >= limit
        ? [...state.entries.slice(state.entries.length - limit + 1), entry]
        : [...state.entries, entry];
      return {
        entries,
        counts: { ...state.counts, [event.type]: (state.counts[event.type] ?? 0) + 1 },
        total: state.total + 1,
        lastSequenceNumber: sequenceNumber ?? state.lastSequenceNumber,
      };
    },
  };
}

export function getThreadEventLog(snapshot: ThreadProjectionSnapshot): ThreadEventLogState | null {
  return (snapshot.extensions[THREAD_EVENT_LOG_EXTENSION_KEY] as ThreadEventLogState | undefined) ?? null;
}
