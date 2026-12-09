<script lang="ts">
  import type { AgentDefinitionDto, ThreadExecutionDto } from "@hpd-research/hpd-agent-client";
  import { StudioEmptyState, StudioNotice, StudioStats, StudioTable } from "@hpd-research/hpd-studio-design";
  import { readDraft, writeDraft } from "./drafts.ts";
  import { message } from "./format.ts";
  import { readMetrics } from "./read-model.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  let { agent, onopen }: { agent: AgentDefinitionDto; onopen: () => void } = $props();

  const runtime = requireAgentStudioRuntime();
  const day = 86_400_000;
  const since = Date.now() - 7 * day;

  let executions = $state<ThreadExecutionDto[] | null>(null);
  let tokens = $state<number | null>(null);
  let failure = $state("");
  let copied = $state(false);

  $effect(() => {
    const client = runtime.agentClient;
    if (!client) return;
    const controller = new AbortController();
    client.agents.executions(agent.id, { limit: 500 }, { signal: controller.signal })
      .then(value => { executions = value.filter(run => Date.parse(run.startedAt) >= since || active(run)); })
      .catch(error => { if (!controller.signal.aborted) failure = message(error); });
    runtime.client.queryMetrics({ agentId: agent.id, after: String(since) }, controller.signal)
      .then(value => { tokens = readMetrics(value)?.agents.find(item => item.id === agent.id)?.totalTokens ?? null; })
      .catch(() => { /* Tokens stay unknown; the rest of the overview comes from executions. */ });
    return () => controller.abort();
  });

  // One row per thread, newest first: executions arrive newest first, so a thread's first run is its latest.
  const threads = $derived.by(() => {
    const byThread = new Map<string, ThreadExecutionDto[]>();
    for (const run of executions ?? []) {
      const key = `${run.sessionId}/${run.threadId}`;
      byThread.set(key, [...(byThread.get(key) ?? []), run]);
    }
    return [...byThread.values()].map(runs => ({
      sessionId: runs[0]!.sessionId, threadId: runs[0]!.threadId, latest: runs[0]!, runs: runs.length,
      errors: runs.filter(failed).length, p50: median(runs.flatMap(run => run.finishedAt ? [Date.parse(run.finishedAt) - Date.parse(run.startedAt)] : [])),
    }));
  });
  const runs = $derived(executions ?? []);
  const errorRate = $derived(runs.length === 0 ? "—" : `${Math.round(runs.filter(failed).length / runs.length * 100)}%`);
  const perDay = $derived(Array.from({ length: 7 }, (_, index) => runs.filter(run => {
    const age = Math.floor((Date.now() - Date.parse(run.startedAt)) / day);
    return age === 6 - index;
  }).length));
  const trend = $derived.by(() => {
    const top = Math.max(1, ...perDay);
    return perDay.map((value, index) => `${index * 20},${28 - value / top * 24}`).join(" ");
  });

  function active(run: ThreadExecutionDto): boolean { return run.status.toLowerCase() === "active"; }
  function failed(run: ThreadExecutionDto): boolean { return ["failed", "interrupted"].includes(run.status.toLowerCase()); }

  function median(values: number[]): number | null {
    if (values.length === 0) return null;
    const sorted = [...values].sort((a, b) => a - b);
    return sorted[Math.floor(sorted.length / 2)]!;
  }

  function duration(ms: number | null): string {
    if (ms === null) return "—";
    return ms < 1000 ? `${Math.round(ms)} ms` : `${(ms / 1000).toFixed(1)} s`;
  }

  function ago(value: string): string {
    const seconds = Math.round((Date.now() - Date.parse(value)) / 1000);
    if (seconds < 60) return "just now";
    if (seconds < 3600) return `${Math.round(seconds / 60)} min ago`;
    if (seconds < 86400) return `${Math.round(seconds / 3600)} h ago`;
    return `${Math.round(seconds / 86400)} d ago`;
  }

  function compact(value: number | null): string {
    if (value === null) return "—";
    return value >= 1_000_000 ? `${(value / 1_000_000).toFixed(1)}M` : value >= 10_000 ? `${(value / 1000).toFixed(1)}k` : value.toLocaleString();
  }

  // Opens the thread in the Chat tab, which reads the open thread from its draft when it mounts.
  function open(sessionId: string, threadId: string): void {
    writeDraft(`chat:${agent.id}`, { ...readDraft<object>(`chat:${agent.id}`), sessionId, threadId });
    onopen();
  }

  async function copy(): Promise<void> {
    await navigator.clipboard.writeText(agent.id);
    copied = true;
    setTimeout(() => (copied = false), 1500);
  }
</script>

<div class="grid gap-4">
  <div class="flex flex-wrap items-center gap-3 text-body-sm text-studio-muted">
    <button type="button" class="inline-flex items-center gap-1.5 rounded-studio-sm border border-studio-line px-2 py-0.5 font-mono text-code hover:text-studio-ink studio-focus-ring"
      onclick={() => void copy()} aria-label={`Copy agent id ${agent.id}`}>ID: {agent.id} <span aria-hidden="true">{copied ? "✓" : "⧉"}</span></button>
    <span>Last 7 days</span>
  </div>

  {#if failure}
    <StudioNotice tone="danger" title="Couldn't load this agent's runs"><p class="studio-text-safe">{failure}</p></StudioNotice>
  {:else if executions === null}
    <p class="text-body-sm text-studio-muted" role="status">Loading runs…</p>
  {:else}
    <StudioStats items={[
      { label: "Running now", value: threads.filter(item => active(item.latest)).length },
      { label: "Runs", value: runs.length },
      { label: "Error rate", value: errorRate },
      { label: "Tokens", value: compact(tokens) },
    ]}>
      {#snippet lead()}
        <span class="text-body-sm text-studio-muted">Runs per day</span>
        <svg class="h-8 w-full text-studio-accent" viewBox="0 0 120 30" preserveAspectRatio="none" aria-hidden="true">
          <polyline points={trend} fill="none" stroke="currentColor" stroke-width="1.5" vector-effect="non-scaling-stroke" />
        </svg>
      {/snippet}
    </StudioStats>

    {#if threads.length === 0}
      <StudioEmptyState title={`${agent.config.name || agent.id} hasn't run this week`} description="Start a chat to run it." />
    {:else}
      <StudioTable label="Threads">
        <thead><tr><th>Session / thread</th><th>Last run</th><th>Runs</th><th>Errors</th><th>P50</th></tr></thead>
        <tbody>
          {#each threads as item (`${item.sessionId}/${item.threadId}`)}
            <tr class="cursor-pointer hover:bg-studio-panel-soft" onclick={() => open(item.sessionId, item.threadId)}>
              <td>
                <button type="button" class="inline-flex items-center gap-2 font-mono text-code hover:underline studio-focus-ring" onclick={event => { event.stopPropagation(); open(item.sessionId, item.threadId); }}>
                  {#if active(item.latest)}<span class="size-1.5 rounded-full bg-studio-accent" aria-label="Running"></span>{/if}
                  {item.sessionId.slice(0, 8)} / {item.threadId}
                </button>
              </td>
              <td class="whitespace-nowrap">{active(item.latest) ? "running" : ago(item.latest.startedAt)}</td>
              <td class="tabular-nums">{item.runs}</td>
              <td class={["tabular-nums", item.errors > 0 && "text-studio-danger"]}>{Math.round(item.errors / item.runs * 100)}%</td>
              <td class="whitespace-nowrap tabular-nums">{duration(item.p50)}</td>
            </tr>
          {/each}
        </tbody>
      </StudioTable>
    {/if}
  {/if}
</div>
