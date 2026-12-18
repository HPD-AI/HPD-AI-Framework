import { flushSync, mount, unmount } from 'svelte';
import { describe, expect, it } from 'vitest';
import type { AgentRunConfig, ChatClientSettings } from '@hpd-research/hpd-agent-client';
import ModelPickerHarness from './fixtures/model-picker-harness.svelte';

const openai = { key: 'openai', authentication: { type: 'api-key' as const, secretKey: 'OpenAI:ApiKey' } };
const anthropic = { key: 'anthropic' };
const items: ChatClientSettings[] = [
  { provider: openai, modelName: 'gpt-5' },
  { provider: anthropic, modelName: 'claude-opus-5-5' },
];

function render(initial?: AgentRunConfig) {
  const target = document.createElement('div');
  document.body.append(target);
  const component = mount(ModelPickerHarness, { target, props: { initial, items } });
  flushSync();
  const get = (id: string) => target.querySelector(`[data-testid="${id}"]`) as HTMLElement;
  const runConfig = () => JSON.parse(get('run-config').textContent ?? 'null') as AgentRunConfig | null;
  return {
    get,
    runConfig,
    destroy() {
      unmount(component);
      target.remove();
    },
  };
}

describe('ModelPicker', () => {
  it('selects a model into runConfig.clients.chat and keeps the rest', () => {
    const view = render({ allowUserQuestions: true, clients: { chat: { temperature: 0.5 } } });
    const item = view.get('item-gpt-5');
    expect(item.hasAttribute('data-hpd-model-picker-item')).toBe(true);
    expect(item.getAttribute('aria-pressed')).toBe('false');

    item.click();
    flushSync();

    expect(view.runConfig()).toEqual({
      allowUserQuestions: true,
      clients: { chat: { temperature: 0.5, provider: openai, modelName: 'gpt-5' } },
    });
    expect(item.getAttribute('aria-pressed')).toBe('true');
    expect(item.hasAttribute('data-selected')).toBe(true);
    expect(view.get('item-claude-opus-5-5').hasAttribute('data-selected')).toBe(false);
    view.destroy();
  });

  it('marks the item the bound run config already selects', () => {
    const view = render({ clients: { chat: { provider: { key: 'anthropic', backend: null }, modelName: 'claude-opus-5-5' } } });
    expect(view.get('item-claude-opus-5-5').hasAttribute('data-selected')).toBe(true);
    expect(view.get('root').hasAttribute('data-empty')).toBe(false);
    view.destroy();
  });

  it('sets and clears a setting through the app control', () => {
    const view = render();
    const input = view.get('temperature') as HTMLInputElement;
    expect(input.getAttribute('data-key')).toBe('temperature');
    expect(input.hasAttribute('data-set')).toBe(false);

    input.value = '0.7';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    expect(view.runConfig()).toEqual({ clients: { chat: { temperature: 0.7 } } });
    expect(input.hasAttribute('data-set')).toBe(true);

    view.get('reasoning-high').click();
    flushSync();
    expect(view.runConfig()?.clients?.chat?.reasoning).toEqual({ effort: 'high' });

    input.value = '';
    input.dispatchEvent(new Event('input', { bubbles: true }));
    flushSync();
    expect(view.runConfig()).toEqual({ clients: { chat: { reasoning: { effort: 'high' } } } });
    view.destroy();
  });

  it('clears the chat back to the agent default', () => {
    const view = render({ seed: 1, clients: { chat: { modelName: 'gpt-5' } } } as AgentRunConfig);
    const clear = view.get('clear');
    expect(clear.hasAttribute('data-empty')).toBe(false);

    clear.click();
    flushSync();

    expect(view.runConfig()).toEqual({ seed: 1 });
    expect(clear.hasAttribute('data-empty')).toBe(true);
    expect(view.get('root').hasAttribute('data-empty')).toBe(true);
    view.destroy();
  });
});
