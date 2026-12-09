<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import {
    StudioButton, StudioEmptyState, StudioList, StudioListRow, StudioNotice, StudioPageHeader, StudioStatusBadge,
  } from "@hpd-research/hpd-studio-design";
  import { definitionDescription, modelSummary } from "./definition.ts";
  import { writeDraft } from "./drafts.ts";
  import { message } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentCreationHref, agentHref } from "./routes.ts";

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;
  /** Past this many agents the list gets a search box. */
  const searchThreshold = 6;

  let agents = $state<AgentDefinitionDto[] | null>(null);
  let failure = $state("");
  let reads = $state(0);
  let query = $state("");

  const shown = $derived.by(() => {
    const needle = query.trim().toLowerCase();
    if (!agents || !needle) return agents ?? [];
    return agents.filter(agent => [agent.id, agent.config.name ?? "", definitionDescription(agent)]
      .some(value => value.toLowerCase().includes(needle)));
  });

  $effect(() => {
    reads;
    if (!client) return;
    const controller = new AbortController();
    failure = "";
    client.agents.list({ signal: controller.signal })
      .then(value => { agents = value; })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });

  function initial(agent: AgentDefinitionDto): string {
    return (agent.config.name || agent.id).trim().charAt(0).toUpperCase() || "A";
  }
</script>

<StudioPageHeader title="Agents">
  {#snippet meta()}
    {#if agents}<StudioStatusBadge>{agents.length}</StudioStatusBadge>{/if}
  {/snippet}
  {#snippet actions()}
    {#if client}
      <StudioButton variant="ghost" type="button" onclick={() => reads++}>Refresh</StudioButton>
      <StudioButton variant="primary" type="button" onclick={() => location.assign(agentCreationHref)}>New agent</StudioButton>
    {/if}
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Studio can't reach the agent API">
    <p>Map it on the host with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Couldn't load agents">
    <p class="studio-text-safe">{failure}</p>
    <StudioButton class="mt-3" size="small" type="button" onclick={() => reads++}>Try again</StudioButton>
  </StudioNotice>
{:else if agents === null}
  <p class="text-body-sm text-studio-muted" role="status">Loading agents…</p>
{:else if agents.length === 0}
  <StudioEmptyState title="Create your first agent"
    description="Register a code agent with AddAgent in your host, or create a stored agent here." />
{:else}
  <div class="grid gap-3">
    {#if agents.length > searchThreshold}
      <input class="studio-input max-w-sm" type="search" placeholder="Search agents" aria-label="Search agents" bind:value={query} />
    {/if}
    {#if shown.length === 0}
      <StudioEmptyState title="No matching agents" description={`Nothing matches "${query.trim()}".`} />
    {:else}
      <StudioList label="Agents">
        {#each shown as agent (agent.id)}
          {@const name = agent.config.name || agent.id}
          <StudioListRow title={name} href={agentHref(runtime.applicationId, agent.id)} description={modelSummary(agent)}>
            {#snippet leading()}
              <span class={["grid size-9 place-items-center rounded-studio-sm text-body font-semibold",
                agent.isDefault ? "bg-studio-accent-soft text-studio-accent-ink" : "bg-studio-panel-soft text-studio-ink-soft border border-studio-line"]}
                aria-hidden="true">{initial(agent)}</span>
            {/snippet}
            {#snippet badges()}
              {#if agent.isDefault}<StudioStatusBadge tone="success">Default</StudioStatusBadge>{/if}
              <StudioStatusBadge tone={agent.source === "Stored" ? "info" : "neutral"}>{agent.source === "Stored" ? "Stored" : "Code"}</StudioStatusBadge>
            {/snippet}
            {#snippet actions()}
              {#if agent.source !== "Stored"}
                <!-- Opens the agent on its duplicate form: a code agent can't be changed in place. -->
                <StudioButton size="small" type="button" onclick={() => { writeDraft(`view:${agent.id}`, "duplicate"); location.assign(agentHref(runtime.applicationId, agent.id)); }}>Duplicate</StudioButton>
              {/if}
            {/snippet}
          </StudioListRow>
        {/each}
      </StudioList>
    {/if}
  </div>
{/if}
