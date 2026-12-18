<script lang="ts">
  import type { AgentRunConfig, ChatClientSettings, ProviderReference } from '@hpd-research/hpd-agent-client';
  import {
    ModelPickerClear,
    ModelPickerItem,
    ModelPickerRoot,
    ModelPickerSetting,
  } from '../src/index.js';

  type RenderMode = 'default' | 'children';
  type Layout = 'list' | 'columns';

  let {
    layout = 'columns',
    renderMode = 'children',
  }: {
    layout?: Layout;
    renderMode?: RenderMode;
  } = $props();

  // App-owned catalog: the primitive never sees this shape.
  const providers: { label: string; reference: ProviderReference; models: { name: string; reasoning: boolean }[] }[] = [
    {
      label: 'OpenAI',
      reference: { key: 'openai', authentication: { type: 'api-key', secretKey: 'OpenAI:ApiKey' } },
      models: [{ name: 'gpt-5', reasoning: true }, { name: 'gpt-5-mini', reasoning: true }],
    },
    {
      label: 'Anthropic',
      reference: { key: 'anthropic' },
      models: [{ name: 'claude-opus-5-5', reasoning: true }, { name: 'claude-haiku-5-5', reasoning: false }],
    },
  ];
  const efforts = [['Low', 'low'], ['Medium', 'medium'], ['High', 'high']] as const;

  let runConfig = $state<AgentRunConfig | undefined>({ allowUserQuestions: true });
  let providerKey = $state('openai');
  const provider = $derived(providers.find((entry) => entry.reference.key === providerKey) ?? providers[0]);

  function value(reference: ProviderReference, modelName: string): ChatClientSettings {
    return { provider: reference, modelName };
  }
</script>

<div style="display: grid; gap: 1rem; font: 14px system-ui; max-width: 40rem;">
  <ModelPickerRoot bind:runConfig style="display: grid; gap: 0.75rem;">
    {#if layout === 'list'}
      <div style="display: grid; gap: 0.25rem;">
        {#each providers as entry (entry.reference.key)}
          {#each entry.models as model (model.name)}
            {#if renderMode === 'default'}
              <ModelPickerItem value={value(entry.reference, model.name)} />
            {:else}
              <ModelPickerItem value={value(entry.reference, model.name)}>
                {#snippet children({ props, selected })}
                  <button {...props} style:font-weight={selected ? '600' : '400'} style="text-align: left;">
                    {entry.label} · {model.name}{selected ? ' ✓' : ''}
                  </button>
                {/snippet}
              </ModelPickerItem>
            {/if}
          {/each}
        {/each}
      </div>
    {:else}
      <div style="display: grid; grid-template-columns: 10rem 1fr; gap: 1rem;">
        <div style="display: grid; gap: 0.25rem; align-content: start;">
          {#each providers as entry (entry.reference.key)}
            <button type="button" aria-pressed={providerKey === entry.reference.key} onclick={() => (providerKey = entry.reference.key)}>
              {entry.label}
            </button>
          {/each}
        </div>
        <div style="display: grid; gap: 0.25rem; align-content: start;">
          {#each provider.models as model (model.name)}
            {#if renderMode === 'default'}
              <ModelPickerItem value={value(provider.reference, model.name)} />
            {:else}
              <ModelPickerItem value={value(provider.reference, model.name)}>
                {#snippet children({ props, selected })}
                  <button {...props} style="text-align: left;">
                    {selected ? '●' : '○'} {model.name}
                    {#if model.reasoning}<small> reasoning</small>{/if}
                  </button>
                {/snippet}
              </ModelPickerItem>
            {/if}
          {/each}
        </div>
      </div>
    {/if}

    <div style="display: flex; gap: 0.75rem; align-items: center; flex-wrap: wrap;">
      <ModelPickerSetting key="reasoning">
        {#snippet children({ props, set, clear, value: reasoning })}
          <select
            {...props}
            value={reasoning?.effort ?? ''}
            onchange={(event) => {
              const chosen = efforts.find(([, effort]) => effort === event.currentTarget.value);
              if (chosen) set({ effort: chosen[1] });
              else clear();
            }}
          >
            <option value="">Reasoning: default</option>
            {#each efforts as [label, effort] (effort)}
              <option value={effort}>Reasoning: {label}</option>
            {/each}
          </select>
        {/snippet}
      </ModelPickerSetting>
      <ModelPickerSetting key="temperature">
        {#snippet children({ props, set, clear, value: temperature })}
          <label {...props}>
            Temperature
            <input
              type="range"
              min="0"
              max="2"
              step="0.1"
              value={temperature ?? 1}
              oninput={(event) => set(Number(event.currentTarget.value))}
            />
            <button type="button" onclick={clear}>Reset</button>
          </label>
        {/snippet}
      </ModelPickerSetting>
      <ModelPickerClear />
    </div>
  </ModelPickerRoot>

  <pre style="background: #f4f4f5; padding: 0.75rem; margin: 0;">runConfig = {JSON.stringify(runConfig ?? null, null, 2)}</pre>
</div>
