<script lang="ts">
  import type { AgentRunConfig, ChatClientSettings } from '@hpd-research/hpd-agent-client';
  import {
    ModelPickerClear,
    ModelPickerItem,
    ModelPickerRoot,
    ModelPickerSetting,
  } from '../../src/index.js';

  let {
    initial,
    items,
  }: {
    initial?: AgentRunConfig;
    items: ChatClientSettings[];
  } = $props();

  // svelte-ignore state_referenced_locally
  let runConfig = $state<AgentRunConfig | undefined>(initial);
</script>

<ModelPickerRoot bind:runConfig data-testid="root">
  {#each items as value (JSON.stringify(value))}
    <ModelPickerItem {value} data-testid={`item-${value.modelName}`} />
  {/each}
  <ModelPickerSetting key="temperature">
    {#snippet children({ props, set, clear, value })}
      <input
        {...props}
        data-testid="temperature"
        type="number"
        value={value ?? ''}
        oninput={(event) => {
          const text = event.currentTarget.value;
          if (text === '') clear();
          else set(Number(text));
        }}
      />
    {/snippet}
  </ModelPickerSetting>
  <ModelPickerSetting key="reasoning">
    {#snippet children({ props, set, value })}
      <button {...props} data-testid="reasoning-high" onclick={() => set({ effort: 'high' })}>
        {value?.effort ?? 'none'}
      </button>
    {/snippet}
  </ModelPickerSetting>
  <ModelPickerClear data-testid="clear" />
</ModelPickerRoot>
<output data-testid="run-config">{JSON.stringify(runConfig ?? null)}</output>
