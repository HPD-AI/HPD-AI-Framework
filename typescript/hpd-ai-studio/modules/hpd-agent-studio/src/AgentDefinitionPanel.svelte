<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import { StudioButton, StudioPanel, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { materializeAgentConfigYaml } from "./agent-config-yaml.ts";
  import { referenceFunctions, referenceName } from "./composition.ts";
  import { chatModel, chatModelLabel, processLocalDetails } from "./definition.ts";
  import { plural, when } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { harnessHref } from "./routes.ts";

  let { agent }: { agent: AgentDefinitionDto } = $props();

  const runtime = requireAgentStudioRuntime();
  let format: "json" | "yaml" = $state("json");

  const config = $derived(agent.config);
  const model = $derived(chatModel(agent));
  // Unset members are left out, as the editor writes a definition.
  const portable = $derived(prune(config) ?? {});
  const configText = $derived(format === "json" ? JSON.stringify(portable, null, 2) : materializeAgentConfigYaml(portable));
  const settings = $derived([
    ["Chat model", chatModelLabel(model)],
    ["Maximum iterations", config.maxAgenticIterations ?? "Framework default"],
    ["Maximum subagent depth", config.maxSubAgentDepth ?? "Framework default"],
    ["Continuation extension", config.continuationExtensionAmount ?? "Framework default"],
    ["User questions", config.allowUserQuestions ? "Allowed" : "Off"],
    ["Plan mode", config.planMode?.enabled === false || !config.planMode ? "Off" : "On"],
    ["Goals", config.goals?.enabled ? "On" : "Off"],
    ["Collapsing", config.collapsing?.enabled === false ? "Off" : "On"],
  ] as const);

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

<div class="grid gap-4">
  <StudioPanel title="Portable settings" description={agent.source === "Stored"
      ? "The whole definition: it is stored as written here."
      : "What the definition says in data. It is what a copy carries and what the API returns."}>
      <dl class="grid grid-cols-[minmax(10rem,auto)_minmax(0,1fr)] gap-x-4 gap-y-1.5 text-body-sm">
        {#each settings as [label, value] (label)}
          <dt class="text-studio-muted">{label}</dt><dd class="studio-text-safe">{value}</dd>
        {/each}
        {#if agent.createdAt}<dt class="text-studio-muted">Created</dt><dd>{when(agent.createdAt)}</dd>{/if}
        {#if agent.updatedAt}<dt class="text-studio-muted">Updated</dt><dd>{when(agent.updatedAt)}</dd>{/if}
        {#if agent.owner}<dt class="text-studio-muted">Owner</dt><dd class="font-mono text-xs">{agent.owner}</dd>{/if}
      </dl>
      <div>
        <p class="studio-label">Instructions</p>
        <p class="mt-1 whitespace-pre-wrap text-body-sm text-studio-ink-soft studio-text-safe">{config.systemInstructions || "None"}</p>
      </div>
      <div>
        <p class="studio-label">Tool harnesses</p>
        <ul class="mt-1 grid gap-1 text-body-sm">
          {#each config.toolHarnesses ?? [] as reference, index (index)}
            {@const name = referenceName(reference)}
            {@const functions = referenceFunctions(reference)}
            <li>
              <a class="font-mono text-xs hover:underline studio-text-safe" href={harnessHref(runtime.applicationId, name)}>{name}</a>
              {#if functions.length > 0}<span class="text-xs text-studio-muted"> · {functions.join(", ")}</span>{/if}
            </li>
          {:else}<li class="text-studio-muted">None referenced</li>{/each}
        </ul>
      </div>
      <div>
        <p class="studio-label">Middleware</p>
        <ul class="mt-1 grid gap-1 text-body-sm">
          {#each config.middlewares ?? [] as reference, index (index)}
            <li class="font-mono text-xs studio-text-safe">{referenceName(reference)}</li>
          {:else}<li class="text-studio-muted">None declared</li>{/each}
        </ul>
      </div>
    </StudioPanel>

  {#if agent.source === "Code"}
    <StudioPanel title="Process-local parts" description="Live instances and delegates the application's code put on the definition. They exist only in this process: they are never stored, and a copy does not carry them.">
      {#if agent.processLocal.length === 0}
        <p class="text-body-sm text-studio-muted">None. Everything this agent is lives in its portable settings.</p>
      {:else}
        <ul class="grid gap-2 lg:grid-cols-2">
          {#each agent.processLocal as part (part.path)}
            <li class="rounded-studio border border-studio-line p-3">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <span class="text-body-sm font-semibold studio-text-safe">{part.description}</span>
                <StudioStatusBadge>{part.kind}</StudioStatusBadge>
              </div>
              <p class="mt-0.5 font-mono text-xs text-studio-muted studio-text-safe">{part.path}</p>
              {#if processLocalDetails(part).length > 0}
                <dl class="mt-2 grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-0.5 text-xs">
                  {#each processLocalDetails(part) as [name, value] (name)}
                    <dt class="text-studio-muted">{name}</dt><dd class="font-mono studio-text-safe">{value}</dd>
                  {/each}
                </dl>
              {/if}
            </li>
          {/each}
        </ul>
        <p class="text-meta text-studio-muted">{plural(agent.processLocal.length, "part")}, described without running them.</p>
      {/if}
    </StudioPanel>
  {/if}

  <StudioPanel title="Definition" description="The portable definition, without unset members.">
    <div class="flex gap-2" role="group" aria-label="Format">
      <StudioButton size="small" variant={format === "json" ? "primary" : "default"} aria-pressed={format === "json"} type="button" onclick={() => format = "json"}>JSON</StudioButton>
      <StudioButton size="small" variant={format === "yaml" ? "primary" : "default"} aria-pressed={format === "yaml"} type="button" onclick={() => format = "yaml"}>YAML</StudioButton>
    </div>
    <pre class="max-h-[32rem] overflow-auto whitespace-pre-wrap rounded-studio border border-studio-line bg-studio-panel-raised p-3 font-mono text-xs studio-text-safe">{configText}</pre>
  </StudioPanel>
</div>
