<svelte:options runes={true} />

<script lang="ts">
  import {
    getChatClientConfig,
    patchChatClientConfig,
    setChatClientConfig,
  } from '@hpd-research/hpd-agent-headless-ui';
  import type { RunChatClientConfig } from '@hpd-research/hpd-agent-client';
  import { setModelPickerRootContext } from './context.js';
  import { createModelPickerRootElementProps } from './props.js';
  import type { ModelPickerRootProps } from './types.js';

  let {
    children,
    runConfig = $bindable(),
    ...restProps
  }: ModelPickerRootProps = $props();

  const chat = $derived(getChatClientConfig(runConfig));
  const elementProps = $derived(createModelPickerRootElementProps({ empty: !chat, restProps }));

  function patchChat(patch: RunChatClientConfig): void {
    runConfig = patchChatClientConfig(runConfig, patch);
  }

  function setChat(next: RunChatClientConfig | undefined): void {
    runConfig = setChatClientConfig(runConfig, next);
  }

  setModelPickerRootContext({
    getChat: () => chat,
    patchChat,
    setChat,
  });
</script>

<div {...elementProps}>
  {@render children?.({ chat, patchChat, props: elementProps, runConfig, setChat })}
</div>
