<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import { StudioButton, StudioNotice, StudioPageHeader, StudioStatusBadge, StudioTabs } from "@hpd-research/hpd-studio-design";
  import AgentDefinitionPanel from "./AgentDefinitionPanel.svelte";
  import AgentOverview from "./AgentOverview.svelte";
  import AgentDuplicate from "./AgentDuplicate.svelte";
  import AgentEditor from "./AgentEditor.svelte";
  import AgentWorkbench from "./AgentWorkbench.svelte";
  import { definitionDescription, definitionErrors, modelSummary, type DefinitionErrors } from "./definition.ts";
  import { clearDraft, readDraft, writeDraft } from "./drafts.ts";
  import { message } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentHref, agentsHref } from "./routes.ts";
  import { forgetAgent } from "./scope.ts";

  let { agentId }: { agentId: string } = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  type View = "overview" | "chat" | "definition" | "edit" | "duplicate";
  type Tab = "overview" | "chat" | "definition";
  const tabs: readonly { id: Tab; label: string }[] = [
    { id: "overview", label: "Overview" },
    { id: "chat", label: "Chat" },
    { id: "definition", label: "Definition" },
  ];
  // svelte-ignore state_referenced_locally
  let view: View = $state(readDraft<View>(`view:${agentId}`) ?? "overview");
  $effect(() => { writeDraft(`view:${agentId}`, view); });
  let agent = $state<AgentDefinitionDto | null>(null);
  let failure = $state("");
  let confirmDelete = $state(false);
  let deleting = $state(false);
  let deleteErrors = $state<DefinitionErrors | null>(null);
  let saved = $state("");

  const stored = $derived(agent?.source === "Stored");
  const title = $derived(agent?.config.name || agentId);
  const description = $derived(agent ? definitionDescription(agent) || modelSummary(agent) : undefined);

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
      forgetAgent(agentId);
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

<StudioPageHeader {title} {description}>
  {#snippet meta()}
    {#if agent}
      {#if agent.isDefault}<StudioStatusBadge tone="success">Default</StudioStatusBadge>{/if}
      <StudioStatusBadge tone={stored ? "info" : "neutral"}>{stored ? "Stored" : "Code"}</StudioStatusBadge>
    {/if}
  {/snippet}
  {#snippet actions()}
    {#if agent && view !== "edit" && view !== "duplicate"}
      {#if stored}
        <StudioButton variant="ghost" type="button" onclick={() => { confirmDelete = true; deleteErrors = null; }}>Delete</StudioButton>
        <StudioButton type="button" onclick={() => show("edit")}>Edit</StudioButton>
      {:else}
        <StudioButton type="button" onclick={() => show("duplicate")}>Duplicate as stored agent</StudioButton>
      {/if}
    {/if}
  {/snippet}
</StudioPageHeader>

{#if !client}
  <StudioNotice tone="warning" title="Studio can't reach the agent API">
    <p>Map it on the host with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Couldn't load this agent"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if !agent}
  <p class="text-body-sm text-studio-muted" role="status">Loading agent…</p>
{:else}
  {#if confirmDelete}
    <StudioNotice tone="danger" title={`Delete ${title}?`}>
      <p>Its definition is removed from the agent store. Sessions and the runs it already made are kept. You can't undo this.</p>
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

  {#if view !== "edit" && view !== "duplicate"}
    <StudioTabs label="Agent views" items={tabs} value={view} onchange={(next: Tab) => show(next)} />
  {/if}

  {#if view === "overview"}
    <AgentOverview {agent} onopen={() => show("chat")} />
  {:else if view === "chat"}
    <AgentWorkbench {agent} />
  {:else if view === "definition"}
    <AgentDefinitionPanel {agent} />
  {:else if view === "edit" && stored}
    {#key agent.updatedAt}
      <AgentEditor mode="edit" initial={agent.config} agentId={agent.id} draftKey={`edit:${agent.id}`}
        onsaved={definition => { agent = definition; view = "definition"; saved = `${definition.config.name || definition.id} was saved. Its next run uses the new definition.`; }}
        oncancel={() => show("definition")} />
    {/key}
  {:else if view === "duplicate" && !stored}
    <StudioNotice tone="info" title="Code agents are read-only">
      <p>This agent is defined in your application's code. Duplicate it as a stored agent to change a copy here.</p>
    </StudioNotice>
    <AgentDuplicate source={agent}
      onsaved={definition => location.assign(agentHref(runtime.applicationId, definition.id))}
      oncancel={() => show("definition")} />
  {/if}
{/if}
