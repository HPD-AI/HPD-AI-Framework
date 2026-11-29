<script lang="ts">
  import type { AgentCapabilitiesDto, AgentDefinitionDto, ToolHarnessDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioNotice, StudioPageHeader, StudioPanel, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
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

<StudioPageHeader eyebrow={harness ? `Harnesses / ${harness.name}` : "Harnesses"} title={functionId}
  description={declared?.description ?? undefined}>
  {#snippet actions()}
    <a class="studio-button studio-button-sm" href={harnessHref(runtime.applicationId, harnessId)}>{harness?.name ?? "Harness"}</a>
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Functions are unavailable"><p>The host does not expose the agent API to Studio.</p></StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="The function could not be read"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if harnesses === null}
  <p class="text-body-sm text-studio-muted">Reading the runtime's composition…</p>
{:else if !harness || !declared}
  <StudioNotice tone="danger" title="Not declared"><p class="studio-text-safe">The harness {harnessId} declares no function named {functionId}.</p></StudioNotice>
{:else}
  <div class="grid gap-4 xl:grid-cols-[minmax(0,1.4fr)_minmax(20rem,.6fr)]">
    <div class="grid content-start gap-4">
      <StudioPanel title="As built for an agent" description="The schema the model receives, its actions, and whether calls need approval.">
        <BuiltForPicker {agents} {users} bind:value={builtFor} />
        {#if capabilityLoading}
          <p class="text-body-sm text-studio-muted">Building the agent's capabilities…</p>
        {:else if capabilityFailure}
          <StudioNotice tone="danger" title="The agent could not be built"><p class="studio-text-safe">{capabilityFailure}</p></StudioNotice>
        {:else if capabilities && !built}
          <p class="text-body-sm text-studio-muted">This agent does not expose the function. Its definition may not reference the harness, or may select other functions.</p>
        {:else if built}
          <div class="flex flex-wrap gap-1.5">
            <StudioStatusBadge>{built.kind}</StudioStatusBadge>
            <StudioStatusBadge tone={built.requiresPermission ? "warning" : "neutral"}>{built.requiresPermission ? "Needs approval" : "No approval"}</StudioStatusBadge>
            {#if built.collapsed}<StudioStatusBadge tone="warning">Collapsed</StudioStatusBadge>{/if}
          </div>
          {#if built.revealedBy.length > 0}
            <p class="text-body-sm text-studio-muted">Revealed by <span class="font-mono">{built.revealedBy.join(", ")}</span></p>
          {/if}
          {#if built.description && built.description !== declared.description}<p class="text-body-sm studio-text-safe">{built.description}</p>{/if}
          {#if built.inputSchema}
            <p class="studio-label">Input schema</p>
            <pre class="max-h-[28rem] overflow-auto rounded-studio border border-studio-line bg-studio-panel-raised p-3 font-mono text-xs studio-text-safe">{json(built.inputSchema)}</pre>
          {/if}
          {#if built.actions.length > 0}
            <p class="studio-label">Actions</p>
            <div class="grid gap-2">
              {#each built.actions as action (action.name)}
                <details class="rounded-studio border border-studio-line">
                  <summary class="flex cursor-pointer flex-wrap items-center gap-2 px-3 py-2">
                    <span class="font-mono text-body-sm">{action.name}</span>
                    {#if action.requiresPermission}<StudioStatusBadge tone="warning">Needs approval</StudioStatusBadge>{/if}
                    <span class="text-xs text-studio-muted studio-text-safe">{action.description}</span>
                  </summary>
                  {#if action.inputSchema}
                    <pre class="max-h-80 overflow-auto border-t border-studio-line bg-studio-panel-raised p-3 font-mono text-xs studio-text-safe">{json(action.inputSchema)}</pre>
                  {/if}
                </details>
              {/each}
            </div>
          {/if}
        {/if}
      </StudioPanel>
    </div>
    <StudioPanel title="Declaration">
      <dl class="grid gap-2 text-body-sm">
        <div><dt class="studio-label">Harness</dt><dd><a class="hover:underline" href={harnessHref(runtime.applicationId, harnessId)}>{harness.name}</a><span class="block font-mono text-xs text-studio-muted studio-text-safe">{harness.identity}</span></dd></div>
        <div><dt class="studio-label">Approval</dt><dd>{declared.requiresApproval ? "Required by its declaration" : "Not required by its declaration"}</dd></div>
        <div><dt class="studio-label">Description</dt><dd class="studio-text-safe">{declared.description ?? "—"}</dd></div>
      </dl>
    </StudioPanel>
  </div>
{/if}
