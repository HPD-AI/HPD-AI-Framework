import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { createStudioModuleApiBinding } from './shell-runtime.ts';

describe('Studio module API binding', () => {
  const original = globalThis.location;
  beforeEach(() => Object.defineProperty(globalThis, 'location', {
    configurable: true, value: { href: 'https://studio.example/studio/', origin: 'https://studio.example' } }));
  afterEach(() => Object.defineProperty(globalThis, 'location', { configurable: true, value: original }));

  function bind() {
    const calls: Array<{ url: string; method: string; purpose: string }> = [];
    const authentication = { authorize: async (url: URL, init: RequestInit, purpose: string) => {
      calls.push({ url: url.href, method: init.method ?? 'GET', purpose }); return new Response('{}'); } };
    return { calls, api: createStudioModuleApiBinding(authentication as never, { apiId: 'hpd-agent', basePath: '/api/hpd' }) };
  }

  it('resolves the base URL on the Studio origin', () => {
    expect(bind().api.baseUrl).toBe('https://studio.example/api/hpd');
  });

  it('authorizes reads for observation and other methods for command execution', async () => {
    const { api, calls } = bind();
    await api.fetch('https://studio.example/api/hpd/sessions/s/threads/main/state');
    await api.fetch('https://studio.example/api/hpd/agents/a/sessions/s/threads/main/inputs', { method: 'POST', body: '{}' });
    expect(calls).toEqual([
      { url: 'https://studio.example/api/hpd/sessions/s/threads/main/state', method: 'GET', purpose: 'observation' },
      { url: 'https://studio.example/api/hpd/agents/a/sessions/s/threads/main/inputs', method: 'POST', purpose: 'commandExecution' },
    ]);
  });

  it('rejects URLs outside the API base path or the Studio origin', async () => {
    const { api, calls } = bind();
    await expect(api.fetch('https://studio.example/studio/base/studio/bootstrap')).rejects.toThrow('base.studio.moduleApiOutOfScope');
    await expect(api.fetch('https://studio.example/api/hpdx/agents')).rejects.toThrow('base.studio.moduleApiOutOfScope');
    await expect(api.fetch('https://elsewhere.example/api/hpd/agents')).rejects.toThrow('base.studio.moduleApiOutOfScope');
    expect(calls).toEqual([]);
  });
});
