import { afterEach, describe, expect, it } from 'vitest';
import { flushSync, mount, unmount } from 'svelte';
import type { ThreadWorkGroup, ToolCall } from '@hpd-research/hpd-agent-headless-ui';
import ThreadWorkParts from '../src/thread-work-group/thread-work-parts.svelte';

const mounted: Array<Record<string, unknown>> = [];

afterEach(() => {
  for (const component of mounted.splice(0)) unmount(component);
  document.body.innerHTML = '';
});

function call(callId: string, name: string, status: ToolCall['status'] = 'complete'): ToolCall {
  return { callId, name, status, messageId: 'm', startTime: new Date(0), turnId: 't', conversationId: null, executionId: null };
}

function work(...tools: ToolCall[]): ThreadWorkGroup {
  return {
    id: 'work-1', turnId: 't', conversationId: null, executionId: null, status: 'worked', label: 'Worked',
    openByDefault: false, parts: tools.map((tool) => ({ type: 'tool' as const, id: `tool:${tool.callId}`, tool })),
  };
}

describe('ThreadWorkParts tool groups', () => {
  it('shows consecutive calls as one closed group that opens to the calls', () => {
    mounted.push(mount(ThreadWorkParts, {
      target: document.body,
      props: { work: work(call('a', 'multiply'), call('b', 'add'), call('c', 'multiply')) },
    }));

    const group = document.querySelector('[data-work-part-type="tool-group"]')!;
    expect(group.getAttribute('data-tool-group-status')).toBe('complete');
    expect(group.querySelector('[data-hpd-tool-group-label]')?.textContent).toBe('Used 3 tools');
    expect(group.querySelector('[data-hpd-tool-group-summary]')?.textContent).toBe('multiply ×2, add');
    expect(document.querySelectorAll('[data-work-part-type="tool"]')).toHaveLength(0);

    const trigger = group.querySelector<HTMLButtonElement>('[data-hpd-tool-group-trigger]')!;
    expect(trigger.getAttribute('aria-expanded')).toBe('false');
    trigger.click();
    flushSync();
    expect(trigger.getAttribute('aria-expanded')).toBe('true');
    expect([...group.querySelectorAll('[data-work-part-type="tool"]')].map((node) => node.getAttribute('data-tool-id')))
      .toEqual(['a', 'b', 'c']);
  });

  it('opens a group with a failed call', () => {
    mounted.push(mount(ThreadWorkParts, {
      target: document.body,
      props: { work: work(call('a', 'divide', 'error'), call('b', 'add')) },
    }));
    flushSync();
    expect(document.querySelector('[data-hpd-tool-group-trigger]')?.getAttribute('aria-expanded')).toBe('true');
  });

  it('shows every call on its own when grouping is off', () => {
    mounted.push(mount(ThreadWorkParts, {
      target: document.body,
      props: { work: work(call('a', 'add'), call('b', 'add')), groupTools: false },
    }));
    expect(document.querySelectorAll('[data-work-part-type="tool"]')).toHaveLength(2);
    expect(document.querySelector('[data-work-part-type="tool-group"]')).toBeNull();
  });
});

describe('ToolCall errors', () => {
  it('shows a failed call\'s error once, not again as its result', async () => {
    const { default: ToolCall } = await import('../src/tool-call/tool-call.svelte');
    const message = "Error invoking function 'divide': Cannot divide by zero.";
    mounted.push(mount(ToolCall, {
      target: document.body,
      props: {
        tool: { ...call('bad', 'divide', 'error'), error: message, resultText: message, result: { text: message } },
        defaultExpanded: true,
      },
    }));
    expect(document.querySelector('[data-hpd-tool-call-error]')?.textContent).toBe(message);
    expect(document.querySelector('[data-hpd-tool-call-result]')).toBeNull();
  });
});
