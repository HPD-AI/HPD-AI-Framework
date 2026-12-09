import { describe, expect, it } from 'vitest';
import { groupToolParts } from '../src/thread/tool-groups.js';
import type { ThreadWorkPart, ToolCall } from '../src/thread/types.js';

function tool(callId: string, name: string, status: ToolCall['status'] = 'complete'): ThreadWorkPart {
  return {
    type: 'tool',
    id: `tool:${callId}`,
    tool: { callId, name, status, messageId: 'm', startTime: new Date(0), turnId: 't', conversationId: null, executionId: null },
  };
}

const reasoning: ThreadWorkPart = { type: 'reasoning', id: 'reasoning:m', messageId: 'm', text: 'thinking', status: 'complete' };

describe('groupToolParts', () => {
  it('folds consecutive calls into one group', () => {
    const parts = groupToolParts([tool('a', 'multiply'), tool('b', 'add'), tool('c', 'multiply')]);
    expect(parts).toHaveLength(1);
    const group = parts[0]!;
    expect(group.type).toBe('tool-group');
    if (group.type !== 'tool-group') return;
    expect(group.id).toBe('tool-group:a');
    expect(group.group.label).toBe('Used 3 tools');
    expect(group.group.summary).toBe('multiply ×2, add');
    expect(group.group.tools.map((call) => call.callId)).toEqual(['a', 'b', 'c']);
    expect(group.group.openByDefault).toBe(false);
  });

  it('leaves a lone call as a call', () => {
    const parts = groupToolParts([tool('a', 'add'), reasoning, tool('b', 'add')]);
    expect(parts.map((part) => part.type)).toEqual(['tool', 'reasoning', 'tool']);
  });

  it('splits runs at other parts and keeps their order', () => {
    const parts = groupToolParts([tool('a', 'add'), tool('b', 'add'), reasoning, tool('c', 'divide'), tool('d', 'power')]);
    expect(parts.map((part) => part.id)).toEqual(['tool-group:a', 'reasoning:m', 'tool-group:c']);
  });

  it('keeps its id while the run grows', () => {
    const first = groupToolParts([tool('a', 'add'), tool('b', 'add')]);
    const later = groupToolParts([tool('a', 'add'), tool('b', 'add'), tool('c', 'add')]);
    expect(first[0]!.id).toBe(later[0]!.id);
  });

  it('is active while a call runs and opens on an error', () => {
    const active = groupToolParts([tool('a', 'add'), tool('b', 'add', 'executing')])[0]!;
    const failed = groupToolParts([tool('a', 'add', 'error'), tool('b', 'add', 'executing')])[0]!;
    expect(active.type === 'tool-group' && active.group).toMatchObject({ status: 'active', label: 'Using 2 tools', openByDefault: false });
    expect(failed.type === 'tool-group' && failed.group).toMatchObject({ status: 'error', openByDefault: true });
  });

  it('drops empty drafts so model steps that only called tools join one run', () => {
    const draft = (id: string, content: string): ThreadWorkPart => ({
      type: 'assistant-draft',
      id: `draft:${id}`,
      message: { id, role: 'assistant', content, contents: [], streaming: false, thinking: false, timestamp: new Date(0),
        toolCalls: [], turnId: 't', conversationId: null, executionId: null, placement: 'work' } as never,
    });
    const parts = groupToolParts([draft('1', ''), tool('a', 'multiply'), tool('b', 'multiply'), draft('2', '  '),
      tool('c', 'add'), draft('3', 'Total: 16.85')]);
    expect(parts.map((part) => part.id)).toEqual(['tool-group:a', 'draft:3']);
  });

  it('makes a lone call a group with a minimum of 1', () => {
    const [part] = groupToolParts([tool('a', 'add')], { minSize: 1 });
    expect(part!.type === 'tool-group' && part!.group).toMatchObject({ id: 'tool-group:a', label: 'Used 1 tool', summary: 'add' });
  });

  it('honours a larger minimum', () => {
    const parts = groupToolParts([tool('a', 'add'), tool('b', 'add')], { minSize: 3 });
    expect(parts.map((part) => part.type)).toEqual(['tool', 'tool']);
  });
});
