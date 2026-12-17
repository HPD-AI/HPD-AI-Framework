import type { AgentRunConfig, ChatClientConfig } from './generated/models.js';

export type RunChatClientConfig = NonNullable<NonNullable<AgentRunConfig['clients']>['chat']>;

/**
 * Creates a generated Chat client configuration fragment for one provider: an agent definition's ChatClientConfig,
 * or, with the type argument RunChatClientConfig, the run override shape for AgentRunConfig.clients.chat.
 */
export function model(
  provider: string,
  modelName: string,
  options?: Omit<ChatClientConfig, 'provider' | 'modelName'>,
): ChatClientConfig;
export function model<T extends RunChatClientConfig>(
  provider: string,
  modelName: string,
  options?: Omit<T, 'provider' | 'modelName'>,
): T;
export function model(
  provider: string,
  modelName: string,
  options: object = {},
): ChatClientConfig | RunChatClientConfig {
  const normalizedProvider = provider.trim();
  const normalizedModel = modelName.trim();
  if (normalizedProvider.length === 0)
    throw new TypeError('provider must be a non-empty string');
  if (normalizedModel.length === 0)
    throw new TypeError('modelName must be a non-empty string');

  return {
    ...options,
    provider: { key: normalizedProvider },
    modelName: normalizedModel,
  } as ChatClientConfig | RunChatClientConfig;
}
