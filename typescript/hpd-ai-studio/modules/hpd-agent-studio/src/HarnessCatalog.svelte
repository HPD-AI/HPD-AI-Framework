<script lang="ts">
  import type { AgentDefinitionDto, ToolHarnessDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioEmptyState, StudioNotice, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { message, plural } from "./format.ts";
  import { usedBy } from "./composition.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentHref, harnessHref } from "./routes.ts";

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  let harnesses = $state<ToolHarnessDescriptorDto[] | null>(null);
  let agents = $state<AgentDefinitionDto[]>([]);
  let failure = $state("");
  let search = $state("");
  let onlyUsed = $state(false);

  const filtered = $derived((harnesses ?? []).filter(harness => {
    if (onlyUsed && usedBy(agents, harness.identity).length === 0) return false;
    const query = search.trim().toLowerCase();
    return !query || [harness.identity, harness.name, harness.description ?? "", ...harness.functions.map(item => item.name)]
      .some(value => value.toLowerCase().includes(query));
  }));

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    Promise.all([
      client.composition.harnesses({ signal: controller.signal }),
      client.agents.list({ signal: controller.signal }),
    ])
      .then(([composed, definitions]) => { harnesses = composed; agents = definitions; })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });
</script>

{#if !client}
  <StudioNotice tone="warning" title="Harnesses are unavailable">
    <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Harnesses could not be read"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if harnesses === null}
  <p class="text-body-sm text-studio-muted">Reading the runtime's composition…</p>
{:else if harnesses.length === 0}
  <StudioEmptyState title="No harnesses" description="The runtime was built without tool harnesses." />
{:else}
  <div class="flex flex-wrap items-end justify-between gap-3">
    <div class="flex flex-wrap items-end gap-3">
      <label class="grid min-w-[16rem] gap-1"><span class="studio-label">Filter</span>
        <input class="studio-input" bind:value={search} placeholder="Harness, identity, or function" />
      </label>
      <label class="flex items-center gap-2 pb-2 text-body-sm"><input type="checkbox" bind:checked={onlyUsed} />Used by an agent</label>
    </div>
    <p class="text-body-sm text-studio-muted">{plural(harnesses.length, "harness", "harnesses")} in the runtime's composition. “Used by” counts the agents whose definition references the harness.</p>
  </div>
  <div class="grid gap-3 lg:grid-cols-2">
    {#each filtered as harness (harness.identity)}
      {@const users = usedBy(agents, harness.identity)}
      <section class="studio-panel grid content-start gap-2 p-4" aria-label={harness.name}>
        <div class="flex flex-wrap items-start justify-between gap-2">
          <div class="min-w-0">
            <a class="text-heading hover:underline" href={harnessHref(runtime.applicationId, harness.identity)}>{harness.name}</a>
            <p class="font-mono text-xs text-studio-muted studio-text-safe">{harness.identity}</p>
          </div>
          <div class="flex flex-wrap gap-1.5">
            <StudioStatusBadge>{plural(harness.functions.length, "function")}</StudioStatusBadge>
            {#if harness.functions.some(item => item.requiresApproval)}<StudioStatusBadge tone="warning">Approval</StudioStatusBadge>{/if}
          </div>
        </div>
        {#if harness.description}<p class="text-body-sm text-studio-muted studio-text-safe">{harness.description}</p>{/if}
        <p class="text-body-sm">
          {#if users.length === 0}
            <span class="text-studio-muted">Not used by an agent</span>
          {:else}
            <span class="text-studio-muted">Used by</span>
            {#each users as agent, index (agent.id)}{index > 0 ? ", " : " "}<a class="hover:underline" href={agentHref(runtime.applicationId, agent.id)}>{agent.config.name || agent.id}</a>{/each}
          {/if}
        </p>
      </section>
    {:else}
      <p class="text-body-sm text-studio-muted">No harness matches the filter.</p>
    {/each}
  </div>
{/if}
