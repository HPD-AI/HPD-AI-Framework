import { describe, expect, it, vi } from 'vitest';
import {
  createThreadProjection,
  groupToolParts,
  type AgentEvent,
  type ThreadEventExtension,
  type ThreadExtensionReduceContext,
} from '../src/index.js';

interface AnalysisState {
  latestPercent: number;
  replayCount: number;
}

function analysisExtension(): ThreadEventExtension<AnalysisState> {
  return {
    key: 'acme:analysis-progress@1',
    initialState: { latestPercent: 0, replayCount: 0 },
    matches: event => event.type === 'RUNTIME_AGENT_DURABLE_EVENT'
      || event.type === 'RUNTIME_AGENT_LIVE_EVENT',
    reduce: (state, event, context) => {
      const value = event as Record<string, unknown>;
      if (value.extensionNamespace !== 'acme' || value.schemaName !== 'analysis-progress') {
        return state;
      }
      const payload = value.payload as { percent?: unknown } | undefined;
      return {
        latestPercent: typeof payload?.percent === 'number'
          ? payload.percent
          : state.latestPercent,
        replayCount: state.replayCount + (context.phase === 'rehydrate' ? 1 : 0),
      };
    },
  };
}

function runtimeEvent(type: 'RUNTIME_AGENT_DURABLE_EVENT' | 'RUNTIME_AGENT_LIVE_EVENT'): AgentEvent {
  return {
    type,
    extensionNamespace: 'acme',
    schemaName: 'analysis-progress',
    schemaVersion: 1,
    schemaDigest: 'digest',
    payload: { percent: 40 },
    sessionId: 's1',
    threadId: 'main',
  } as AgentEvent;
}

describe('thread event extensions', () => {
  it('projects known runtime-extension envelopes into application state', () => {
    const projection = createThreadProjection({ extensions: [analysisExtension()] });
    const listener = vi.fn();
    projection.subscribe(listener);
    listener.mockClear();

    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'), {
      phase: 'live',
      route: {
        origin: { sessionId: 's1', threadId: 'main' },
        path: [{ sessionId: 's1', threadId: 'main' }],
      },
      cursor: { sequenceNumber: 11 },
    });

    expect(projection.getSnapshot().extensions).toEqual({
      'acme:analysis-progress@1': {
        latestPercent: 40,
        replayCount: 0,
      },
    });
    expect(listener).toHaveBeenCalledTimes(1);
  });

  it('uses the same extension reducer during rehydration and resets on demand', () => {
    const projection = createThreadProjection({ extensions: [analysisExtension()] });

    projection.rehydrate({
      events: [runtimeEvent('RUNTIME_AGENT_DURABLE_EVENT')],
    });

    expect(projection.getSnapshot().extensions).toEqual({
      'acme:analysis-progress@1': {
        latestPercent: 40,
        replayCount: 1,
      },
    });

    projection.reset();

    expect(projection.getSnapshot().extensions).toEqual({
      'acme:analysis-progress@1': {
        latestPercent: 0,
        replayCount: 0,
      },
    });
  });

  it('rejects duplicate extension keys', () => {
    expect(() => createThreadProjection({
      extensions: [analysisExtension(), analysisExtension()],
    })).toThrow("Duplicate thread event extension 'acme:analysis-progress@1'.");
  });
});

describe('thread extension rows and claims', () => {
  const key = 'acme:rows@1';
  const turn = { type: 'MESSAGE_TURN_STARTED', messageTurnId: 'turn1', agentName: 'Agent' } as unknown as AgentEvent;

  function rowsExtension(onEvent: (event: AgentEvent, context: ThreadExtensionReduceContext) => void): ThreadEventExtension<number> {
    return {
      key,
      initialState: 0,
      matches: event => event.type === 'RUNTIME_AGENT_LIVE_EVENT',
      reduce: (state, event, context) => {
        onEvent(event, context);
        return state + 1;
      },
    };
  }

  it('puts a row into the running turn and updates it in place', () => {
    const projection = createThreadProjection({
      extensions: [rowsExtension((_event, context) => context.items.upsert('r1', { percent: 40 }))],
    });
    projection.project(turn);
    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'));
    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'));

    const parts = projection.getSnapshot().workGroups[0]!.parts.filter(part => part.type === 'extension');
    expect(parts).toHaveLength(1);
    expect(parts[0]).toMatchObject({ extensionKey: key, rowId: 'r1', payload: { percent: 40 } });
  });

  it('puts a row on the timeline when no turn is working, and removes it', () => {
    let remove = false;
    const projection = createThreadProjection({
      extensions: [rowsExtension((_event, context) => remove ? context.items.remove('r1') : context.items.upsert('r1', 'x'))],
    });
    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'));
    expect(projection.getSnapshot().timeline.filter(item => item.type === 'extension')).toHaveLength(1);

    remove = true;
    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'));
    expect(projection.getSnapshot().timeline.filter(item => item.type === 'extension')).toHaveLength(0);
  });

  it('writes nothing when the reducer throws', () => {
    const projection = createThreadProjection({
      extensions: [rowsExtension((_event, context) => {
        context.items.upsert('r1', 'x');
        throw new Error('boom');
      })],
    });
    expect(() => projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'))).toThrow('boom');
    expect(projection.getSnapshot().timeline).toHaveLength(0);
  });

  it('keeps a claimed call in the model but leaves it out of tool groups, also when claimed before it starts', () => {
    const projection = createThreadProjection({
      extensions: [rowsExtension((_event, context) => context.claim('c2'))],
    });
    projection.project(turn);
    projection.project({ type: 'TOOL_CALL_START', callId: 'c1', name: 'a', messageId: 'm', messageTurnId: 'turn1' } as unknown as AgentEvent);
    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'));
    projection.project({ type: 'TOOL_CALL_START', callId: 'c2', name: 'b', messageId: 'm', messageTurnId: 'turn1' } as unknown as AgentEvent);
    projection.project({ type: 'TOOL_CALL_START', callId: 'c3', name: 'c', messageId: 'm', messageTurnId: 'turn1' } as unknown as AgentEvent);

    const work = projection.getSnapshot().workGroups[0]!;
    const tools = work.parts.filter(part => part.type === 'tool').map(part => part.tool);
    expect(tools.map(tool => [tool.callId, tool.claimedBy])).toEqual([['c1', undefined], ['c2', key], ['c3', undefined]]);
    const grouped = groupToolParts(work.parts, { minSize: 1 });
    expect(grouped.filter(part => part.type === 'tool-group')).toHaveLength(1);
    const group = grouped.find(part => part.type === 'tool-group');
    expect(group?.type === 'tool-group' && group.group.tools.map(tool => tool.callId)).toEqual(['c1', 'c3']);
  });

  it('rejects writes made outside reduce', () => {
    let saved: ThreadExtensionReduceContext | undefined;
    const projection = createThreadProjection({ extensions: [rowsExtension((_event, context) => { saved = context; })] });
    projection.project(runtimeEvent('RUNTIME_AGENT_LIVE_EVENT'));
    expect(() => saved!.items.upsert('r1', 'x')).toThrow();
    expect(() => saved!.claim('c1')).toThrow();
  });
});
