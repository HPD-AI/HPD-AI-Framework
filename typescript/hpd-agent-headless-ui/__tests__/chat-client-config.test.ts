import { describe, expect, it } from 'vitest';
import type { AgentRunConfig } from '@hpd-research/hpd-agent-client';
import {
  chatClientConfigContains,
  getChatClientConfig,
  patchChatClientConfig,
  setChatClientConfig,
} from '../src/index.js';

const openai = { key: 'openai', authentication: { type: 'api-key', secretKey: 'OpenAI:ApiKey' } } as const;

describe('chat client config helpers', () => {
  it('patches the chat and keeps the rest of the run config', () => {
    const runConfig: AgentRunConfig = {
      allowUserQuestions: true,
      clients: { embeddings: { modelName: 'e' } as never, chat: { temperature: 0.2 } },
    };
    const next = patchChatClientConfig(runConfig, { provider: openai, modelName: 'gpt-5' });
    expect(next).toEqual({
      allowUserQuestions: true,
      clients: { embeddings: { modelName: 'e' }, chat: { temperature: 0.2, provider: openai, modelName: 'gpt-5' } },
    });
    expect(runConfig.clients?.chat).toEqual({ temperature: 0.2 });
  });

  it('removes fields patched with undefined or null, and empty containers', () => {
    const runConfig: AgentRunConfig = { clients: { chat: { modelName: 'm', temperature: 1 } } };
    expect(patchChatClientConfig(runConfig, { temperature: null })).toEqual({ clients: { chat: { modelName: 'm' } } });
    expect(patchChatClientConfig(runConfig, { modelName: undefined, temperature: undefined })).toEqual({});
  });

  it('sets and clears the chat', () => {
    expect(setChatClientConfig(undefined, { modelName: 'm' })).toEqual({ clients: { chat: { modelName: 'm' } } });
    expect(setChatClientConfig({ seed: 1, clients: { chat: { modelName: 'm' } } } as never, undefined)).toEqual({ seed: 1 });
    expect(getChatClientConfig(undefined)).toBeUndefined();
  });

  it('compares by value with null and missing alike', () => {
    const chat = { provider: { ...openai, backend: null }, modelName: 'gpt-5', reasoning: { effort: 'medium' } };
    expect(chatClientConfigContains(chat, { provider: openai, modelName: 'gpt-5' })).toBe(true);
    expect(chatClientConfigContains(chat, { provider: { key: 'openai' }, modelName: 'gpt-5' })).toBe(false);
    expect(chatClientConfigContains(chat, { modelName: 'gpt-4' })).toBe(false);
    expect(chatClientConfigContains(chat, { temperature: null })).toBe(true);
    expect(chatClientConfigContains(undefined, { modelName: 'gpt-5' })).toBe(false);
  });
});
