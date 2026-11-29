<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import { StudioButton, StudioNotice, StudioPageHeader, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import AgentDefinitionPanel from "./AgentDefinitionPanel.svelte";
  import AgentDuplicate from "./AgentDuplicate.svelte";
  import AgentEditor from "./AgentEditor.svelte";
  import AgentWorkbench from "./AgentWorkbench.svelte";
  import { definitionDescription, definitionErrors, type DefinitionErrors } from "./definition.ts";
  import { clearDraft, readDraft, writeDraft } from "./drafts.ts";
  import { message } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentHref, agentsHref } from "./routes.ts";

  let { agentId }: { agentId: string } = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  type View = "chat" | "definition" | "edit" | "duplicate";
  // svelte-ignore state_referenced_locally
  let view: View = $state(readDraft<View>(`view:${agentId}`) ?? "chat");
  $effect(() => { writeDraft(`view:${agentId}`, view); });
  let agent = $state<AgentDefinitionDto | null>(null);
  let failure = $state("");
  let confirmDelete = $state(false);
  let deleting = $state(false);
  let deleteErrors = $state<DefinitionErrors | null>(null);
  let saved = $state("");

  const stored = $derived(agent?.source === "Stored");
  const title = $derived(agent?.config.name || agentId);

  $effect(() => {
    if (!client || !agentId) return;
    const controller = new AbortController();
    client.agents.get(agentId, { signal: controller.signal })
      .then(value => { agent = value; })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });

  async function remove(): Promise<void> {
    if (!client || deleting) return;
    deleting = true;
    deleteErrors = null;
    try {
      await client.agents.delete(agentId);
      clearDraft(`view:${agentId}`);
      location.assign(agentsHref);
    } catch (error) {
      deleteErrors = definitionErrors(error);
    } finally {
      deleting = false;
    }
  }

  function show(next: View): void {
    view = next;
    saved = "";
    confirmDelete = false;
  }
</script>

<StudioPageHeader eyebrow={agent ? (stored ? "Agents / Stored agent" : "Agents / Code agent") : "Agents"} {title}
  description={agent ? definitionDescription(agent) || undefined : undefined}>
  {#snippet actions()}
    {#if agent}
      <div class="flex flex-wrap items-center gap-1.5">
        <StudioStatusBadge tone={stored ? "info" : "neutral"}>{stored ? "Stored" : "Code"}</StudioStatusBadge>
        {#if agent.isDefault}<StudioStatusBadge tone="success">Default</StudioStatusBadge>{/if}
      </div>
      <div class="flex gap-1" role="group" aria-label="Agent views">
        <StudioButton size="small" variant={view === "chat" ? "primary" : "default"} aria-pressed={view === "chat"} type="button" onclick={() => show("chat")}>Chat</StudioButton>
        <StudioButton size="small" variant={view === "definition" ? "primary" : "default"} aria-pressed={view === "definition"} type="button" onclick={() => show("definition")}>Definition</StudioButton>
      </div>
      {#if stored}
        <StudioButton size="small" type="button" disabled={view === "edit"} onclick={() => show("edit")}>Edit</StudioButton>
        <StudioButton size="small" variant="danger" type="button" onclick={() => { confirmDelete = true; deleteErrors = null; }}>Delete</StudioButton>
      {:else}
        <StudioButton size="small" type="button" disabled={view === "duplicate"} onclick={() => show("duplicate")}>Duplicate as stored agent</StudioButton>
      {/if}
    {/if}
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="The agent is unavailable">
    <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="The agent could not be read"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if !agent}
  <p class="text-body-sm text-studio-muted">Reading the agent…</p>
{:else}
  {#if confirmDelete}
    <StudioNotice tone="danger" title={`Delete the stored agent ${agentId}?`}>
      <p>The definition is removed from the agent store. Sessions and the runs it already made are kept. This cannot be undone.</p>
      {#if deleteErrors}
        {#each deleteErrors.items as item (item.message)}<p class="mt-2 studio-text-safe"><strong>{deleteErrors.title}.</strong> {item.message}</p>{/each}
      {/if}
      <div class="mt-3 flex flex-wrap gap-2">
        <StudioButton variant="danger" type="button" loading={deleting} onclick={() => void remove()}>Delete agent</StudioButton>
        <StudioButton type="button" disabled={deleting} onclick={() => (confirmDelete = false)}>Cancel</StudioButton>
      </div>
    </StudioNotice>
  {/if}
  {#if saved}
    <StudioNotice tone="success" title="Saved"><p>{saved}</p></StudioNotice>
  {/if}
  {#if !stored && (view === "definition" || view === "duplicate")}
    <StudioNotice tone="info" title="Code agents are read-only">
      <p>This agent is registered by the application's code, so Studio cannot change or delete it. To change it, edit the code, or duplicate it as a stored agent and edit the copy.</p>
    </StudioNotice>
  {/if}

  {#if view === "chat"}
    <AgentWorkbench {agent} />
  {:else if view === "definition"}
    <AgentDefinitionPanel {agent} />
  {:else if view === "edit" && stored}
    {#key agent.updatedAt}
      <AgentEditor mode="edit" initial={agent.config} agentId={agent.id} draftKey={`edit:${agent.id}`}
        onsaved={definition => { agent = definition; view = "definition"; saved = `${definition.config.name || definition.id} was saved. The next run uses the new definition.`; }}
        oncancel={() => show("definition")} />
    {/key}
  {:else if view === "duplicate" && !stored}
    <AgentDuplicate source={agent}
      onsaved={definition => location.assign(agentHref(runtime.applicationId, definition.id))}
      oncancel={() => show("definition")} />
  {/if}
{/if}
