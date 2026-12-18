<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import {
    StudioKeyValue, StudioList, StudioListRow, StudioSection, StudioStatusBadge, StudioTabs,
  } from "@hpd-research/hpd-studio-design";
  import { materializeAgentConfigYaml } from "./agent-config-yaml.ts";
  import { referenceFunctions, referenceName } from "./composition.ts";
  import { modelSummary, processLocalDetails } from "./definition.ts";
  import { when } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { harnessHref } from "./routes.ts";

  let { agent }: { agent: AgentDefinitionDto } = $props();

  const runtime = requireAgentStudioRuntime();
  type Format = "json" | "yaml";
  const formats: readonly { id: Format; label: string }[] = [{ id: "json", label: "JSON" }, { id: "yaml", label: "YAML" }];
  let format: Format = $state("json");

  const config = $derived(agent.config);
  const stored = $derived(agent.source === "Stored");
  // Unset members are left out, as the editor writes a definition.
  const portable = $derived(prune(config) ?? {});
  const configText = $derived(format === "json" ? JSON.stringify(portable, null, 2) : materializeAgentConfigYaml(portable));
  const functions = $derived(agent.processLocal.filter(part => part.kind === "function"));
  const inCode = $derived(agent.processLocal.filter(part => part.kind !== "function"));
  const settings = $derived([
    { label: "Model", value: modelSummary(agent) },
    { label: "Maximum iterations", value: config.maxAgenticIterations ?? "Default" },
    { label: "Maximum subagent depth", value: config.maxSubAgentDepth ?? "Default" },
    { label: "Asks you questions", value: config.allowUserQuestions ? "Yes" : "No" },
    { label: "Plan mode", value: config.planMode?.enabled === false || !config.planMode ? "Off" : "On" },
    { label: "Goals", value: config.goals?.enabled ? "On" : "Off" },
    { label: "Collapsing", value: config.collapsing?.enabled === false ? "Off" : "On" },
    ...(agent.createdAt ? [{ label: "Created", value: when(agent.createdAt) }] : []),
    ...(agent.updatedAt ? [{ label: "Updated", value: when(agent.updatedAt) }] : []),
    ...(agent.owner ? [{ label: "Owner", value: agent.owner, code: true }] : []),
  ]);

  function prune(value: unknown): unknown {
    if (Array.isArray(value)) {
      const items = value.map(prune).filter(item => item !== undefined);
      return items.length > 0 ? items : undefined;
    }
    if (value !== null && typeof value === "object") {
      const entries = Object.entries(value as Record<string, unknown>)
        .map(([key, member]) => [key, prune(member)] as const).filter(([, member]) => member !== undefined);
      return entries.length > 0 ? Object.fromEntries(entries) : undefined;
    }
    return value === null || value === undefined || value === "" ? undefined : value;
  }
</script>

<div class="grid gap-10">
  <StudioSection title="Instructions">
    <p class="max-w-[72ch] whitespace-pre-wrap rounded-studio-sm bg-studio-panel-soft px-4 py-3 text-body text-studio-ink-soft studio-text-safe">{config.systemInstructions?.text || "No instructions."}</p>
  </StudioSection>

  <StudioSection title="Settings" description={stored ? "Everything here is stored as written." : "What the definition says in data: what a duplicate copies and what the API returns."}>
    <StudioKeyValue items={settings} />
  </StudioSection>

  <StudioSection title="Tools" description="What this agent can call: native functions from your code, and the harnesses its definition references.">
    {#if functions.length === 0 && (config.toolHarnesses?.length ?? 0) === 0}
      <p class="text-body-sm text-studio-muted">This agent has no tools.</p>
    {:else}
      <StudioList label="Tools">
        {#each functions as part (part.path)}
          <StudioListRow title={part.details.name || part.description} description={part.details.description || undefined}>
            {#snippet badges()}<StudioStatusBadge>Function</StudioStatusBadge>{/snippet}
          </StudioListRow>
        {/each}
        {#each config.toolHarnesses ?? [] as reference, index (index)}
          {@const name = referenceName(reference)}
          {@const selected = referenceFunctions(reference)}
          <StudioListRow title={name} href={harnessHref(runtime.applicationId, name)}
            description={selected.length > 0 ? `Uses ${selected.join(", ")}` : "Uses every function"}>
            {#snippet badges()}<StudioStatusBadge tone="info">Harness</StudioStatusBadge>{/snippet}
          </StudioListRow>
        {/each}
      </StudioList>
    {/if}
    {#if (config.middlewares?.length ?? 0) > 0}
      <p class="text-body-sm text-studio-muted">Middleware: {(config.middlewares ?? []).map(referenceName).join(", ")}</p>
    {/if}
  </StudioSection>

  {#if !stored && inCode.length > 0}
    <StudioSection title="Set in code" description="Live objects your application put on this agent. They exist only in this process: they aren't stored, and a duplicate doesn't carry them.">
      <StudioList label="Set in code">
        {#each inCode as part (part.path)}
          <StudioListRow title={part.details.type || part.description} description={part.details.type ? part.description : undefined}>
            {#snippet badges()}<StudioStatusBadge>{part.kind === "client" ? "Client" : part.kind}</StudioStatusBadge>{/snippet}
            {#snippet meta()}
              <span class="font-mono">{part.path}</span>
              {#each processLocalDetails(part).filter(([name]) => name !== "type") as [name, value] (name)}<span>{name}: {value}</span>{/each}
            {/snippet}
          </StudioListRow>
        {/each}
      </StudioList>
    </StudioSection>
  {/if}

  <StudioSection title="Definition" description="The portable definition, without unset fields.">
    {#snippet actions()}
      <div class="w-36"><StudioTabs label="Format" items={formats} value={format} onchange={(next: Format) => (format = next)} /></div>
    {/snippet}
    <pre class="max-h-[32rem] overflow-auto rounded-studio-sm border border-studio-line bg-studio-panel-soft p-4 font-mono text-code text-studio-ink-soft">{configText}</pre>
  </StudioSection>
</div>
