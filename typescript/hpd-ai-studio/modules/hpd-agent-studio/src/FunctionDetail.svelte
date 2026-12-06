<script lang="ts">
  import type { AgentCapabilitiesDto, AgentDefinitionDto, ToolHarnessDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioKeyValue, StudioList, StudioNotice, StudioPageHeader, StudioSection, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import BuiltForPicker from "./BuiltForPicker.svelte";
  import { builtFunction, builtHarness, usedBy } from "./composition.ts";
  import { json, message } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { harnessHref } from "./routes.ts";

  let { harnessId, functionId }: { harnessId: string; functionId: string } = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  let harnesses = $state<ToolHarnessDescriptorDto[] | null>(null);
  let agents = $state<AgentDefinitionDto[]>([]);
  let failure = $state("");
  let builtFor = $state("");
  let capabilities = $state<AgentCapabilitiesDto | null>(null);
  let capabilityFailure = $state("");
  let capabilityLoading = $state(false);

  const harness = $derived(harnesses?.find(item => item.identity === harnessId) ?? null);
  const declared = $derived(harness?.functions.find(item => item.name === functionId) ?? null);
  const users = $derived(usedBy(agents, harnessId));
  const built = $derived(builtFunction(builtHarness(capabilities, harnessId), functionId));

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    Promise.all([
      client.composition.harnesses({ signal: controller.signal }),
      client.agents.list({ signal: controller.signal }),
    ])
      .then(([composed, definitions]) => {
        harnesses = composed;
        agents = definitions;
        builtFor = usedBy(definitions, harnessId)[0]?.id ?? definitions[0]?.id ?? "";
      })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });

  // The schema and actions exist once an agent is built with the harness, so they are read for one agent.
  $effect(() => {
    if (!client || !builtFor) return;
    const controller = new AbortController();
    capabilities = null;
    capabilityFailure = "";
    capabilityLoading = true;
    client.agents.capabilities(builtFor, { signal: controller.signal })
      .then(value => { capabilities = value; })
      .catch(error => { if (!controller.signal.aborted) capabilityFailure = message(error); })
      .finally(() => { if (!controller.signal.aborted) capabilityLoading = false; });
    return () => controller.abort();
  });
</script>

<StudioPageHeader back={{ href: harnessHref(runtime.applicationId, harnessId), label: harness?.name ?? "Harness" }} title={functionId}
  description={declared?.description ?? undefined}>
  {#snippet meta()}
    {#if declared?.requiresApproval}<StudioStatusBadge tone="warning">Approval</StudioStatusBadge>{/if}
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Studio can't reach the agent API"><p>Map it on the host with <code>MapHPDAgent()</code>.</p></StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Couldn't load this function"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if harnesses === null}
  <p class="text-body-sm text-studio-muted" role="status">Loading function…</p>
{:else if !harness || !declared}
  <StudioNotice tone="danger" title="Not declared"><p class="studio-text-safe">The harness {harnessId} declares no function named {functionId}.</p></StudioNotice>
{:else}
  <div class="grid gap-10">
    <StudioSection title="Declaration">
      <StudioKeyValue items={[
        { label: "Harness", value: harness.identity, code: true },
        { label: "Approval", value: declared.requiresApproval ? "Required by its declaration" : "Not required by its declaration" },
      ]} />
    </StudioSection>

    <StudioSection title="As built for an agent" description="The schema the model receives, its actions, and whether calls need approval.">
      <BuiltForPicker {agents} {users} bind:value={builtFor} />
      {#if capabilityLoading}
        <p class="text-body-sm text-studio-muted" role="status">Building the agent…</p>
      {:else if capabilityFailure}
        <StudioNotice tone="danger" title="Couldn't build the agent"><p class="studio-text-safe">{capabilityFailure}</p></StudioNotice>
      {:else if capabilities && !built}
        <p class="text-body-sm text-studio-muted">This agent doesn't expose the function. Its definition may not reference the harness, or may select other functions.</p>
      {:else if built}
        <div class="flex flex-wrap gap-1.5">
          <StudioStatusBadge>{built.kind}</StudioStatusBadge>
          <StudioStatusBadge tone={built.requiresPermission ? "warning" : "neutral"}>{built.requiresPermission ? "Needs approval" : "No approval"}</StudioStatusBadge>
          {#if built.collapsed}<StudioStatusBadge tone="warning">Collapsed</StudioStatusBadge>{/if}
        </div>
        {#if built.revealedBy.length > 0}
          <p class="text-body-sm text-studio-muted">Revealed by <span class="font-mono">{built.revealedBy.join(", ")}</span></p>
        {/if}
        {#if built.description && built.description !== declared.description}<p class="max-w-prose text-body-sm studio-text-safe">{built.description}</p>{/if}
        {#if built.inputSchema}
          <h3 class="text-body font-semibold">Input schema</h3>
          <pre class="max-h-[28rem] overflow-auto rounded-studio-sm border border-studio-line bg-studio-panel-soft p-4 font-mono text-code text-studio-ink-soft">{json(built.inputSchema)}</pre>
        {/if}
        {#if built.actions.length > 0}
          <h3 class="text-body font-semibold">Actions</h3>
          <StudioList label="Actions">
            {#each built.actions as action (action.name)}
              <li>
                <details class="group">
                  <summary class="flex cursor-pointer flex-wrap items-center gap-x-2 gap-y-1 px-4 py-3 hover:bg-studio-panel-soft">
                    <span class="font-mono text-body-sm font-semibold">{action.name}</span>
                    {#if action.requiresPermission}<StudioStatusBadge tone="warning">Needs approval</StudioStatusBadge>{/if}
                    <span class="text-body-sm text-studio-muted studio-text-safe">{action.description}</span>
                  </summary>
                  {#if action.inputSchema}
                    <pre class="max-h-80 overflow-auto border-t border-studio-line bg-studio-panel-soft p-4 font-mono text-code text-studio-ink-soft">{json(action.inputSchema)}</pre>
                  {/if}
                </details>
              </li>
            {/each}
          </StudioList>
        {/if}
      {/if}
    </StudioSection>
  </div>
{/if}
