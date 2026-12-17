import type { Snippet } from 'svelte';
import type { SvelteHTMLElements } from 'svelte/elements';
import type { RunChatClientConfig } from '@hpd-research/hpd-agent-client';
import type { ThreadComposerRunConfig } from '../thread-composer/index.js';

type DivProps = Omit<SvelteHTMLElements['div'], 'children'>;
type ButtonProps = Omit<SvelteHTMLElements['button'], 'children' | 'value'>;

export interface ModelPickerRootElementProps extends DivProps {
  'data-hpd-model-picker-root': '';
  'data-empty'?: '';
}

export interface ModelPickerItemElementProps extends ButtonProps {
  'aria-pressed': boolean;
  'data-hpd-model-picker-item': '';
  'data-selected'?: '';
  type: 'button';
}

export interface ModelPickerSettingElementProps {
  'data-hpd-model-picker-setting': '';
  'data-key': string;
  'data-set'?: '';
}

export interface ModelPickerClearElementProps extends ButtonProps {
  'data-empty'?: '';
  'data-hpd-model-picker-clear': '';
  type: 'button';
}

export interface ModelPickerActions {
  patchChat(patch: RunChatClientConfig): void;
  setChat(chat: RunChatClientConfig | undefined): void;
}

export interface ModelPickerRootChildProps extends ModelPickerActions {
  chat: RunChatClientConfig | undefined;
  props: ModelPickerRootElementProps;
  runConfig: ThreadComposerRunConfig;
}

export interface ModelPickerRootProps extends DivProps {
  children?: Snippet<[ModelPickerRootChildProps]>;
  runConfig?: ThreadComposerRunConfig;
}

export interface ModelPickerItemChildProps {
  props: ModelPickerItemElementProps;
  select(): void;
  selected: boolean;
  value: RunChatClientConfig;
}

export interface ModelPickerItemProps extends ButtonProps {
  /** Replaces the button; spread `props` on your own element. */
  children?: Snippet<[ModelPickerItemChildProps]>;
  /** The chat fields this item sets, usually `{ provider, modelName }`. */
  value: RunChatClientConfig;
}

export interface ModelPickerSettingChildProps<K extends keyof RunChatClientConfig> {
  clear(): void;
  key: K;
  props: ModelPickerSettingElementProps;
  set(value: RunChatClientConfig[K]): void;
  value: RunChatClientConfig[K] | undefined;
}

export interface ModelPickerSettingProps<K extends keyof RunChatClientConfig> {
  children: Snippet<[ModelPickerSettingChildProps<K>]>;
  key: K;
}

export interface ModelPickerClearChildProps {
  clear(): void;
  empty: boolean;
  props: ModelPickerClearElementProps;
}

export interface ModelPickerClearProps extends ButtonProps {
  children?: Snippet<[ModelPickerClearChildProps]>;
}
