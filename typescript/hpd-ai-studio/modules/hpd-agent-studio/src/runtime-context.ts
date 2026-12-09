import type { AgentClient } from "@hpd-research/hpd-agent-client";

export interface AgentStudioClient {
  readonly principalGeneration: string;
  listSessions(signal?: AbortSignal): Promise<unknown>;
  getSession(sessionId: string, signal?: AbortSignal): Promise<unknown>;
  listThreads(sessionId: string, signal?: AbortSignal): Promise<unknown>;
  getThread(sessionId: string, threadId: string, signal?: AbortSignal): Promise<unknown>;
  listExecutions(sessionId: string, threadId: string, signal?: AbortSignal): Promise<unknown>;
  getExecution(sessionId: string, threadId: string, executionId: string, signal?: AbortSignal): Promise<unknown>;
  observabilitySummary(signal?: AbortSignal): Promise<unknown>;
  queryMetrics(query?: Readonly<Record<string, string>>, signal?: AbortSignal): Promise<unknown>;
  listEvents(query?: Readonly<Record<string, string>>, signal?: AbortSignal): Promise<unknown>;
  getEventPayload(eventId: string, signal?: AbortSignal): Promise<unknown>;
  listTraces(query?: Readonly<Record<string, string>>, signal?: AbortSignal): Promise<unknown>;
  getTrace(traceId: string, signal?: AbortSignal): Promise<unknown>;
  /**
   * Where each provider's secrets come from (saved, environment, configuration, other, missing), how each signs
   * accounts in, and the signed-in accounts with their status; never values or tokens.
   */
  listProviderCredentials(signal?: AbortSignal): Promise<unknown>;
  /** One composed provider's models from models.dev: what each supports, its limits and price per million tokens. */
  listProviderModels(providerKey: string, signal?: AbortSignal): Promise<unknown>;
}

export interface AgentStudioRuntimeContext {
  readonly client: AgentStudioClient;
  /**
   * The public agent client over the host's agent API, called with the Studio session.
   * Null when the host does not map the agent API for Studio.
   */
  readonly agentClient: AgentClient | null;
  readonly applicationId: string;
  readonly principalGeneration: string;
  subscribeEvents(signal?: AbortSignal): AsyncIterable<unknown>;
}

let active: AgentStudioRuntimeContext | null = null;
let waiting: (() => void)[] = [];

/**
 * Studio renews its authority by activating the module again, about every half minute: the old generated client is
 * bound to a snapshot whose lease ends, and its lifecycle signal aborts. Pages outlive that, so they get a view that
 * always calls the runtime installed now. A read the renewal cut short runs once more on the new runtime.
 */
const maximumRenewals = 3;

export function installAgentStudioRuntime(value: AgentStudioRuntimeContext): () => void {
  if (active !== null) throw new Error("Agent Studio already has an active principal generation.");
  active = value;
  const resume = waiting;
  waiting = [];
  for (const wake of resume) wake();
  return () => {
    if (active === value) active = null;
  };
}

export function requireAgentStudioRuntime(): AgentStudioRuntimeContext {
  if (active === null) throw new Error("Agent Studio generated-client authority is unavailable.");
  return current;
}

const client = new Proxy(Object.freeze({}) as AgentStudioClient, {
  get(_, name) {
    if (name === "principalGeneration") return installed().client.principalGeneration;
    if (typeof name !== "string" || typeof (installed().client as unknown as Record<string, unknown>)[name] !== "function") return undefined;
    return (...args: unknown[]) => call(name, args);
  }
});

const current: AgentStudioRuntimeContext = Object.freeze({
  get client() { return client; },
  get agentClient() { return installed().agentClient; },
  get applicationId() { return installed().applicationId; },
  get principalGeneration() { return installed().principalGeneration; },
  subscribeEvents(signal?: AbortSignal) { return installed().subscribeEvents(signal); }
});

function installed(): AgentStudioRuntimeContext {
  if (active === null) throw new Error("Agent Studio generated-client authority is unavailable.");
  return active;
}

async function call(name: string, args: unknown[]): Promise<unknown> {
  const last = args[args.length - 1];
  const signal = last instanceof AbortSignal ? last : undefined;
  for (let renewal = 0; ; renewal++) {
    const runtime = await settled(signal);
    try {
      return await (runtime.client as unknown as Record<string, (...values: unknown[]) => Promise<unknown>>)[name](...args);
    } catch (error) {
      // Replaced while the read ran: the failure is the old lease's, not the read's.
      if (active === runtime || signal?.aborted || renewal >= maximumRenewals) throw error;
    }
  }
}

/** The installed runtime, or the next one when a renewal is between deactivating and activating. */
function settled(signal?: AbortSignal): Promise<AgentStudioRuntimeContext> {
  if (active !== null) return Promise.resolve(active);
  return new Promise((resolve, reject) => {
    if (signal?.aborted) { reject(signal.reason); return; }
    const wake = () => { signal?.removeEventListener("abort", stop); resolve(active!); };
    const stop = () => { waiting = waiting.filter(item => item !== wake); reject(signal!.reason); };
    signal?.addEventListener("abort", stop, { once: true });
    waiting.push(wake);
  });
}
