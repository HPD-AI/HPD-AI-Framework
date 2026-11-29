<script lang="ts">
  import type { AgentConfig, AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import { StudioPanel, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import AgentEditor from "./AgentEditor.svelte";
  import { chatClientPart } from "./definition.ts";

  let { source, onsaved, oncancel }: {
    source: AgentDefinitionDto;
    onsaved: (definition: AgentDefinitionDto) => void;
    oncancel: () => void;
  } = $props();

  // The copy starts from the portable part only: the API never returns process-local members.
  const initial = $derived<AgentConfig>({ ...source.config, name: `${source.config.name || source.id} (copy)` });
  const needsProvider = $derived(chatClientPart(source) !== null && !source.config.clients?.chat?.provider?.key);
</script>

<StudioPanel title="Duplicate as stored agent"
  description={`The copy is a stored agent made from ${source.config.name || source.id}'s portable settings, under an id you choose. You can edit and delete it; the code agent stays as it is.`}>
  {#if source.processLocal.length === 0}
    <p class="text-body-sm text-studio-muted">This agent has no process-local parts, so the copy carries all of it.</p>
  {:else}
    <p class="text-body-sm">These process-local parts stay with the code agent and do not carry over:</p>
    <ul class="grid gap-1.5">
      {#each source.processLocal as part (part.path)}
        <li class="flex flex-wrap items-baseline gap-2 text-body-sm">
          <StudioStatusBadge>{part.kind}</StudioStatusBadge>
          <span class="studio-text-safe">{part.description}</span>
          <span class="font-mono text-xs text-studio-muted studio-text-safe">{part.path}</span>
        </li>
      {/each}
    </ul>
    {#if needsProvider}
      <p class="text-body-sm text-studio-warning">The code agent's chat client is set in code and its definition names no chat provider. Choose a provider and model in the Model section, or the copy cannot answer.</p>
    {/if}
  {/if}
</StudioPanel>

<AgentEditor mode="create" {initial} suggestedId={`${source.id}-copy`} draftKey={`duplicate:${source.id}`} saveLabel="Create stored agent" {onsaved} {oncancel} />
