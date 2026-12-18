<script lang="ts">
  import type { AgentConfig } from "@hpd-research/hpd-agent-client";
  import type { StudioPageProps } from "@hpd-research/hpd-studio-core";
  import { StudioNotice, StudioPageHeader } from "@hpd-research/hpd-studio-design";
  import AgentEditor from "./AgentEditor.svelte";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";
  import { agentHref, agentsHref } from "./routes.ts";

  // The page takes the Studio page props; creating a stored agent needs no resource or command.
  let {}: StudioPageProps = $props();
  const runtime = requireAgentStudioRuntime();

  // The defaults the composer starts from; Studio.Tests checks that they are a valid AgentConfig.
  const defaults: AgentConfig = {
    name: "New Agent",
    systemInstructions: { text: "You are a helpful assistant." },
    maxAgenticIterations: 10,
    maxSubAgentDepth: 4,
    allowUserQuestions: false,
    includeReasoningInModelHistory: false,
    streaming: { coalesceDeltas: false },
    clients: { transport: "chat" },
    collapsing: {
      enabled: true,
      collapseClientTools: false,
      maxFunctionNamesInDescription: 10,
      persistSystemPromptInjections: false,
      enableErrorRecovery: true,
      recoveryHistoryMode: "rewrite",
      hideToolHarnessInteractionsWithinTurn: true,
    },
    toolHarnesses: [],
    middlewares: [],
    skills: { instructionDelivery: 0 },
    toolOutputs: {
      enabled: true,
      maxInlineResultBytes: 65536,
      failureMode: "failClosed",
      contentRetrievalEnabled: true,
      retrievalLimits: {
        maxListResultsPerCall: 50,
        maxReadBytesPerCall: 65536,
        maxReadBytesPerTurn: 262144,
        maxReadCallsPerTurn: 8,
        maxListCallsPerTurn: 8,
      },
    },
    shutdown: {
      gracefulDrainTimeout: "00:00:30",
      cancellationDrainTimeout: "00:00:10",
      remoteOperations: 0,
      leaseLeaks: 0,
    },
    operationRetention: {
      terminalRetention: "30.00:00:00",
      providerDeduplicationRetention: "90.00:00:00",
      maximumTerminalOperationsPerThread: 10000,
    },
  };
</script>

<main class="min-h-0 p-4 sm:p-6 lg:p-8">
  <div class="mx-auto grid w-full max-w-[100rem] gap-5">
    <a class="justify-self-start text-body-sm font-semibold text-studio-muted hover:text-studio-text" href={agentsHref}>← Agents</a>
    <StudioPageHeader eyebrow="Agents / New stored agent" title="Create agent"
      description="A stored agent lives in the runtime's agent store. Compose its portable definition here; the runtime checks it against its composition when you create it." />
    {#if runtime.agentClient}
      <AgentEditor mode="create" initial={defaults} draftKey="create"
        onsaved={definition => location.assign(agentHref(runtime.applicationId, definition.id))}
        oncancel={() => location.assign(agentsHref)} />
    {:else}
      <StudioNotice tone="warning" title="Agents are unavailable">
        <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
      </StudioNotice>
    {/if}
  </div>
</main>
