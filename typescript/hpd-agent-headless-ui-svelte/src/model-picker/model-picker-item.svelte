<svelte:options runes={true} />

<script lang="ts">
  import { chatClientConfigContains } from '@hpd-research/hpd-agent-headless-ui';
  import { getModelPickerRootContext } from './context.js';
  import { createModelPickerItemElementProps } from './props.js';
  import type { ModelPickerItemProps } from './types.js';

  let {
    children,
    value,
    ...restProps
  }: ModelPickerItemProps = $props();

  const root = getModelPickerRootContext();
  const selected = $derived(chatClientConfigContains(root.getChat(), value));

  function select(): void {
    root.patchChat(value);
  }

  function handleClick(event: MouseEvent): void {
    event.preventDefault();
    select();
  }

  const elementProps = $derived(createModelPickerItemElementProps({
    onClick: handleClick,
    restProps,
    selected,
  }));
</script>

{#if children}
  {@render children({ props: elementProps, select, selected, value })}
{:else}
  <button {...elementProps}>{value.modelName ?? value.provider?.key}</button>
{/if}
