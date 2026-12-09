<script lang="ts">
  import type { ThreadExecutionDto } from "@hpd-research/hpd-agent-client";
  import { StudioButton, StudioEmptyState, StudioNotice } from "@hpd-research/hpd-studio-design";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  /** Where an agent has run: its sessions and their threads, newest first. Opening one continues it in the chat. */
  let { agentId, agentName, onopen, onnew }: {
    agentId: string;
    agentName: string;
    onopen: (sessionId: string, threadId: string) => void;
    onnew: () => void;
  } = $props();

  const client = requireAgentStudioRuntime().agentClient;
  let executions = $state<ThreadExecutionDto[] | null>(null);
  let failure = $state("");
  let reads = $state(0);

  $effect(() => {
    void reads;
    if (!client) return;
    const controller = new AbortController();
    failure = "";
    client.agents.executions(agentId, {}, { signal: controller.signal })
      .then(value => { executions = value; })
      .catch(error => { if (!controller.signal.aborted) failure = error instanceof Error ? error.message : String(error); });
    return () => controller.abort();
  });

  interface ThreadRuns { threadId: string; runs: ThreadExecutionDto[]; }
  interface SessionRuns { sessionId: string; lastRun: string; threads: ThreadRuns[]; }
  const sessions = $derived(groupBySession(executions ?? []));

  // Executions arrive newest first, so each group's first run is its latest.
  function groupBySession(values: readonly ThreadExecutionDto[]): SessionRuns[] {
    const bySession = new Map<string, Map<string, ThreadExecutionDto[]>>();
    for (const execution of values) {
      const byThread = bySession.get(execution.sessionId) ?? new Map<string, ThreadExecutionDto[]>();
      bySession.set(execution.sessionId, byThread);
      byThread.set(execution.threadId, [...(byThread.get(execution.threadId) ?? []), execution]);
    }
    return [...bySession].map(([id, byThread]) => {
      const threads = [...byThread].map(([thread, runs]) => ({ threadId: thread, runs }));
      return { sessionId: id, lastRun: threads[0]!.runs[0]!.startedAt, threads };
    });
  }

  function statusTone(status: string): string {
    const value = status.toLowerCase();
    if (value === "succeeded") return "text-studio-good";
    if (value === "failed" || value === "interrupted") return "text-studio-danger";
    if (value === "active") return "text-studio-accent";
    return "text-studio-muted";
  }

  function when(value: string): string {
    const date = new Date(value);
    return Number.isNaN(date.getTime()) ? "" : date.toLocaleString();
  }

  function shortId(value: string): string {
    return value.length > 10 ? `${value.slice(0, 8)}…` : value;
  }
</script>

<div class="grid gap-3">
  <div class="flex items-center gap-2">
    <p class="text-body-sm text-studio-muted">{sessions.length ? `${sessions.length} ${sessions.length === 1 ? "session" : "sessions"} where ${agentName} has run` : ""}</p>
    <StudioButton class="ml-auto" size="small" variant="ghost" type="button" onclick={() => reads++}>Refresh</StudioButton>
    <StudioButton size="small" variant="primary" type="button" onclick={onnew}>New session</StudioButton>
  </div>
  {#if failure}
    <StudioNotice tone="danger" title="Couldn't load sessions"><p class="studio-text-safe">{failure}</p></StudioNotice>
  {:else if executions === null}
    <p class="text-body-sm text-studio-muted" role="status">Loading sessions…</p>
  {:else if sessions.length === 0}
    <StudioEmptyState title="No sessions yet" description={`A session starts when you send ${agentName} its first message.`} />
  {:else}
    {#each sessions as session (session.sessionId)}
      <section class="overflow-hidden rounded-studio border border-studio-line bg-studio-panel" aria-label={`Session ${session.sessionId}`}>
        <header class="flex items-center gap-2 border-b border-studio-line bg-studio-panel-soft px-3 py-2">
          <span class="font-mono text-body-sm" title={session.sessionId}>Session {shortId(session.sessionId)}</span>
          <span class="ml-auto text-xs text-studio-muted">Last run {when(session.lastRun)}</span>
        </header>
        {#each session.threads as item (item.threadId)}
          {@const last = item.runs[0]!}
          <button type="button" class="flex w-full cursor-pointer items-center gap-3 border-b border-studio-line px-3 py-2.5 text-left last:border-b-0 hover:bg-studio-panel-soft pointer-coarse:min-h-11"
            onclick={() => onopen(session.sessionId, item.threadId)}>
            <span class="min-w-0 truncate font-mono text-body-sm">{item.threadId}</span>
            <span class="text-xs text-studio-muted">{item.runs.length} {item.runs.length === 1 ? "run" : "runs"}</span>
            <span class={["ml-auto text-xs", statusTone(last.status)]}>{last.status}</span>
            <span class="text-xs text-studio-muted">{when(last.startedAt)}</span>
          </button>
        {/each}
      </section>
    {/each}
  {/if}
</div>
