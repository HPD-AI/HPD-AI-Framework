import { getContext, setContext } from 'svelte';
import type { RunChatClientConfig } from '@hpd-research/hpd-agent-client';
import type { ModelPickerActions } from './types.js';

const rootKey = Symbol('hpd-model-picker-root');

export interface ModelPickerRootContext extends ModelPickerActions {
  getChat(): RunChatClientConfig | undefined;
}

export function setModelPickerRootContext(context: ModelPickerRootContext): void {
  setContext(rootKey, context);
}

export function getModelPickerRootContext(): ModelPickerRootContext {
  const context = getContext<ModelPickerRootContext | undefined>(rootKey);
  if (!context) {
    throw new Error('Model picker primitives must be used inside ModelPickerRoot.');
  }
  return context;
}
