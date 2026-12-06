<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";

  let { agents, users, value = $bindable() }: {
    agents: readonly AgentDefinitionDto[];
    users: readonly AgentDefinitionDto[];
    value: string;
  } = $props();

  const others = $derived(agents.filter(agent => !users.some(user => user.id === agent.id)));
</script>

{#if agents.length === 0}
  <p class="text-body-sm text-studio-muted">The runtime has no agents to build.</p>
{:else}
  <label class="grid max-w-md gap-1 text-body-sm text-studio-muted">Build for agent
    <select class="studio-input" bind:value>
      {#if users.length > 0}
        <optgroup label="References this harness">
          {#each users as agent (agent.id)}<option value={agent.id}>{agent.config.name || agent.id} ({agent.id})</option>{/each}
        </optgroup>
      {/if}
      {#if others.length > 0}
        <optgroup label="Other agents">
          {#each others as agent (agent.id)}<option value={agent.id}>{agent.config.name || agent.id} ({agent.id})</option>{/each}
        </optgroup>
      {/if}
    </select>
  </label>
{/if}
