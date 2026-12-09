import { describe, expect, it } from 'vitest';
import { EventTypes } from '@hpd-research/hpd-agent-client';
import { createThreadProjection, getThreadActivityPhase, groupToolParts } from '../src/thread/index.js';

describe('getThreadActivityPhase', () => {
  it('follows a turn: thinking, a tool, thinking between steps, an empty draft, then the reply', () => {
    const projection = createThreadProjection();
    const phase = () => getThreadActivityPhase(projection.getSnapshot());
    expect(phase()).toBe('idle');

    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', conversationId: 'c', agentName: 'A' });
    expect(phase()).toBe('thinking');

    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 't1', name: 'add', messageId: 'a1', eventFlowId: 'turn1' });
    expect(phase()).toBe('tool');

    projection.project({ type: EventTypes.TOOL_CALL_RESULT, callId: 't1', result: { text: '3' }, eventFlowId: 'turn1' });
    expect(phase()).toBe('thinking');

    projection.project({ type: EventTypes.TEXT_MESSAGE_START, messageId: 'a2', role: 'assistant', source: 'AssistantOutput', visibility: 'Transcript', eventFlowId: 'turn1' });
    expect(phase()).toBe('thinking');

    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'a2', text: 'The answer', eventFlowId: 'turn1' });
    expect(phase()).toBe('responding');
  });
});

describe('a stopped run', () => {
  it('settles a running call as cancelled and stops counting as busy', () => {
    const projection = createThreadProjection();
    projection.project({ type: EventTypes.THREAD_EXECUTION_STARTED, threadExecutionId: 'x1', agentId: 'a', startedAt: '2026-01-01T00:00:00Z' } as never);
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', conversationId: 'c', agentName: 'A' });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 't1', name: 'add', messageId: 'a1', eventFlowId: 'turn1' });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 't2', name: 'add', messageId: 'a1', eventFlowId: 'turn1' });
    projection.project({ type: EventTypes.TOOL_CALL_RESULT, callId: 't1', result: { text: '3' }, eventFlowId: 'turn1' });
    expect(getThreadActivityPhase(projection.getSnapshot())).toBe('tool');

    projection.project({ type: EventTypes.THREAD_EXECUTION_FINISHED, threadExecutionId: 'x1', agentId: 'a', outcome: 'Cancelled', finishedAt: '2026-01-01T00:00:05Z' } as never);

    const snapshot = projection.getSnapshot();
    const work = snapshot.workGroups[0]!;
    expect(work.status).toBe('cancelled');
    expect(work.parts.flatMap((part) => (part.type === 'tool' ? [part.tool.status] : []))).toEqual(['complete', 'cancelled']);
    expect(snapshot.activeTools).toEqual([]);
    expect(getThreadActivityPhase(snapshot)).toBe('idle');
    const [group] = groupToolParts(work.parts, { minSize: 1 });
    expect(group!.type === 'tool-group' && group!.group).toMatchObject({ status: 'cancelled', label: 'Stopped · 2 tools' });
  });

  it('is not an error: the cancelled turn and run leave no blocking error', () => {
    const projection = createThreadProjection();
    projection.project({ type: EventTypes.THREAD_EXECUTION_STARTED, threadExecutionId: 'x1', agentId: 'a', startedAt: '2026-01-01T00:00:00Z' } as never);
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', conversationId: 'c', agentName: 'A' });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 't1', name: 'add', messageId: 'a1', eventFlowId: 'turn1' });
    projection.project({ type: EventTypes.MESSAGE_TURN_ERROR, messageTurnId: 'turn1', errorMessage: 'The operation was canceled.', cancellation: { reason: 'user' }, eventFlowId: 'turn1' } as never);
    projection.project({ type: EventTypes.THREAD_EXECUTION_FINISHED, threadExecutionId: 'x1', agentId: 'a', outcome: 'Cancelled', finishedAt: '2026-01-01T00:00:05Z', error: { type: 'OperationCanceledException', message: 'The operation was canceled.' } } as never);

    const snapshot = projection.getSnapshot();
    expect(snapshot.error).toBeNull();
    expect(snapshot.workGroups[0]!.status).toBe('cancelled');
  });

  it('still reports a real failure', () => {
    const projection = createThreadProjection();
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', conversationId: 'c', agentName: 'A' });
    projection.project({ type: EventTypes.MESSAGE_TURN_ERROR, messageTurnId: 'turn1', errorMessage: 'The model refused.', eventFlowId: 'turn1' } as never);
    expect(projection.getSnapshot().error).toBe('The model refused.');
    expect(projection.getSnapshot().workGroups[0]!.status).toBe('failed');
  });
});
