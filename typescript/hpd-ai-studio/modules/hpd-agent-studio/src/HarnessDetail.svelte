<script lang="ts">
  import type { AgentCapabilitiesDto, AgentDefinitionDto, ToolHarnessDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioNotice, StudioPageHeader, StudioPanel, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import BuiltForPicker from "./BuiltForPicker.svelte";
  import { builtFunction, builtHarness, referenceFunctions, referenceName, usedBy } from "./composition.ts";
  import { message, plural } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentHref, functionHref, harnessesHref, harnessHref } from "./routes.ts";

  let { harnessId }: { harnessId: string } = $props();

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
  const users = $derived(usedBy(agents, harnessId));
  const built = $derived(builtHarness(capabilities, harnessId));
  const selected = $derived(referenceFunctions(agents.find(agent => agent.id === builtFor)?.config.toolHarnesses
    ?.find(item => referenceName(item) === harnessId)));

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

  // The agent is built (once) only when this page asks how it attached the harness.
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

<StudioPageHeader eyebrow="Harnesses" title={harness?.name ?? harnessId} description={harness?.description ?? undefined}>
  {#snippet actions()}
    <a class="studio-button studio-button-sm" href={harnessesHref}>All harnesses</a>
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Harnesses are unavailable"><p>The host does not expose the agent API to Studio.</p></StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="The harness could not be read"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if harnesses === null}
  <p class="text-body-sm text-studio-muted">Reading the runtime's composition…</p>
{:else if !harness}
  <StudioNotice tone="danger" title="Not in the composition"><p class="studio-text-safe">The runtime's composition has no harness with the identity {harnessId}.</p></StudioNotice>
{:else}
  <div class="grid gap-4 xl:grid-cols-[minmax(0,1.4fr)_minmax(20rem,.6fr)]">
    <div class="grid content-start gap-4">
      <StudioPanel title="Functions" description="What the harness declares. Select one for its schema and actions as an agent is built with it.">
        <div class="overflow-x-auto">
          <table class="w-full border-collapse text-left text-body-sm">
            <thead><tr class="border-b border-studio-line whitespace-nowrap text-studio-muted"><th class="py-2 pr-3 font-medium">Function</th><th class="py-2 pr-3 font-medium">Description</th><th class="py-2 font-medium">Approval</th></tr></thead>
            <tbody>
              {#each harness.functions as item (item.name)}
                {@const materialized = builtFunction(built, item.name)}
                <tr class="border-b border-studio-line last:border-b-0 align-top">
                  <td class="py-2 pr-3 whitespace-nowrap">
                    <a class="font-mono hover:underline" href={functionHref(runtime.applicationId, harness.identity, item.name)}>{item.name}</a>
                    {#if materialized?.collapsed}<span class="block text-xs text-studio-muted">collapsed</span>{/if}
                  </td>
                  <td class="py-2 pr-3 text-studio-muted studio-text-safe">{item.description ?? "—"}</td>
                  <td class="py-2 whitespace-nowrap">{#if item.requiresApproval}<StudioStatusBadge tone="warning">Required</StudioStatusBadge>{:else}<span class="text-studio-muted">No</span>{/if}</td>
                </tr>
              {:else}
                <tr><td class="py-2 text-studio-muted" colspan="3">The harness declares no functions.</td></tr>
              {/each}
            </tbody>
          </table>
        </div>
      </StudioPanel>

      <StudioPanel title="As built for an agent" description="The agent's capabilities: what its model sees from this harness.">
        <BuiltForPicker {agents} {users} bind:value={builtFor} />
        {#if capabilityLoading}
          <p class="text-body-sm text-studio-muted">Building the agent's capabilities…</p>
        {:else if capabilityFailure}
          <StudioNotice tone="danger" title="The agent could not be built"><p class="studio-text-safe">{capabilityFailure}</p></StudioNotice>
        {:else if capabilities && !built}
          <p class="text-body-sm text-studio-muted">This agent does not attach the harness.</p>
        {:else if built}
          <div class="flex flex-wrap gap-1.5">
            <StudioStatusBadge tone={built.collapsed ? "warning" : "success"}>{built.collapsed ? "Collapsed" : "Expanded"}</StudioStatusBadge>
            <StudioStatusBadge>{plural(built.functions.length, "function")}</StudioStatusBadge>
            {#if built.subAgents.length > 0}<StudioStatusBadge>{plural(built.subAgents.length, "subagent")}</StudioStatusBadge>{/if}
            {#if built.skills.length > 0}<StudioStatusBadge>{plural(built.skills.length, "skill")}</StudioStatusBadge>{/if}
            {#if built.mcpServers.length > 0}<StudioStatusBadge>{plural(built.mcpServers.length, "MCP server")}</StudioStatusBadge>{/if}
          </div>
          {#if selected.length > 0}
            <p class="text-body-sm text-studio-muted">The definition selects <span class="font-mono">{selected.join(", ")}</span>.</p>
          {/if}
          <div class="flex flex-wrap gap-1.5">
            {#each built.functions as item (item.id)}
              <a class={["inline-flex items-center gap-1.5 rounded-studio-xs bg-studio-panel-soft px-1.5 py-0.5 font-mono text-xs hover:underline", item.collapsed && "border border-dashed border-studio-line-strong !bg-transparent text-studio-muted"]}
                href={functionHref(runtime.applicationId, harness.identity, item.name)} title={item.description}>
                {#if item.requiresPermission}<i class="size-1.5 rounded-full bg-studio-warning" aria-label="Needs approval"></i>{/if}{item.name}
              </a>
            {/each}
            {#each [...built.subAgents, ...built.skills, ...built.mcpServers] as name (name)}
              <span class="rounded-studio-xs bg-studio-panel-soft px-1.5 py-0.5 font-mono text-xs">{name}</span>
            {/each}
          </div>
        {/if}
      </StudioPanel>
    </div>

    <div class="grid content-start gap-4">
      <StudioPanel title="Declaration">
        <dl class="grid gap-2 text-body-sm">
          <div><dt class="studio-label">Activation identity</dt><dd class="font-mono text-xs studio-text-safe">{harness.identity}</dd></div>
          <div><dt class="studio-label">Settings type</dt><dd class="font-mono text-xs studio-text-safe">{harness.configType ?? "Takes no settings"}</dd></div>
          <div>
            <dt class="studio-label">Inherits</dt>
            <dd class="grid gap-1">
              {#each harness.inheritedHarnessIdentities as inherited (inherited)}
                {#if harnesses.some(item => item.identity === inherited)}
                  <a class="font-mono text-xs hover:underline studio-text-safe" href={harnessHref(runtime.applicationId, inherited)}>{inherited}</a>
                {:else}
                  <span class="font-mono text-xs studio-text-safe">{inherited}</span>
                {/if}
              {:else}<span class="text-studio-muted">Nothing</span>{/each}
            </dd>
          </div>
        </dl>
      </StudioPanel>
      <StudioPanel title="Used by" description="Agents whose definition references this harness.">
        {#each users as agent (agent.id)}
          <a class="flex items-center justify-between gap-2 text-body-sm hover:underline" href={agentHref(runtime.applicationId, agent.id)}>
            <span>{agent.config.name || agent.id}</span>
            <span class="font-mono text-xs text-studio-muted">{agent.id}</span>
          </a>
        {:else}
          <p class="text-body-sm text-studio-muted">No definition references it. A build can still attach it when a setting implies it (plan mode, goals, content retrieval, user questions); pick an agent above to check.</p>
        {/each}
      </StudioPanel>
    </div>
  </div>
{/if}
