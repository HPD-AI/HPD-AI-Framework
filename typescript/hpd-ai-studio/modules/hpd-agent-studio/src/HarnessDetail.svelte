<script lang="ts">
  import type { AgentCapabilitiesDto, AgentDefinitionDto, ToolHarnessDescriptorDto } from "@hpd-research/hpd-agent-client";
  import { StudioKeyValue, StudioList, StudioListRow, StudioNotice, StudioPageHeader, StudioSection, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import BuiltForPicker from "./BuiltForPicker.svelte";
  import { builtFunction, builtHarness, referenceFunctions, referenceName, usedBy } from "./composition.ts";
  import { message, plural } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { functionHref, harnessesHref, harnessHref } from "./routes.ts";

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

<StudioPageHeader back={{ href: harnessesHref, label: "Harnesses" }} title={harness?.name ?? harnessId} description={harness?.description ?? undefined}>
  {#snippet meta()}
    {#if harness}
      <StudioStatusBadge>{plural(harness.functions.length, "function")}</StudioStatusBadge>
      {#if harness.functions.some(item => item.requiresApproval)}<StudioStatusBadge tone="warning">Approval</StudioStatusBadge>{/if}
    {/if}
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Studio can't reach the agent API"><p>Map it on the host with <code>MapHPDAgent()</code>.</p></StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Couldn't load this harness"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if harnesses === null}
  <p class="text-body-sm text-studio-muted" role="status">Loading harness…</p>
{:else if !harness}
  <StudioNotice tone="danger" title="Not in the composition"><p class="studio-text-safe">The runtime's composition has no harness with the identity {harnessId}.</p></StudioNotice>
{:else}
  <div class="grid gap-10">
    <StudioSection title="Settings">
      <StudioKeyValue items={[
        { label: "Activation identity", value: harness.identity, code: true },
        { label: "Settings type", value: harness.configType ?? "Takes no settings", code: !!harness.configType },
        { label: "Used by", value: users.map(agent => agent.config.name || agent.id).join(", ") || "No definition references it" },
      ]} />
      {#if harness.inheritedHarnessIdentities.length > 0}
        <p class="text-body-sm text-studio-muted">Inherits
          {#each harness.inheritedHarnessIdentities as inherited, index (inherited)}{index > 0 ? ", " : " "}{#if harnesses.some(item => item.identity === inherited)}<a class="font-mono text-studio-ink hover:underline" href={harnessHref(runtime.applicationId, inherited)}>{inherited}</a>{:else}<span class="font-mono">{inherited}</span>{/if}{/each}
        </p>
      {/if}
    </StudioSection>

    <StudioSection title="Functions" description="What the harness declares. Open one for its schema and actions.">
      {#if harness.functions.length === 0}
        <p class="text-body-sm text-studio-muted">The harness declares no functions.</p>
      {:else}
        <StudioList label="Functions">
          {#each harness.functions as item (item.name)}
            <StudioListRow title={item.name} href={functionHref(runtime.applicationId, harness.identity, item.name)} description={item.description ?? undefined}>
              {#snippet badges()}
                {#if item.requiresApproval}<StudioStatusBadge tone="warning">Approval</StudioStatusBadge>{/if}
                {#if builtFunction(built, item.name)?.collapsed}<StudioStatusBadge>Collapsed</StudioStatusBadge>{/if}
              {/snippet}
            </StudioListRow>
          {/each}
        </StudioList>
      {/if}
    </StudioSection>

    <StudioSection title="As built for an agent" description="What a model sees from this harness once an agent is built with it.">
      <BuiltForPicker {agents} {users} bind:value={builtFor} />
      {#if capabilityLoading}
        <p class="text-body-sm text-studio-muted" role="status">Building the agent…</p>
      {:else if capabilityFailure}
        <StudioNotice tone="danger" title="Couldn't build the agent"><p class="studio-text-safe">{capabilityFailure}</p></StudioNotice>
      {:else if capabilities && !built}
        <p class="text-body-sm text-studio-muted">This agent doesn't attach the harness. A build can still attach it when a setting implies it, such as plan mode or goals.</p>
      {:else if built}
        <div class="flex flex-wrap gap-1.5">
          <StudioStatusBadge tone={built.collapsed ? "warning" : "success"}>{built.collapsed ? "Collapsed" : "Expanded"}</StudioStatusBadge>
          {#if built.subAgents.length > 0}<StudioStatusBadge>{plural(built.subAgents.length, "subagent")}</StudioStatusBadge>{/if}
          {#if built.skills.length > 0}<StudioStatusBadge>{plural(built.skills.length, "skill")}</StudioStatusBadge>{/if}
          {#if built.mcpServers.length > 0}<StudioStatusBadge>{plural(built.mcpServers.length, "MCP server")}</StudioStatusBadge>{/if}
        </div>
        {#if selected.length > 0}
          <p class="text-body-sm text-studio-muted">The definition selects <span class="font-mono">{selected.join(", ")}</span>.</p>
        {/if}
        <div class="flex flex-wrap gap-1.5">
          {#each built.functions as item (item.id)}
            <a class={["inline-flex items-center gap-1.5 rounded-studio-xs border px-1.5 py-0.5 font-mono text-code hover:text-studio-ink",
              item.collapsed ? "border-dashed border-studio-line-strong text-studio-muted" : "border-studio-line bg-studio-panel-soft text-studio-ink-soft"]}
              href={functionHref(runtime.applicationId, harness.identity, item.name)} title={item.description}>
              {#if item.requiresPermission}<i class="size-1.5 rounded-full bg-studio-warning" aria-label="Needs approval"></i>{/if}{item.name}
            </a>
          {/each}
          {#each [...built.subAgents, ...built.skills, ...built.mcpServers] as name (name)}
            <span class="rounded-studio-xs border border-studio-line bg-studio-panel-soft px-1.5 py-0.5 font-mono text-code text-studio-ink-soft">{name}</span>
          {/each}
        </div>
      {/if}
    </StudioSection>
  </div>
{/if}
