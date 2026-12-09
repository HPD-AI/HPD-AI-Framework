import { describe, expect, it } from 'vitest';
import { EventTypes } from '@hpd-research/hpd-agent-client';
import { createThreadEventLogExtension, createThreadProjection, getThreadEventLog } from '../src/thread/index.js';

describe('thread event log', () => {
  it('keeps events in order with a count per type', () => {
    const projection = createThreadProjection({ extensions: [createThreadEventLogExtension()] });
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 't', conversationId: 'c', agentName: 'A', threadSequenceNumber: 1 } as never);
    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'm', text: 'a' });
    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'm', text: 'b' });
    const log = getThreadEventLog(projection.getSnapshot())!;
    expect(log.entries.map((entry) => entry.type)).toEqual([EventTypes.MESSAGE_TURN_STARTED, EventTypes.TEXT_DELTA, EventTypes.TEXT_DELTA]);
    expect(log.counts[EventTypes.TEXT_DELTA]).toBe(2);
    expect(log.total).toBe(3);
  });

  it('does not count a replayed journal event twice', () => {
    const projection = createThreadProjection({ extensions: [createThreadEventLogExtension()] });
    const started = { type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 't', conversationId: 'c', agentName: 'A', threadSequenceNumber: 4 } as never;
    projection.project(started);
    projection.project(started, { phase: 'replay' });
    expect(getThreadEventLog(projection.getSnapshot())!.total).toBe(1);
  });

  it('keeps only the newest entries but counts them all', () => {
    const projection = createThreadProjection({ extensions: [createThreadEventLogExtension({ limit: 2 })] });
    for (const text of ['a', 'b', 'c']) projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'm', text });
    const log = getThreadEventLog(projection.getSnapshot())!;
    expect(log.entries.map((entry) => entry.index)).toEqual([1, 2]);
    expect(log.counts[EventTypes.TEXT_DELTA]).toBe(3);
  });
});
