import { describe, expect, it } from 'vitest';
import { studioOutwardResourceChecksum, validateStudioOutwardResource } from '@hpd-research/hpd-studio-core';

describe('Studio resource authority vectors', () => {
  it.each([
    [{ kind: 'agent', applicationId: 'hpd.studio.demo', agentId: 'support-agent' },
      '665ae033ca59766e3cdde4c8a3c7fc93b04327b93c57426379c234ecdaac48ae'],
    [{ kind: 'agentSession', applicationId: 'hpd.studio.demo', sessionId: 'session-ops-1042' },
      '392362cca9cbc0823ed810cbfd608be2c502bf57d7b2f979e52f4b4ca055401f'],
    [{ kind: 'toolHarness', applicationId: 'hpd.studio.demo', harnessId: 'support-harness' },
      '282f98d03b15990464193451d084567f714a8407a181303f6d7e601bde0427bb']
  ] as const)('matches the server-issued %s authority', (resource, checksum) => {
    expect(studioOutwardResourceChecksum(resource as never)).toBe(checksum);
    expect(validateStudioOutwardResource({ ...resource, authorityChecksum: checksum } as never).kind).toBe(resource.kind);
  });
});
