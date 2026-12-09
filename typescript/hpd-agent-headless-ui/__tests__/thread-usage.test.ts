import { describe, expect, it } from 'vitest';
import { EventTypes } from '@hpd-research/hpd-agent-client';
import {
  createThreadProjection, createThreadUsageExtension, estimateUsageCost, getThreadUsageTotal, getTurnUsage, usageTokens,
} from '../src/thread/index.js';

const op = (providerKey: string, modelId: string, input: number, output: number, cached = 0) => ({
  sourceEventId: 'e', messageTurnId: 't', threadSequenceNumber: 1, operationId: `${modelId}:${input}`, attempt: 1,
  operationKind: 0, family: 0, outcome: 0, providerKey, modelId,
  usage: { inputTokenCount: input, outputTokenCount: output, totalTokenCount: input + output, cachedInputTokenCount: cached },
});

const finished = (turnId: string, operations: unknown[]) =>
  ({ type: EventTypes.MESSAGE_TURN_FINISHED, messageTurnId: turnId, conversationId: 'c', usage: { operations } }) as never;

describe('thread usage extension', () => {
  it('keeps each turn by model and adds the thread up', () => {
    const projection = createThreadProjection({ extensions: [createThreadUsageExtension()] });
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', conversationId: 'c', agentName: 'A' });
    projection.project(finished('turn1', [op('openai', 'gpt', 1000, 100), op('openai', 'gpt', 1200, 50, 1000)]));
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn2', conversationId: 'c', agentName: 'A' });
    projection.project(finished('turn2', [op('anthropic', 'claude', 500, 20)]));

    const turn = getTurnUsage(projection.getSnapshot(), 'turn1')!;
    expect(turn.models).toEqual([expect.objectContaining({ modelId: 'gpt', calls: 2, usage: expect.objectContaining({ inputTokenCount: 2200, outputTokenCount: 150, cachedInputTokenCount: 1000 }) })]);
    expect(usageTokens(turn.usage)).toBe(2350);

    const total = getThreadUsageTotal(projection.getSnapshot())!;
    expect(total.turns).toBe(2);
    expect(usageTokens(total.usage)).toBe(2870);
    expect(total.models.map((model) => model.modelId)).toEqual(['gpt', 'claude']);
  });

  it('counts a replayed turn once', () => {
    const projection = createThreadProjection({ extensions: [createThreadUsageExtension()] });
    projection.project(finished('turn1', [op('openai', 'gpt', 1000, 100)]));
    projection.project(finished('turn1', [op('openai', 'gpt', 1000, 100)]), { phase: 'replay' });
    expect(usageTokens(getThreadUsageTotal(projection.getSnapshot())!.usage)).toBe(1100);
  });

  it('prices cached input at the cache rate and says when a model had no price', () => {
    const models = [
      { providerKey: 'openai', modelId: 'gpt', calls: 1, usage: { inputTokenCount: 1_000_000, cachedInputTokenCount: 500_000, outputTokenCount: 100_000 } },
      { providerKey: 'local', modelId: 'llama', calls: 1, usage: { inputTokenCount: 10, outputTokenCount: 10 } },
    ];
    const cost = estimateUsageCost(models, (provider) => (provider === 'openai' ? { input: 2, output: 8, cacheRead: 0.5 } : null))!;
    expect(cost.usd).toBeCloseTo(0.5 * 2 + 0.5 * 0.5 + 0.1 * 8);
    expect(cost.complete).toBe(false);
    expect(estimateUsageCost(models, () => null)).toBeNull();
  });
});

describe('last call', () => {
  it('is the turn’s final model call, the context the model saw last', () => {
    const projection = createThreadProjection({ extensions: [createThreadUsageExtension()] });
    projection.project(finished('turn1', [op('openai', 'gpt', 1000, 100), op('openai', 'gpt', 1400, 30)]));
    const turn = getTurnUsage(projection.getSnapshot(), 'turn1')!;
    expect(turn.calls).toBe(2);
    expect(turn.lastCall.usage.inputTokenCount).toBe(1400);
  });
});
