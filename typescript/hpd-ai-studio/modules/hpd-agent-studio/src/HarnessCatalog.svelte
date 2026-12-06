<script lang="ts">
  import type { AgentDefinitionDto, ToolHarnessDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioEmptyState, StudioList, StudioListRow, StudioNotice, StudioPageHeader, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { message, plural } from "./format.ts";
  import { usedBy } from "./composition.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { harnessHref } from "./routes.ts";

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

<StudioPageHeader title="Harnesses">
  {#snippet meta()}{#if harnesses}<StudioStatusBadge>{harnesses.length}</StudioStatusBadge>{/if}{/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Studio can't reach the agent API">
    <p>Map it on the host with <code>MapHPDAgent()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Couldn't load harnesses"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if harnesses === null}
  <p class="text-body-sm text-studio-muted" role="status">Loading harnesses…</p>
{:else if harnesses.length === 0}
  <StudioEmptyState title="No harnesses" description="The runtime was built without tool harnesses." />
{:else}
  <div class="flex flex-wrap items-center gap-4">
    <input class="studio-input w-full max-w-sm" type="search" bind:value={search} placeholder="Search harnesses or functions" aria-label="Search harnesses" />
    <label class="flex items-center gap-2 text-body-sm"><input type="checkbox" bind:checked={onlyUsed} />Used by an agent</label>
  </div>
  {#if filtered.length === 0}
    <StudioEmptyState title="No matching harnesses" description="Nothing matches the search." />
  {:else}
    <StudioList label="Harnesses">
      {#each filtered as harness (harness.identity)}
        <StudioListRow title={harness.name} href={harnessHref(runtime.applicationId, harness.identity)} description={harness.description ?? undefined}>
          {#snippet badges()}
            <StudioStatusBadge>{plural(harness.functions.length, "function")}</StudioStatusBadge>
            {#if harness.functions.some(item => item.requiresApproval)}<StudioStatusBadge tone="warning">Approval</StudioStatusBadge>{/if}
          {/snippet}
        </StudioListRow>
      {/each}
    </StudioList>
  {/if}
{/if}
