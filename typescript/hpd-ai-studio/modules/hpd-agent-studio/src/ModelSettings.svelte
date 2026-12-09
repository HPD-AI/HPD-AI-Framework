<script lang="ts">
  import { StudioChipGroup } from "@hpd-research/hpd-studio-design";
  import { isChatModel, readProviderModels, type ProviderModel } from "./provider-setup.ts";
  import {
    hasSettings, moreCount, reasoningLevels, reasoningOutputLevels, settingsLabel, settingsSurface,
    type ModelSettingsSurface, type ReasoningLevel, type ReasoningOutputLevel, type RunModelSettings
  } from "./model-settings.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  interface Props {
    /** The model the run talks to: the one picked for runs, else the agent's own. */
    providerKey: string;
    modelId: string;
    value: RunModelSettings;
    onchange: (value: RunModelSettings) => void;
    /** What the catalog says about the model, once read: reasoning is sent only to a model that reasons. */
    onsurface?: (surface: ModelSettingsSurface) => void;
  }

  let { providerKey, modelId, value, onchange, onsurface }: Props = $props();
  const runtime = requireAgentStudioRuntime();

  type NumberKey = "temperature" | "maxOutputTokens" | "topP" | "topK" | "frequencyPenalty" | "presencePenalty" | "seed";

  let open = $state(false);
  // svelte-ignore state_referenced_locally
  let moreOpen = $state(moreCount(value) > 0);
  let stopDraft = $state("");
  let root = $state<HTMLElement | null>(null);
  let trigger = $state<HTMLButtonElement | null>(null);
  let catalogs = $state<Record<string, readonly ProviderModel[] | null>>({});

  // The model's catalog entry. A model the catalog doesn't list is taken to reason, so nothing is hidden.
  const model = $derived((catalogs[providerKey] ?? []).find(item => item.id === modelId) ?? null);
  const surface = $derived(settingsSurface(model));
  $effect(() => { onsurface?.(surface); });
  const label = $derived(settingsLabel(surface.reasoning ? value : { ...value, reasoning: undefined, reasoningOutput: undefined }));

  $effect(() => {
    const key = providerKey;
    if (!key || key in catalogs) return;
    const controller = new AbortController();
    runtime.client.listProviderModels(key, controller.signal)
      .then(result => { catalogs = { ...catalogs, [key]: readProviderModels(result).models.filter(isChatModel) }; })
      .catch(() => { if (!controller.signal.aborted) catalogs = { ...catalogs, [key]: null }; });
    return () => controller.abort();
  });

  function set(next: Partial<RunModelSettings>): void {
    const merged = Object.fromEntries(Object.entries({ ...value, ...next }).filter(([, entry]) => entry !== undefined));
    onchange(merged as RunModelSettings);
  }

  /** Commits a typed number when it is in range; an empty field clears it back to the default. */
  function setNumber(key: NumberKey, raw: string, min: number, max: number | null, integer: boolean): void {
    if (raw.trim() === "") return set({ [key]: undefined });
    const parsed = Number(raw);
    if (!Number.isFinite(parsed) || (integer && !Number.isInteger(parsed)) || parsed < min || (max !== null && parsed > max)) return;
    set({ [key]: parsed });
  }

  function addStop(): void {
    const stop = stopDraft;
    if (!stop || value.stopSequences?.includes(stop)) return;
    set({ stopSequences: [...(value.stopSequences ?? []), stop] });
    stopDraft = "";
  }

  function removeStop(stop: string): void {
    const rest = (value.stopSequences ?? []).filter(item => item !== stop);
    set({ stopSequences: rest.length > 0 ? rest : undefined });
  }

  function close(returnFocus = true): void {
    open = false;
    if (returnFocus) trigger?.focus();
  }

  $effect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => { if (root && !root.contains(event.target as Node)) close(false); };
    document.addEventListener("pointerdown", outside, true);
    return () => document.removeEventListener("pointerdown", outside, true);
  });
</script>

