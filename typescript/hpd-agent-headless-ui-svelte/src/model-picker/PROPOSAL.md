# Model Picker

Status: proposed.

## Problem

A run picks its chat model through `runConfig.clients.chat` (`RunChatClientConfig`): the provider reference, the model
name, and settings such as `reasoning`, `temperature` and `maxOutputTokens`. Every app that lets a user choose a
model writes the same code to read that object, patch it without losing the rest of the run config, and mark which
choice is current.

The v1 `ModelSelector` (proposal 014) also took a provider list and rendered the choice. That made it a product:
it decided what a provider row is, how models are grouped and what settings exist.

## Principle

The run config already says everything a model choice is. The primitive adds no value type, no settings type and
no catalog. It reads and patches the bound `runConfig.clients.chat`, the way `ComposerTrigger` patches `runConfig`
without knowing what a command means.

The app owns everything else: where models come from, providers, connections, grouping, search, filters, labels,
status, which settings a model supports and their ranges, and the layout (popover, page, two columns, a TUI-like list).

## Parts

- `ModelPickerRoot bind:runConfig`: holds the context. Renders a `div` with `data-hpd-model-picker-root`, or only
  its snippet. Root snippet and context give `chat`, `setChat(chat | undefined)` and `patchChat(patch)`.
- `ModelPickerItem value`: `value` is a `RunChatClientConfig` patch, usually `{ provider, modelName }`. A button with
  `data-hpd-model-picker-item`, `aria-pressed` and `data-selected` when the current chat contains `value`. Clicking
  patches the chat with `value`. The snippet gets `selected`, `select()` and the element props.
- `ModelPickerSetting key`: one `RunChatClientConfig` field (`temperature`, `reasoning`, `maxOutputTokens`, ...).
  Renderless: the snippet gets `value`, `set(value)`, `clear()` and `props` (`data-hpd-model-picker-setting`,
  `data-key`, `data-set`) to spread on the app's own control.
- `ModelPickerClear`: a button with `data-hpd-model-picker-clear` and `data-empty` that removes `clients.chat`, so
  the agent's configured model applies again.

## Rules

- Patching keeps every other run config field and every other `clients` entry.
- A patch key set to `undefined` or `null` removes that field. An empty chat removes `clients.chat`; an empty
  `clients` removes `clients`.
- "Contains" compares each key of `value` with the chat by value (`provider` deeply), treating `null` and a missing
  field as the same.
- Selecting does not reset other settings: the app knows what the new model supports and patches or calls
  `setChat` itself.

## Core

`@hpd-research/hpd-agent-headless-ui` gets pure helpers in `src/run-config/`: `getChatClientConfig`,
`setChatClientConfig`, `patchChatClientConfig` and `chatClientConfigContains`. They are framework-neutral and
work on `AgentRunConfig` and `RunChatClientConfig` from the client.

## Not included

Model catalogs, models.dev, provider lists, connections, sign-in, capability checks, clamping, keyboard list
navigation and open/close state. Apps compose those with their own code or other primitives.
