<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import AgentMark from "./AgentMark.svelte";
  import AgentSwitcher from "./AgentSwitcher.svelte";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { closeTab, type AgentTabs } from "./scope.ts";

  let { value, onchange }: { value: AgentTabs; onchange: (value: AgentTabs) => void } = $props();

  const client = requireAgentStudioRuntime().agentClient;
  let agents = $state<AgentDefinitionDto[]>([]);

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    client.agents.list({ signal: controller.signal }).then(list => { agents = list; }).catch(() => { /* Tabs show agent ids. */ });
    return () => controller.abort();
  });

  function name(agentId: string): string {
    if (!agentId) return "All agents";
    const agent = agents.find(item => item.id === agentId);
    return agent?.config.name || agentId;
  }
</script>

<!-- One tab per view of the Agent pages; each tab's switcher picks the agent it shows. -->
<div class="flex min-w-0 flex-wrap items-center gap-1">
  {#each value.tabs as agentId, index (index)}
    {@const active = index === value.active}
    <div class={["inline-flex items-center rounded-studio-sm", active ? "bg-studio-panel-soft ring-1 ring-studio-line" : "hover:bg-studio-panel-soft"]}>
      {#if active}
        <AgentSwitcher {agents} scope={agentId}
          onchange={next => onchange({ ...value, tabs: value.tabs.map((item, position) => position === index ? next : item) })} />
      {:else}
        <button type="button" class="inline-flex items-center gap-2 rounded-studio-sm py-1 pl-1.5 pr-1 text-body-sm text-studio-muted hover:text-studio-ink studio-focus-ring"
          onclick={() => onchange({ ...value, active: index })}>
          <AgentMark label={agentId ? name(agentId) : ""} /><span class="max-w-40 truncate">{name(agentId)}</span>
        </button>
      {/if}
      {#if value.tabs.length > 1}
        <button type="button" class="rounded-studio-xs px-1.5 py-1 text-studio-muted hover:text-studio-ink studio-focus-ring"
          aria-label={`Close the ${name(agentId)} tab`} onclick={() => onchange(closeTab(value, index))}>×</button>
      {/if}
    </div>
  {/each}
  <AgentSwitcher {agents} onchange={agentId => onchange({ tabs: [...value.tabs, agentId], active: value.tabs.length })} />
</div>
