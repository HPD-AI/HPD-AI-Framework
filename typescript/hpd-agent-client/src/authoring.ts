import type { AgentRunConfig, ChatClientConfig } from './generated/models.js';

export type RunChatClientConfig = NonNullable<NonNullable<AgentRunConfig['clients']>['chat']>;

/** Creates a generated Chat client configuration fragment for one provider, for an agent definition's ChatClientConfig. */
export function model(
  provider: string,
  modelName: string,
  options: Omit<ChatClientConfig, 'provider' | 'modelName'> = {},
): ChatClientConfig {
  return { ...options, ...modelReference(provider, modelName) };
}

/** Creates the Chat client override for one run, the shape of AgentRunConfig.clients.chat. */
export function runModel(
  provider: string,
  modelName: string,
  options: Omit<RunChatClientConfig, 'provider' | 'modelName'> = {},
): RunChatClientConfig {
  return { ...options, ...modelReference(provider, modelName) };
}

function modelReference(provider: string, modelName: string) {
  const normalizedProvider = provider.trim();
  const normalizedModel = modelName.trim();
  if (normalizedProvider.length === 0)
    throw new TypeError('provider must be a non-empty string');
  if (normalizedModel.length === 0)
    throw new TypeError('modelName must be a non-empty string');
  return { provider: { key: normalizedProvider }, modelName: normalizedModel };
}
