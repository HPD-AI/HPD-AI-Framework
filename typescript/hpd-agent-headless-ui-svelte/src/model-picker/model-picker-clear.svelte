<svelte:options runes={true} />

<script lang="ts">
  import { getModelPickerRootContext } from './context.js';
  import { createModelPickerClearElementProps } from './props.js';
  import type { ModelPickerClearProps } from './types.js';

  let {
    children,
    ...restProps
  }: ModelPickerClearProps = $props();

  const root = getModelPickerRootContext();
  const empty = $derived(!root.getChat());

  function clear(): void {
    root.setChat(undefined);
  }

  function handleClick(event: MouseEvent): void {
    event.preventDefault();
    clear();
  }

  const elementProps = $derived(createModelPickerClearElementProps({
    empty,
    onClick: handleClick,
    restProps,
  }));
</script>

{#if children}
  {@render children({ clear, empty, props: elementProps })}
{:else}
  <button {...elementProps}>Default model</button>
{/if}
