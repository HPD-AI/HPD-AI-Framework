import type { AgentRunConfig, RunChatClientConfig } from '@hpd-research/hpd-agent-client';

export type { RunChatClientConfig };

/** The run's chat client settings, or undefined when the run uses the agent's own. */
export function getChatClientConfig(runConfig: AgentRunConfig | undefined): RunChatClientConfig | undefined {
  return runConfig?.clients?.chat ?? undefined;
}

/** Replaces the run's chat client settings; undefined or an empty object removes them. Other fields are kept. */
export function setChatClientConfig(
  runConfig: AgentRunConfig | undefined,
  chat: RunChatClientConfig | undefined,
): AgentRunConfig {
  const { chat: _previous, ...otherClients } = runConfig?.clients ?? {};
  const clients = chat && Object.keys(chat).length > 0 ? { ...otherClients, chat } : otherClients;
  const { clients: _clients, ...rest } = runConfig ?? {};
  return Object.keys(clients).length > 0 ? { ...rest, clients } : rest;
}

/** Merges a patch into the run's chat client settings; a key set to undefined or null removes that field. */
export function patchChatClientConfig(
  runConfig: AgentRunConfig | undefined,
  patch: RunChatClientConfig,
): AgentRunConfig {
  const chat: Record<string, unknown> = { ...getChatClientConfig(runConfig) };
  for (const [key, value] of Object.entries(patch)) {
    if (value === undefined || value === null) delete chat[key];
    else chat[key] = value;
  }
  return setChatClientConfig(runConfig, chat as RunChatClientConfig);
}

/** True when every field of value equals the chat's, comparing objects by value; null and missing are the same. */
export function chatClientConfigContains(
  chat: RunChatClientConfig | undefined,
  value: RunChatClientConfig,
): boolean {
  const current = (chat ?? {}) as Record<string, unknown>;
  return Object.entries(value).every(([key, expected]) => sameValue(current[key], expected));
}

function sameValue(left: unknown, right: unknown): boolean {
  if (left === undefined || left === null) return right === undefined || right === null;
  if (right === undefined || right === null) return false;
  if (typeof left !== 'object' || typeof right !== 'object') return Object.is(left, right);
  if (Array.isArray(left) !== Array.isArray(right)) return false;
  const keys = new Set([...Object.keys(left), ...Object.keys(right)]);
  for (const key of keys) {
    if (!sameValue((left as Record<string, unknown>)[key], (right as Record<string, unknown>)[key])) return false;
  }
  return true;
}
