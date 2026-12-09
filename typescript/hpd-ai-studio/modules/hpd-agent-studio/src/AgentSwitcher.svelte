<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import AgentMark from "./AgentMark.svelte";
  import { agentCreationHref } from "./routes.ts";

  let { agents, scope, onchange }: {
    agents: readonly AgentDefinitionDto[];
    /** The agent shown, "" for all agents; left out, the switcher is the "+" that opens a tab. */
    scope?: string;
    onchange: (agentId: string) => void;
  } = $props();

  let open = $state(false);
  let query = $state("");
  let root = $state<HTMLElement>();

  const adding = $derived(scope === undefined);
  const selected = $derived(agents.find(agent => agent.id === scope));
  const shown = $derived(agents.filter(agent => {
    const needle = query.trim().toLowerCase();
    return !needle || [agent.id, agent.config.name ?? ""].some(value => value.toLowerCase().includes(needle));
  }));

  function name(agent: AgentDefinitionDto | undefined): string {
    return agent?.config.name || agent?.id || scope || "";
  }

  function choose(agentId: string): void {
    open = false;
    query = "";
    if (agentId !== scope) onchange(agentId);
  }

  function outside(event: PointerEvent): void {
    if (open && root && !root.contains(event.target as Node)) open = false;
  }
</script>

<svelte:window onpointerdown={outside} onkeydown={event => { if (event.key === "Escape") open = false; }} />

<div class="relative" bind:this={root}>
  {#if adding}
    <button type="button" class="grid size-7 place-items-center rounded-studio-sm text-studio-muted hover:bg-studio-panel-soft hover:text-studio-ink studio-focus-ring"
      aria-label="New tab" aria-haspopup="listbox" aria-expanded={open} onclick={() => (open = !open)}>+</button>
  {:else}
  <button type="button" class="inline-flex items-center gap-2 rounded-studio-sm py-1 pl-1.5 pr-1 text-body-sm font-medium text-studio-ink studio-focus-ring"
    aria-haspopup="listbox" aria-expanded={open} onclick={() => (open = !open)}>
    <AgentMark label={scope ? name(selected) : ""} />
    <span class="max-w-48 truncate">{scope ? name(selected) : "All agents"}</span>
    <svg class="size-3.5 text-studio-muted" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m5 6 3-3 3 3M5 10l3 3 3-3" /></svg>
  </button>
  {/if}

  {#if open}
    <div class="absolute left-0 top-full z-30 mt-1 grid w-72 gap-0.5 rounded-studio border border-studio-line-strong bg-studio-panel p-1.5 shadow-lg">
      {#if adding}<p class="px-2 pb-1 pt-0.5 text-body-sm text-studio-muted">Open a tab for</p>{/if}
      <!-- svelte-ignore a11y_autofocus: the menu opened to search it. -->
      <input class="studio-input mb-1" type="search" placeholder="Search agents" aria-label="Search agents" bind:value={query} autofocus />
      <div class="grid max-h-80 gap-0.5 overflow-y-auto" role="listbox" aria-label="Agents">
        <button type="button" role="option" aria-selected={scope === ""} class={["flex items-center gap-2 rounded-studio-sm px-2 py-1.5 text-left text-body-sm hover:bg-studio-panel-soft studio-focus-ring", scope === "" && "bg-studio-panel-soft"]}
          onclick={() => choose("")}><AgentMark label="" />All agents{#if scope === ""}<span class="ml-auto" aria-hidden="true">✓</span>{/if}</button>
        {#each shown as agent (agent.id)}
          <button type="button" role="option" aria-selected={agent.id === scope} class={["flex items-center gap-2 rounded-studio-sm px-2 py-1.5 text-left text-body-sm hover:bg-studio-panel-soft studio-focus-ring", agent.id === scope && "bg-studio-panel-soft"]}
            onclick={() => choose(agent.id)}>
            <AgentMark label={name(agent)} /><span class="truncate">{name(agent)}</span>
            {#if agent.id === scope}<span class="ml-auto" aria-hidden="true">✓</span>{/if}
          </button>
        {/each}
      </div>
      <a class="mt-1 flex items-center gap-2 border-t border-studio-line px-2 pb-1 pt-2 text-body-sm text-studio-muted hover:text-studio-ink studio-focus-ring" href={agentCreationHref}>
        <span class="grid size-5 place-items-center" aria-hidden="true">+</span>New agent
      </a>
    </div>
  {/if}
</div>
