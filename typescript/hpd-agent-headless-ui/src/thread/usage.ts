import { EventTypes, type UsageDetails } from '@hpd-research/hpd-agent-client';
import type { AgentEvent, ThreadEventExtension, ThreadProjectionSnapshot } from './types.js';

export const THREAD_USAGE_EXTENSION_KEY = 'usage';

/** One model's share of a turn: every call the turn made to it, added up. */
export interface ThreadModelUsage {
  providerKey: string | null;
  modelId: string | null;
  /** Model calls counted, retries included. */
  calls: number;
  usage: UsageDetails;
}

/** What one turn used, from its finished (or failed) event. */
export interface ThreadTurnUsage {
  turnId: string;
  outcome: 'finished' | 'error';
  usage: UsageDetails;
  models: ThreadModelUsage[];
  /** Model calls in the turn, retries included. */
  calls: number;
  /**
   * The turn's last model call. Its input is the whole context the model was sent last, so it is the best measure of
   * how full the context window is after the turn.
   */
  lastCall: { providerKey: string | null; modelId: string | null; usage: UsageDetails };
}

export interface ThreadUsageState {
  /** By turn id. A turn replayed after a reload replaces itself, so totals never count it twice. */
  turns: Readonly<Record<string, ThreadTurnUsage>>;
  /** Turn ids in the order they finished. */
  order: readonly string[];
}

export interface ThreadUsageTotal {
  turns: number;
  usage: UsageDetails;
  models: ThreadModelUsage[];
}

interface UsageOperation {
  usage?: UsageDetails | null;
  providerKey?: string | null;
  modelId?: string | null;
}

interface TurnUsageEvent {
  type: string;
  messageTurnId: string;
  usage?: { operations?: readonly UsageOperation[] } | null;
}

/**
 * Keeps what each turn used, by model, from the turn's finished or failed event. Add it to a thread's projection
 * (`extensions: [createThreadUsageExtension()]`) and read it with `getThreadUsage`, `getTurnUsage` and
 * `getThreadUsageTotal`. It keeps counts only: pricing and display are the app's.
 */
export function createThreadUsageExtension(): ThreadEventExtension<ThreadUsageState> {
  return {
    key: THREAD_USAGE_EXTENSION_KEY,
    initialState: { turns: {}, order: [] },
    matches: (event: AgentEvent) =>
      event.type === EventTypes.MESSAGE_TURN_FINISHED || event.type === EventTypes.MESSAGE_TURN_ERROR,
    reduce(state, event) {
      const turn = readTurnUsage(event as unknown as TurnUsageEvent);
      if (!turn) return state;
      return {
        turns: { ...state.turns, [turn.turnId]: turn },
        order: state.order.includes(turn.turnId) ? state.order : [...state.order, turn.turnId],
      };
    },
  };
}

function readTurnUsage(event: TurnUsageEvent): ThreadTurnUsage | null {
  if (!event.messageTurnId) return null;
  const models: ThreadModelUsage[] = [];
  let total: UsageDetails = {};
  let calls = 0;
  let last: UsageOperation | null = null;
  for (const operation of event.usage?.operations ?? []) {
    if (!operation.usage) continue;
    total = addUsage(total, operation.usage);
    addModelUsage(models, operation.providerKey ?? null, operation.modelId ?? null, operation.usage, 1);
    calls += 1;
    last = operation;
  }
  if (!last?.usage) return null;
  return {
    turnId: event.messageTurnId,
    outcome: event.type === EventTypes.MESSAGE_TURN_ERROR ? 'error' : 'finished',
    usage: total,
    models,
    calls,
    lastCall: { providerKey: last.providerKey ?? null, modelId: last.modelId ?? null, usage: addUsage({}, last.usage) },
  };
}

function addModelUsage(models: ThreadModelUsage[], providerKey: string | null, modelId: string | null, usage: UsageDetails, calls: number): void {
  const existing = models.find((item) => item.providerKey === providerKey && item.modelId === modelId);
  if (existing) {
    existing.usage = addUsage(existing.usage, usage);
    existing.calls += calls;
  } else {
    models.push({ providerKey, modelId, calls, usage: addUsage({}, usage) });
  }
}

/** Adds two usages field by field; a field neither has stays absent rather than becoming 0. */
export function addUsage(left: UsageDetails, right: UsageDetails): UsageDetails {
  const sum = (a?: number | null, b?: number | null): number | undefined =>
    a == null && b == null ? undefined : (a ?? 0) + (b ?? 0);
  const result: UsageDetails = {};
  const fields = ['inputTokenCount', 'outputTokenCount', 'totalTokenCount', 'cachedInputTokenCount', 'reasoningTokenCount'] as const;
  for (const field of fields) {
    const value = sum(left[field], right[field]);
    if (value !== undefined) result[field] = value;
  }
  return result;
}

/** The tokens a usage stands for: its total, else input plus output. */
export function usageTokens(usage: UsageDetails): number {
  return usage.totalTokenCount ?? (usage.inputTokenCount ?? 0) + (usage.outputTokenCount ?? 0);
}

export function getThreadUsage(snapshot: ThreadProjectionSnapshot): ThreadUsageState | null {
  return (snapshot.extensions[THREAD_USAGE_EXTENSION_KEY] as ThreadUsageState | undefined) ?? null;
}

export function getTurnUsage(snapshot: ThreadProjectionSnapshot, turnId: string | null | undefined): ThreadTurnUsage | null {
  if (!turnId) return null;
  return getThreadUsage(snapshot)?.turns[turnId] ?? null;
}

/** Every turn's usage added up, with each model's share. */
export function getThreadUsageTotal(snapshot: ThreadProjectionSnapshot): ThreadUsageTotal | null {
  const state = getThreadUsage(snapshot);
  if (!state || state.order.length === 0) return null;
  let usage: UsageDetails = {};
  const models: ThreadModelUsage[] = [];
  for (const turnId of state.order) {
    const turn = state.turns[turnId];
    if (!turn) continue;
    usage = addUsage(usage, turn.usage);
    for (const model of turn.models) addModelUsage(models, model.providerKey, model.modelId, model.usage, model.calls);
  }
  return { turns: state.order.length, usage, models };
}

/** US dollars per million tokens. */
export interface ModelTokenPrice {
  input: number;
  output: number;
  cacheRead?: number | null;
}

export interface UsageCost {
  usd: number;
  /** False when some model had no price, so `usd` covers only the priced ones. */
  complete: boolean;
}

/**
 * Prices usage with per-million rates the app supplies. Cached input is priced at the cache rate when there is one;
 * reasoning tokens are taken to be counted in output, as providers report them. Null when no model had a price.
 */
export function estimateUsageCost(
  models: readonly ThreadModelUsage[],
  price: (providerKey: string | null, modelId: string | null) => ModelTokenPrice | null,
): UsageCost | null {
  let usd = 0;
  let priced = 0;
  for (const model of models) {
    const rate = price(model.providerKey, model.modelId);
    if (!rate) continue;
    priced += 1;
    const input = model.usage.inputTokenCount ?? 0;
    const cached = Math.min(model.usage.cachedInputTokenCount ?? 0, input);
    const cacheRate = rate.cacheRead ?? rate.input;
    usd += ((input - cached) * rate.input + cached * cacheRate + (model.usage.outputTokenCount ?? 0) * rate.output) / 1_000_000;
  }
  return priced === 0 ? null : { usd, complete: priced === models.length };
}
