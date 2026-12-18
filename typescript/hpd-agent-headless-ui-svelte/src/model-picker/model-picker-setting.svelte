<svelte:options runes={true} />

<script lang="ts" generics="K extends keyof ChatClientSettings">
  import type { ChatClientSettings } from '@hpd-research/hpd-agent-client';
  import { getModelPickerRootContext } from './context.js';
  import { createModelPickerSettingElementProps } from './props.js';
  import type { ModelPickerSettingProps } from './types.js';

  let {
    children,
    key,
  }: ModelPickerSettingProps<K> = $props();

  const root = getModelPickerRootContext();
  const value = $derived(root.getChat()?.[key] ?? undefined);
  const elementProps = $derived(createModelPickerSettingElementProps({ key, set: value !== undefined }));

  function set(next: ChatClientSettings[K]): void {
    root.patchChat({ [key]: next } as ChatClientSettings);
  }

  function clear(): void {
    root.patchChat({ [key]: undefined } as ChatClientSettings);
  }
</script>

{@render children({ clear, key, props: elementProps, set, value })}
