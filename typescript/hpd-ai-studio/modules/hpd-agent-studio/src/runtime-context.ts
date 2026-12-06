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

export function installAgentStudioRuntime(value: AgentStudioRuntimeContext): () => void {
  if (active !== null) throw new Error("Agent Studio already has an active principal generation.");
  active = value;
  return () => {
    if (active === value) active = null;
  };
}

export function requireAgentStudioRuntime(): AgentStudioRuntimeContext {
  if (active === null) throw new Error("Agent Studio generated-client authority is unavailable.");
  return active;
}
