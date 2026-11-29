<script lang="ts">
  import type { AgentDefinitionDto } from "@hpd-research/hpd-agent-client";
  import { StudioEmptyState, StudioNotice, StudioStatusBadge } from "@hpd-research/hpd-studio-design";
  import { chatModel, chatModelLabel, definitionDescription, sourceLabel } from "./definition.ts";
  import { message, plural, when } from "./format.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentHref } from "./routes.ts";

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  let agents = $state<AgentDefinitionDto[] | null>(null);
  let failure = $state("");

  $effect(() => {
    if (!client) return;
    const controller = new AbortController();
    client.agents.list({ signal: controller.signal })
      .then(value => { agents = value; })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    return () => controller.abort();
  });
</script>

{#if !client}
  <StudioNotice tone="warning" title="Agents are unavailable">
    <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
  </StudioNotice>
{:else if failure}
  <StudioNotice tone="danger" title="Agents could not be read"><p class="studio-text-safe">{failure}</p></StudioNotice>
{:else if agents === null}
  <p class="text-body-sm text-studio-muted">Reading agents…</p>
{:else if agents.length === 0}
  <StudioEmptyState title="No agents" description="Register a code agent with AddAgent, or create a stored agent." />
{:else}
  <section class="studio-panel overflow-x-auto !p-0" aria-label="Agents">
    <table class="w-full border-collapse text-left text-body-sm">
      <thead>
        <tr class="border-b border-studio-line whitespace-nowrap text-studio-muted">
          <th class="p-3 font-medium">Agent</th>
          <th class="p-3 font-medium">Source</th>
          <th class="p-3 font-medium">Chat model</th>
          <th class="p-3 font-medium">Harnesses</th>
          <th class="p-3 font-medium">Updated</th>
          <th class="p-3"><span class="sr-only">Open</span></th>
        </tr>
      </thead>
      <tbody>
        {#each agents as agent (agent.id)}
          {@const description = definitionDescription(agent)}
          <tr class="border-b border-studio-line last:border-b-0">
            <td class="p-3">
              <a class="font-semibold hover:underline" href={agentHref(runtime.applicationId, agent.id)}>{agent.config.name || agent.id}</a>
              <span class="block font-mono text-xs text-studio-muted studio-text-safe">{agent.id}</span>
              {#if description}<span class="mt-0.5 block text-xs text-studio-muted studio-text-safe">{description}</span>{/if}
            </td>
            <td class="p-3">
              <div class="flex flex-wrap gap-1.5">
                <StudioStatusBadge tone={agent.source === "Stored" ? "info" : "neutral"}>{sourceLabel(agent)}</StudioStatusBadge>
                {#if agent.isDefault}<StudioStatusBadge tone="success">Default</StudioStatusBadge>{/if}
              </div>
              {#if agent.processLocal.length > 0}
                <span class="mt-1 block text-xs text-studio-muted">{plural(agent.processLocal.length, "process-local part")}</span>
              {/if}
            </td>
            <td class="p-3 font-mono text-xs studio-text-safe">{chatModelLabel(chatModel(agent))}</td>
            <td class="p-3 text-studio-muted">{agent.config.toolHarnesses?.length ?? 0}</td>
            <td class="p-3 whitespace-nowrap text-studio-muted">{agent.source === "Stored" ? when(agent.updatedAt) : "—"}</td>
            <td class="p-3 text-right"><a class="studio-button studio-button-sm whitespace-nowrap" href={agentHref(runtime.applicationId, agent.id)}>Open</a></td>
          </tr>
        {/each}
      </tbody>
    </table>
  </section>
  <p class="text-body-sm text-studio-muted">Code agents are registered by the application and are read-only. Stored agents live in the runtime's agent store and can be edited here.</p>
{/if}
