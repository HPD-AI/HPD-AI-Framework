<script lang="ts">
  import type { ProviderDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioChipGroup } from "@hpd-research/hpd-studio-design";
  import { providerTargets, targetConnections, targetState, type PickedModel, type ProviderTarget } from "./provider-connections.ts";
  import { isChatModel, readProviderCredentials, readProviderModels, type ProviderCredentials, type ProviderModel } from "./provider-setup.ts";
  import { chatModelLabel, type ChatModel } from "./definition.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  interface Props {
    providers: readonly ProviderDescriptorDto[];
    /** What the agent runs when nothing is picked. */
    agent: ChatModel;
    value: PickedModel | null;
    onchange: (value: PickedModel | null) => void;
  }

  let { providers, agent, value, onchange }: Props = $props();
  const runtime = requireAgentStudioRuntime();

  type Capability = "tools" | "reasoning" | "free";
  type Row = { target: ProviderTarget; model: ProviderModel };

  let open = $state(false);
  let root = $state<HTMLElement | null>(null);
  let trigger = $state<HTMLButtonElement | null>(null);
  let search = $state("");
  let capabilities = $state<Capability[]>([]);
  let only = $state<string[]>([]);
  let custom = $state("");
  let credentials = $state<ProviderCredentials | null>(null);
  let catalogs = $state<Record<string, readonly ProviderModel[]>>({});
  let loaded = $state(false);

  const chatTargets = $derived(providerTargets(providers.filter(provider => provider.families.includes("Chat")), credentials)
    .filter(target => target.families.includes("Chat")));
  // Only connected backends: setup happens on the Providers page, never here.
  const targets = $derived(chatTargets.filter(target => targetState(target, credentials) !== "setup"));
  const pills = $derived(targets.map(target => ({ id: target.id, label: target.title, count: (catalogs[target.providerKey] ?? []).length || undefined })));
  const rows = $derived(targets
    .filter(target => only.length === 0 || only.includes(target.id))
    .flatMap(target => models(target).map(model => ({ target, model })))
    .filter(row => matches(row)));
  const groups = $derived(targets.map(target => ({ target, rows: rows.filter(row => row.target.id === target.id).slice(0, 200) })).filter(group => group.rows.length > 0));
  // An unlisted ID goes to the provider pill chosen, else the picked provider, else the first connected one.
  const customTarget = $derived(
    (only.length === 1 ? targets.find(target => target.id === only[0]) : undefined)
    ?? (value ? targets.find(target => target.providerKey === value.providerKey) : undefined)
    ?? targets.find(target => targetState(target, credentials) === "connected")
    ?? targets[0]);
  const agentShown = $derived(agent.inCode || !agent.provider || !agent.model ? null : { provider: providerTitle(agent.provider, null), model: agent.model });
  const shown = $derived(value ? { provider: providerTitle(value.providerKey, value.backendKey), model: value.modelId } : agentShown);

  /** The backend's title, OpenRouter rather than openrouter; with no backend, the provider's default one. */
  function providerTitle(providerKey: string, backendKey: string | null): string {
    const target = chatTargets.find(item => item.providerKey === providerKey && (backendKey === null ? isDefaultBackend(item) : item.backendKey === backendKey));
    return target?.title ?? providers.find(provider => provider.key === providerKey)?.displayName ?? providerKey;
  }

  function models(target: ProviderTarget): readonly ProviderModel[] {
    const listed = catalogs[target.providerKey];
    if (listed && listed.length > 0) return listed;
    const descriptor = providers.find(provider => provider.key === target.providerKey);
    return (descriptor?.models ?? []).map(model => ({
      id: model.id, name: model.displayName, contextWindow: model.contextWindow, maxOutputTokens: null, toolCalls: false,
      reasoning: false, temperature: false, attachments: false, inputModalities: [], cost: null, status: null, releaseDate: null, type: null
    }));
  }

  function matches(row: Row): boolean {
    const query = search.trim().toLowerCase();
    if (query && !row.model.id.toLowerCase().includes(query) && !(row.model.name ?? "").toLowerCase().includes(query)) return false;
    if (capabilities.includes("tools") && !row.model.toolCalls) return false;
    if (capabilities.includes("reasoning") && !row.model.reasoning) return false;
    if (capabilities.includes("free") && !(row.model.cost && row.model.cost.input === 0 && row.model.cost.output === 0)) return false;
    return true;
  }

  function connectionName(target: ProviderTarget): string {
    return targetConnections(target, credentials).find(connection => connection.isDefault)?.name ?? "no default connection";
  }

  function meta(model: ProviderModel): string {
    return [model.toolCalls ? "Tools" : "", model.reasoning ? "reasoning" : "",
      model.contextWindow ? `${model.contextWindow >= 1_000_000 ? `${Math.round(model.contextWindow / 100_000) / 10}M` : `${Math.round(model.contextWindow / 1000)}k`} context` : ""]
      .filter(Boolean).join(" · ");
  }

  function price(model: ProviderModel): string {
    if (!model.cost) return "";
    if (model.cost.input === 0 && model.cost.output === 0) return "Free";
    const format = (amount: number) => `$${amount < 1 ? amount.toFixed(2).replace(/0$/, "") : Number(amount.toFixed(2))}`;
    return `${format(model.cost.input)} / ${format(model.cost.output)}`;
  }

  function pick(target: ProviderTarget, modelId: string): void {
    onchange({ providerKey: target.providerKey, backendKey: target.backendKey && !isDefaultBackend(target) ? target.backendKey : null, modelId });
    close();
  }

  function isDefaultBackend(target: ProviderTarget): boolean {
    return credentials?.providers.get(target.providerKey)?.backends.find(backend => backend.key === target.backendKey)?.isDefault ?? true;
  }

  function selected(target: ProviderTarget, modelId: string): boolean {
    return value !== null && value.providerKey === target.providerKey && value.modelId === modelId &&
      (value.backendKey ?? "") === (isDefaultBackend(target) ? "" : target.backendKey);
  }

  async function show(): Promise<void> {
    open = true;
    queueMicrotask(() => root?.querySelector<HTMLInputElement>('input[type="search"]')?.focus());
    try { credentials = readProviderCredentials(await runtime.client.listProviderCredentials()); } catch { /* Lists what the composition declares. */ }
    for (const key of new Set(targets.map(target => target.providerKey))) {
      if (catalogs[key]) continue;
      runtime.client.listProviderModels(key)
        .then(result => { catalogs = { ...catalogs, [key]: readProviderModels(result).models.filter(model => isChatModel(model) && model.status !== "deprecated") }; })
        .catch(() => {});
    }
  }

  function close(returnFocus = true): void {
    open = false;
    if (returnFocus) trigger?.focus();
  }

  $effect(() => {
    const controller = new AbortController();
    runtime.client.listProviderCredentials(controller.signal)
      .then(result => { credentials = readProviderCredentials(result); loaded = true; })
      .catch(() => { /* Lists nothing until the picker opens and reads again. */ });
    return () => controller.abort();
  });

  // A pick kept from an earlier visit whose provider is no longer connected falls back to the agent's model.
  $effect(() => {
    if (!loaded || providers.length === 0 || value === null) return;
    const picked = value;
    if (!targets.some(target => target.providerKey === picked.providerKey &&
      (picked.backendKey === null ? isDefaultBackend(target) : target.backendKey === picked.backendKey))) onchange(null);
  });

  $effect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => { if (root && !root.contains(event.target as Node)) close(false); };
    document.addEventListener("pointerdown", outside, true);
    return () => document.removeEventListener("pointerdown", outside, true);
  });
