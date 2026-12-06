<svelte:options runes={true} />

<script lang="ts" generics="K extends keyof ChatClientConfig">
  import type { ChatClientConfig } from '@hpd-research/hpd-agent-client';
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

  function set(next: ChatClientConfig[K]): void {
    root.patchChat({ [key]: next } as ChatClientConfig);
  }

  function clear(): void {
    root.patchChat({ [key]: undefined } as ChatClientConfig);
  }
</script>

{@render children({ clear, key, props: elementProps, set, value })}
