<script lang="ts">
  import { StudioNotice, StudioTable } from "@hpd-research/hpd-studio-design";
  import { count, message, plural } from "./format.ts";
  import { readProviderModels, type ProviderModels } from "./provider-setup.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  interface Props { providerKey: string; displayName: string; }
  let { providerKey, displayName }: Props = $props();

  const client = requireAgentStudioRuntime().client;
  let catalog = $state<ProviderModels | null>(null);
  let failure = $state("");
  let search = $state("");
  // models.dev marks models the provider retired or is retiring; they stay hidden unless asked for.
  let showDeprecated = $state(false);

  const deprecated = $derived((catalog?.models ?? []).filter(model => model.status === "deprecated").length);
  const shown = $derived((catalog?.models ?? []).filter(model => {
    if (!showDeprecated && model.status === "deprecated") return false;
    const query = search.trim().toLowerCase();
    return !query || model.id.toLowerCase().includes(query) || (model.name ?? "").toLowerCase().includes(query);
  }));

  $effect(() => {
    const controller = new AbortController();
    client.listProviderModels(providerKey, controller.signal)
      .then(value => { catalog = readProviderModels(value); })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });

  // models.dev prices are US dollars per million tokens.
  function price(value: number | null | undefined): string {
    if (value === null || value === undefined) return "—";
    return value === 0 ? "free" : `$${value < 1 ? value.toFixed(3).replace(/0+$/, "") : value.toFixed(2).replace(/\.00$/, "")}`;
  }
</script>

{#if failure}
  <StudioNotice tone="danger" title="Couldn't load models"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if catalog === null}
  <p class="text-body-sm text-studio-muted" role="status">Loading models…</p>
{:else if catalog.state === "unmapped"}
  <p class="text-body-sm text-studio-muted">models.dev doesn't list {displayName}. Agents can still name any model it serves.</p>
{:else if catalog.state === "unavailable"}
  <StudioNotice tone="warning" title="models.dev is unreachable">
    <p>The host couldn't download the models.dev catalog and has no saved copy. Agents can still name any model.</p>
  </StudioNotice>
{:else}
  <div class="grid gap-2">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <input class="studio-input w-full max-w-xs" type="search" bind:value={search} placeholder={`Search ${plural(catalog.models.length - (showDeprecated ? 0 : deprecated), "model")}`}
        aria-label={`Search ${displayName} models`} />
      <div class="flex flex-wrap items-center gap-3">
        {#if deprecated > 0}
          <label class="flex items-center gap-1.5 text-meta text-studio-muted">
            <input type="checkbox" bind:checked={showDeprecated} /> Show deprecated ({deprecated})
          </label>
        {/if}
        {#if catalog.retrievedAt}<span class="text-meta text-studio-muted">From models.dev, {new Date(catalog.retrievedAt).toLocaleDateString()}</span>{/if}
      </div>
    </div>
    <StudioTable label={`${displayName} models`}>
      <thead><tr><th>Model</th><th>Context</th><th>Max output</th><th>Input / output per 1M</th><th>Supports</th><th>Status</th></tr></thead>
      <tbody>
        {#each shown as model (model.id)}
          <tr>
            <td><span class="font-mono text-code whitespace-nowrap">{model.id}</span><span class="block text-meta text-studio-muted">{[model.name !== model.id ? model.name : "", model.type && model.type !== "chat" ? model.type : ""].filter(Boolean).join(" · ")}</span></td>
            <td class="tabular-nums">{count(model.contextWindow)}</td>
            <td class="tabular-nums">{count(model.maxOutputTokens)}</td>
            <td class="tabular-nums">{model.cost ? `${price(model.cost.input)} / ${price(model.cost.output)}` : "—"}</td>
            <td class="text-studio-muted">{[model.toolCalls && "tools", model.reasoning && "reasoning", model.attachments && "attachments",
              ...model.inputModalities.filter(item => item !== "text")].filter(Boolean).join(", ") || "—"}</td>
            <td class="text-studio-muted">{model.status ?? "—"}</td>
          </tr>
        {/each}
      </tbody>
    </StudioTable>
  </div>
{/if}