</script>

<div class="relative inline-flex min-w-0" bind:this={root}>
  <button bind:this={trigger} type="button" aria-haspopup="dialog" aria-expanded={open}
    class="studio-focus-ring inline-flex min-w-0 max-w-[18rem] items-center gap-1 rounded-studio-sm border border-studio-line bg-studio-panel px-2 py-0.5 text-meta text-studio-ink hover:bg-studio-panel-soft"
    onclick={() => (open ? close() : void show())}>
    {#if shown}
      <span class="shrink-0 text-studio-muted">{shown.provider}</span>
      <span class="studio-truncate font-mono">{shown.model}</span>
    {:else}
      <span class="studio-truncate">{chatModelLabel(agent)}</span>
    {/if}
    <svg viewBox="0 0 16 16" class="size-3 shrink-0" fill="none" stroke="currentColor" stroke-width="1.6" aria-hidden="true"><path d="m4 6 4 4 4-4" /></svg>
  </button>
  {#if open}
    <div role="dialog" aria-label="Choose a model" tabindex="-1" onkeydown={event => { if (event.key === "Escape") { event.preventDefault(); close(); } }}
      class="absolute bottom-full left-0 z-30 mb-2 grid w-[min(30rem,calc(100vw-2rem))] gap-2.5 rounded-studio border border-studio-line bg-studio-panel-raised p-3 text-studio-ink shadow-lg">
      <input class="studio-input w-full" type="search" bind:value={search} placeholder="Search models" aria-label="Search models" />
      <StudioChipGroup label="Capabilities" multiple value={capabilities} onchange={(next: Capability[]) => (capabilities = next)}
        items={[{ id: "tools", label: "Tools" }, { id: "reasoning", label: "Reasoning" }, { id: "free", label: "Free" }]} />
      {#if targets.length > 1}
        <StudioChipGroup label="Providers" value={only} onchange={(next: string[]) => (only = next)} items={pills} />
      {/if}
      <div class="grid max-h-72 content-start gap-2 overflow-y-auto" role="listbox" aria-label="Models">
        <button type="button" role="option" aria-selected={value === null} onclick={() => { onchange(null); close(); }}
          class="studio-focus-ring flex items-center justify-between gap-3 rounded-studio-sm px-2 py-1.5 text-left {value === null ? 'bg-studio-accent-soft' : 'hover:bg-studio-panel-soft'}">
          <span class="text-body-sm">Agent's model <span class="text-studio-muted">{#if agentShown}{agentShown.provider} · <span class="font-mono">{agentShown.model}</span>{:else}{chatModelLabel(agent)}{/if}</span></span>
        </button>
        {#if targets.length === 0}
          <p class="px-2 text-body-sm text-studio-muted">No provider is connected. Add a key or account on the Providers page.</p>
        {/if}
        {#each groups as group (group.target.id)}
          <div class="grid gap-0.5">
            <p class="px-2 text-meta font-semibold text-studio-muted">{group.target.title} · {connectionName(group.target)}</p>
            {#each group.rows as row (row.model.id)}
              {@const chosen = selected(row.target, row.model.id)}
              <button type="button" role="option" aria-selected={chosen} onclick={() => pick(row.target, row.model.id)}
                class="studio-focus-ring flex items-center justify-between gap-3 rounded-studio-sm px-2 py-1.5 text-left {chosen ? 'bg-studio-accent-soft' : 'hover:bg-studio-panel-soft'}">
                <span class="grid min-w-0">
                  <span class="studio-truncate font-mono text-body-sm">{row.model.id}</span>
                  {#if meta(row.model)}<span class="text-meta text-studio-muted">{meta(row.model)}</span>{/if}
                </span>
                <span class="shrink-0 text-meta text-studio-muted">{price(row.model)}</span>
              </button>
            {/each}
          </div>
        {/each}
        {#if targets.length > 0 && groups.length === 0}
          <p class="px-2 text-body-sm text-studio-muted">No listed model matches.</p>
        {/if}
      </div>
      {#if targets.length > 0}
        <form class="flex items-center gap-2 border-t border-studio-line pt-2.5" onsubmit={event => {
          event.preventDefault();
          if (customTarget && custom.trim()) pick(customTarget, custom.trim());
        }}>
          <input class="studio-input min-w-0 flex-1 font-mono" bind:value={custom} spellcheck="false"
            placeholder={`Model ID for ${customTarget?.title ?? "a provider"}`} aria-label="A model ID that isn't listed" />
          <button type="submit" class="studio-button studio-button-sm" disabled={!custom.trim()}>Use</button>
        </form>
      {/if}
      <p class="text-meta text-studio-muted">Runs pay with each provider's default connection, set on the <a class="underline" href="/studio/operations/providers">Providers page</a>. The agent's definition doesn't change.</p>
    </div>
  {/if}
</div>
