# Model Picker DX

The model picker parts read and patch `runConfig.clients.chat`. They add no value type and no catalog: the run
config already says what a model choice is. Your app supplies the models, providers, grouping, search, labels and
the controls; the parts supply the patching, the selected state and `data-hpd-*` hooks.

## Wire It To The Composer

Bind the same `runConfig` the composer sends.

```svelte
<script lang="ts">
  import type { AgentRunConfig } from '@hpd-research/hpd-agent-client';
  import {
    ModelPickerClear,
    ModelPickerItem,
    ModelPickerRoot,
    ThreadComposer,
  } from '@hpd-research/hpd-agent-headless-ui-svelte';

  let runConfig = $state<AgentRunConfig>();
</script>

<ModelPickerRoot bind:runConfig>
  {#each models as model (model.id)}
    <ModelPickerItem value={{ provider: model.provider, modelName: model.name }}>
      {#snippet children({ props, selected })}
        <button {...props} class:active={selected}>{model.label}</button>
      {/snippet}
    </ModelPickerItem>
  {/each}
  <ModelPickerClear />
</ModelPickerRoot>

<ThreadComposer {thread} {runConfig} />
```

`models` is your own data: from models.dev, a server endpoint, or a hard-coded list. `provider` is a
`ProviderReference`; include `authentication` to pick a connection, such as
`{ type: 'oauth', accountId: 'work' }` or `{ type: 'api-key', secretKey: 'OpenAI:ApiKey' }`.

## Parts

| Part | Renders | Does |
| --- | --- | --- |
| `ModelPickerRoot bind:runConfig` | `div[data-hpd-model-picker-root]`, `data-empty` when no chat is set | Gives `chat`, `patchChat`, `setChat` to its snippet and to the other parts |
| `ModelPickerItem value` | `button[data-hpd-model-picker-item]`, `aria-pressed`, `data-selected` | Patches the chat with `value` on click; selected when the chat contains `value` |
| `ModelPickerSetting key` | nothing; spread `props` (`data-hpd-model-picker-setting`, `data-key`, `data-set`) on your control | Gives `value`, `set(value)`, `clear()` for one `ChatClientSettings` field |
| `ModelPickerClear` | `button[data-hpd-model-picker-clear]`, `data-empty` | Removes `clients.chat` so the agent's own model applies |

A `children` snippet on `ModelPickerItem` or `ModelPickerClear` replaces the button; spread `props` on your element.

## Settings

`ModelPickerSetting` knows no ranges or levels. Offer what the selected model supports.

```svelte
<ModelPickerSetting key="reasoning">
  {#snippet children({ props, value, set, clear })}
    <select {...props} value={value?.effort ?? ''}
      onchange={(e) => e.currentTarget.value === '' ? clear() : set({ effort: Number(e.currentTarget.value) })}>
      <option value="">Default</option>
      <option value="1">Low</option>
      <option value="2">Medium</option>
      <option value="3">High</option>
    </select>
  {/snippet}
</ModelPickerSetting>
```

`reasoning.effort` is numeric on the wire: None 0, Low 1, Medium 2, High 3, ExtraHigh 4.

## Rules

- Patching keeps every other run config field and every other `clients` entry.
- A patch field set to `undefined` or `null` removes it; an empty chat removes `clients.chat`.
- An item is selected when every field of its `value` equals the chat's (objects by value, `null` same as missing).
  A provider-only value such as `{ provider }` is selected for any model of that provider.
- Selecting a model keeps other settings. When the new model does not support one, patch it away yourself:
  `patchChat({ provider, modelName, reasoning: undefined })` from the root snippet, or give the item that `value`.

## Without Svelte

`@hpd-research/hpd-agent-headless-ui` exports the same logic as pure functions: `getChatClientConfig`,
`setChatClientConfig`, `patchChatClientConfig` and `chatClientConfigContains`.
