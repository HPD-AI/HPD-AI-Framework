<svelte:options runes={true} />

<script lang="ts" generics="K extends keyof RunChatClientConfig">
  import type { RunChatClientConfig } from '@hpd-research/hpd-agent-client';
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

  function set(next: RunChatClientConfig[K]): void {
    root.patchChat({ [key]: next } as RunChatClientConfig);
  }

  function clear(): void {
    root.patchChat({ [key]: undefined } as RunChatClientConfig);
  }
</script>

{@render children({ clear, key, props: elementProps, set, value })}