{#snippet numberField(key: NumberKey, title: string, hint: string, min: number, max: number | null, step: string, integer: boolean, placeholder = "Default")}
  <label class="grid min-w-0 gap-1">
    <span class="text-body-sm font-semibold">{title}</span>
    <input class="studio-input w-full" type="number" min={min} max={max ?? undefined} {step} inputmode={integer ? "numeric" : "decimal"} {placeholder}
      value={value[key] ?? ""} onchange={event => setNumber(key, event.currentTarget.value, min, max, integer)} />
    {#if hint}<span class="text-meta text-studio-muted">{hint}</span>{/if}
  </label>
{/snippet}

<div class="relative inline-flex min-w-0" bind:this={root}>
  <button bind:this={trigger} type="button" aria-haspopup="dialog" aria-expanded={open}
    title="Chat settings for this chat's runs"
    class="studio-focus-ring inline-flex min-w-0 max-w-[16rem] items-center gap-1 rounded-studio-sm border px-2 py-0.5 text-meta hover:bg-studio-panel-soft {label ? 'border-studio-accent bg-studio-accent-soft text-studio-ink' : 'border-studio-line bg-studio-panel text-studio-muted'}"
    onclick={() => (open ? close() : (open = true))}>
    <svg viewBox="0 0 16 16" class="size-3 shrink-0" fill="none" stroke="currentColor" stroke-width="1.6" aria-hidden="true"><path d="M2.5 4.5h6M11.5 4.5h2M2.5 11.5h2M7.5 11.5h6" /><circle cx="10" cy="4.5" r="1.5" /><circle cx="6" cy="11.5" r="1.5" /></svg>
    <span class="studio-truncate">{label || "Settings"}</span>
  </button>
  {#if open}
    <div role="dialog" aria-label="Chat settings" tabindex="-1" onkeydown={event => { if (event.key === "Escape") { event.preventDefault(); close(); } }}
      class="absolute bottom-full left-0 z-30 mb-2 grid max-h-[min(36rem,70vh)] w-[min(24rem,calc(100vw-2rem))] gap-3 overflow-y-auto rounded-studio border border-studio-line bg-studio-panel-raised p-3 text-studio-ink shadow-lg">
      <p class="text-meta text-studio-muted"><span class="font-mono text-studio-ink">{modelId}</span>{#if !surface.known && catalogs[providerKey] !== undefined} · not in the catalog{/if}</p>

      {#if surface.reasoning}
        <div class="grid gap-1.5">
          <span class="text-body-sm font-semibold">Reasoning</span>
          <StudioChipGroup label="Reasoning effort" value={value.reasoning ? [value.reasoning] : []}
            onchange={(next: ReasoningLevel[]) => set({ reasoning: next[0] })} items={reasoningLevels} />
          {#if !value.reasoning}<span class="text-meta text-studio-muted">None chosen: the model's default.</span>{/if}
        </div>
      {/if}

      <div class="grid grid-cols-2 gap-2.5">
        {@render numberField("temperature", "Temperature", surface.temperature ? "0 to 2" : "The catalog says this model may not take it.", 0, 2, "0.1", false)}
        {@render numberField("maxOutputTokens", "Max output", surface.outputLimit ? `Up to ${surface.outputLimit.toLocaleString()}` : "", 1, surface.outputLimit, "1", true)}
      </div>

      <div class="grid gap-2.5 border-t border-studio-line pt-2.5">
        <button type="button" class="studio-focus-ring flex items-center gap-1.5 text-left text-body-sm font-semibold" aria-expanded={moreOpen} onclick={() => (moreOpen = !moreOpen)}>
          <svg viewBox="0 0 16 16" class="size-3 shrink-0 transition-transform {moreOpen ? 'rotate-90' : ''}" fill="none" stroke="currentColor" stroke-width="1.6" aria-hidden="true"><path d="m6 4 4 4-4 4" /></svg>
          More
          {#if !moreOpen}<span class="font-normal text-studio-muted">{moreCount(value) > 0 ? `${moreCount(value)} set` : "top P, penalties, seed, stop"}</span>{/if}
        </button>
        {#if moreOpen}
          <p class="studio-status studio-status-warning text-meta">Not every model accepts these. A rejected one fails the run with the provider's error.</p>
          {#if surface.reasoning}
            <div class="grid gap-1.5">
              <span class="text-body-sm font-semibold">Reasoning output</span>
              <StudioChipGroup label="Reasoning output" value={value.reasoningOutput ? [value.reasoningOutput] : []}
                onchange={(next: ReasoningOutputLevel[]) => set({ reasoningOutput: next[0] })} items={reasoningOutputLevels} />
            </div>
          {/if}
          <div class="grid grid-cols-2 gap-2.5">
            {@render numberField("topP", "Top P", "0 to 1", 0, 1, "0.05", false)}
            {@render numberField("topK", "Top K", "", 1, null, "1", true)}
            {@render numberField("frequencyPenalty", "Frequency penalty", "−2 to 2", -2, 2, "0.1", false)}
            {@render numberField("presencePenalty", "Presence penalty", "−2 to 2", -2, 2, "0.1", false)}
            {@render numberField("seed", "Seed", "", Number.MIN_SAFE_INTEGER, Number.MAX_SAFE_INTEGER, "1", true, "Random")}
          </div>
          <div class="grid gap-1.5">
            <span class="text-body-sm font-semibold">Stop sequences</span>
            {#if value.stopSequences?.length}
              <div class="flex flex-wrap gap-1.5">
                {#each value.stopSequences as stop (stop)}
                  <span class="inline-flex items-center gap-1 rounded-studio-sm border border-studio-line px-1.5 font-mono text-meta">
                    {JSON.stringify(stop).slice(1, -1)}
                    <button type="button" class="studio-focus-ring text-studio-muted hover:text-studio-ink" aria-label={`Remove ${stop}`} onclick={() => removeStop(stop)}>×</button>
                  </span>
                {/each}
              </div>
            {/if}
            <input class="studio-input w-full font-mono" bind:value={stopDraft} spellcheck="false" placeholder="Type one, then Enter" aria-label="Add a stop sequence"
              onkeydown={event => { if (event.key === "Enter") { event.preventDefault(); addStop(); } }} />
          </div>
        {/if}
      </div>

      <div class="flex items-center justify-between gap-3 border-t border-studio-line pt-2.5">
        <p class="text-meta text-studio-muted">For this chat's runs. The agent's definition doesn't change.</p>
        <button type="button" class="studio-button studio-button-sm shrink-0" disabled={!hasSettings(value)} onclick={() => onchange({})}>Reset</button>
      </div>
    </div>
  {/if}
</div>
