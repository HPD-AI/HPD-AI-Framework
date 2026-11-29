<script lang="ts">
  import type {
    AgentCapabilitiesDto, AgentDefinitionDto, AgentRunConfig, ProviderDescriptorDto, ThreadExecutionDto,
  } from "@hpd-research/hpd-agent-client";
  import {
    createRuntimeRequestActions,
    createThreadState,
    ThreadComposer,
    type ThreadState,
    type ThreadStateSnapshot,
  } from "@hpd-research/hpd-agent-headless-ui-svelte";
  import type { RuntimeRequestActions } from "@hpd-research/hpd-agent-headless-ui-svelte";
  import { StudioButton, StudioNotice } from "@hpd-research/hpd-studio-design";
  import { chatModel, chatModelLabel, runModelsLabel } from "./definition.ts";
  import { readDraft, writeDraft } from "./drafts.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  type TimelineItem = ThreadStateSnapshot["timeline"][number];
  type Message = Extract<TimelineItem, { type: "message" }>["message"];
  type ThreadWorkGroup = Extract<TimelineItem, { type: "work" }>["work"];
  type RuntimeRequest = Extract<TimelineItem, { type: "runtime-request" }>["request"];

  const sectionClass = "border-b border-studio-line px-4 py-3.5 last:border-b-0";
  const headingClass = "mb-2 text-body-sm font-semibold";
  const chipClass = "inline-flex items-center gap-1.5 rounded-studio-xs bg-studio-panel-soft px-1.5 py-0.5 font-mono text-xs text-studio-ink-soft";
  const ioClass = "whitespace-pre-wrap break-words border-t border-studio-line bg-studio-panel-soft px-3 py-2.5 font-mono text-xs text-studio-ink-soft";

  let { agent }: { agent: AgentDefinitionDto } = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  const agentId = $derived(agent.id);
  const agentName = $derived(agent.config.name || agent.id);
  let capabilities = $state<AgentCapabilitiesDto | null>(null);
  // Where this agent has run: its executions, newest first, grouped by session and thread.
  let executions: ThreadExecutionDto[] = $state([]);
  let threadRuns: ThreadExecutionDto[] = $state([]);
  // The open thread and the per-run model survive the page being mounted again.
  interface ChatState { sessionId: string; threadId: string; runProvider: string; runModel: string; }
  // svelte-ignore state_referenced_locally
  const kept = readDraft<ChatState>(`chat:${agent.id}`);
  let sessionId = $state(kept?.sessionId ?? "");
  let threadId = $state(kept?.threadId ?? "");
  const sessions = $derived(groupBySession(executions));
  let loadError = $state("");
  let thread = $state<ThreadState | null>(null);
  let snapshot = $state<ThreadStateSnapshot | null>(null);
  // The agent panel sits beside the chat when the workbench has room, and opens over it when it does not.
  let width = $state(0);
  let panelChoice = $state<boolean | null>(null);
  const wide = $derived(width >= 896);
  const panelOpen = $derived(panelChoice ?? wide);
  let expanded: Record<string, boolean> = $state({});

  const busy = $derived(Boolean(snapshot?.activeTools.length) || snapshot?.textSubmissionState.canSubmit === false);

  // The thread's runs, by every agent, re-read whenever its latest run starts or changes status.
  const runKey = $derived(`${snapshot?.projection.threadExecution?.threadExecutionId ?? ""}:${snapshot?.projection.threadExecution?.status ?? ""}`);
  $effect(() => {
    void runKey;
    if (!client || !sessionId || !threadId) return;
    const signal = new AbortController();
    client.api.executions.listThreadExecutions({ sessionId, threadId }, { signal: signal.signal })
      .then(value => { threadRuns = [...value].reverse(); })
      .catch(error => { if (!signal.signal.aborted) loadError = message(error); });
    return () => signal.abort();
  });
  const model = $derived(chatModel(agent));
  // A per-run model: sent as runConfig.clients with each message while it is chosen; the definition is unchanged.
  let providers = $state<ProviderDescriptorDto[]>([]);
  let runProvider = $state(kept?.runProvider ?? "");
  let runModel = $state(kept?.runModel ?? "");
  $effect(() => { writeDraft(`chat:${agentId}`, { sessionId, threadId, runProvider, runModel } satisfies ChatState); });
  const chatProviders = $derived(providers.filter(provider => provider.families.includes("Chat")));
  const runProviderModels = $derived(chatProviders.find(provider => provider.key === runProvider)?.models ?? []);
  const runConfig = $derived<AgentRunConfig | undefined>(runProvider && runModel.trim()
    ? { clients: { chat: { provider: { key: runProvider }, modelName: runModel.trim() } } }
    : undefined);
  const composerModel = $derived(runConfig ? `${runProvider} / ${runModel.trim()}` : chatModelLabel(model));

  $effect(() => {
    if (!client) return;
    const signal = new AbortController();
    client.composition.providers({ signal: signal.signal })
      .then(value => { providers = value; })
      .catch(() => { /* The picker stays empty; the agent's own model still runs. */ });
    return () => signal.abort();
  });

  function chooseProvider(key: string): void {
    runProvider = key;
    const models = chatProviders.find(provider => provider.key === key)?.models ?? [];
    runModel = models[0]?.id ?? "";
  }

  $effect(() => {
    if (!client || !agentId) return;
    const signal = new AbortController();
    void loadAgent(signal.signal);
    return () => signal.abort();
  });

  // One thread state per selected thread; the previous one is disposed.
  $effect(() => {
    if (!client || !sessionId || !threadId) return;
    const state = createThreadState({ client, sessionId, threadId, runAgentId: agentId });
    thread = state;
    const unsubscribe = state.subscribe(value => { snapshot = value; });
    void state.start({ includeExecutions: true }).catch(error => { loadError = message(error); });
    return () => {
      unsubscribe();
      void state.dispose();
      thread = null;
      snapshot = null;
    };
  });

  async function loadAgent(signal: AbortSignal): Promise<void> {
    if (!client) return;
    try {
      [capabilities, executions] = await Promise.all([
        client.agents.capabilities(agentId, { signal }),
        client.agents.executions(agentId, {}, { signal }),
      ]);
    } catch (error) {
      if (!signal.aborted) loadError = message(error);
    }
  }

  async function refreshExecutions(): Promise<void> {
    if (!client) return;
    try {
      executions = await client.agents.executions(agentId);
    } catch (error) {
      loadError = message(error);
    }
  }

  function openThread(session: string, thread: string): void {
    threadRuns = [];
    sessionId = session;
    threadId = thread;
  }

  function closeThread(): void {
    sessionId = "";
    threadId = "";
    threadRuns = [];
    void refreshExecutions();
  }

  async function newSession(): Promise<void> {
    if (!client) return;
    try {
      const { session } = await client.sessions.create({}, { agentId });
      openThread(session.id, "main");
    } catch (error) {
      loadError = message(error);
    }
  }

  interface ThreadRuns { threadId: string; runs: ThreadExecutionDto[]; }
  interface SessionRuns { sessionId: string; lastRun: string; threads: ThreadRuns[]; }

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

  function message(error: unknown): string {
    return error instanceof Error ? error.message : String(error);
  }

  function shortId(value: string): string {
    return value.length > 10 ? `${value.slice(0, 8)}…` : value;
  }

  function json(value: unknown): string {
    if (value === undefined || value === null) return "";
    if (typeof value === "string") return value;
    try { return JSON.stringify(value, null, 2); } catch { return String(value); }
  }

  function duration(start?: Date, end?: Date): string {
    if (!start || !end) return "";
    const ms = end.getTime() - start.getTime();
    return ms < 1000 ? `${Math.max(0, Math.round(ms))} ms` : `${(ms / 1000).toFixed(1)} s`;
  }
</script>

{#if !client}
  <StudioNotice tone="warning" title="Chat is unavailable">
    <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
  </StudioNotice>
{:else}
  <div bind:clientWidth={width}
    class={["relative grid h-[calc(100dvh-11rem)] min-h-[28rem] grid-cols-1 gap-3", wide && panelOpen && "grid-cols-[minmax(0,1fr)_20rem]"]}>
    <section class="studio-panel grid min-h-0 grid-rows-[auto_auto_minmax(0,1fr)_auto] overflow-hidden !p-0" aria-label="Chat">
      <header class="flex items-center gap-2 border-b border-studio-line px-3.5 py-2.5">
        <div class="flex min-w-0 flex-wrap items-center gap-2">
          {#if thread}
            <StudioButton class="pointer-coarse:min-h-11" size="small" type="button" onclick={closeThread}>← Sessions</StudioButton>
            <span class="truncate font-mono text-body-sm text-studio-muted">Session {shortId(sessionId)} / {threadId}</span>
          {:else}
            <h2 class="text-body font-semibold">Sessions</h2>
            <span class="text-body-sm text-studio-muted">where {agentName} has run</span>
          {/if}
          <StudioButton class="pointer-coarse:min-h-11" size="small" type="button" onclick={() => void newSession()}>New session</StudioButton>
        </div>
        <StudioButton class="ml-auto pointer-coarse:min-h-11" size="small" type="button" aria-pressed={panelOpen} onclick={() => (panelChoice = !panelOpen)}>
          {panelOpen ? "Hide details" : "Show details"}
        </StudioButton>
      </header>

      {#if loadError}
        <div class="px-3.5 pt-3"><StudioNotice tone="danger" title="Something failed">{loadError}</StudioNotice></div>
      {:else}
        <div></div>
      {/if}

      <div class="overflow-auto px-6 pt-6 pb-3">
        <div class="mx-auto grid max-w-[46rem] gap-3.5">
          {#if !thread}
            {#if sessions.length === 0}
              <p class="my-16 text-center text-studio-muted">{agentName} has not run yet. Start a session to talk to it.</p>
            {/if}
            {#each sessions as session (session.sessionId)}
              <section class="overflow-hidden rounded-studio border border-studio-line" aria-label={`Session ${session.sessionId}`}>
                <header class="flex items-center gap-2 border-b border-studio-line bg-studio-panel-soft px-3 py-2">
                  <span class="font-mono text-body-sm">Session {shortId(session.sessionId)}</span>
                  <span class="ml-auto text-xs text-studio-muted">Last run {when(session.lastRun)}</span>
                </header>
                {#each session.threads as item (item.threadId)}
                  {@const last = item.runs[0]!}
                  <button type="button" class="flex w-full cursor-pointer items-center gap-3 border-b border-studio-line px-3 py-2.5 text-left last:border-b-0 hover:bg-studio-panel-soft pointer-coarse:min-h-11"
                    onclick={() => openThread(session.sessionId, item.threadId)}>
                    <span class="min-w-0 truncate font-mono text-body-sm">{item.threadId}</span>
                    <span class="text-xs text-studio-muted">{item.runs.length} {item.runs.length === 1 ? "run" : "runs"}</span>
                    <span class={["ml-auto text-xs", statusTone(last.status)]}>{last.status}</span>
                    <span class="text-xs text-studio-muted">{when(last.startedAt)}</span>
                  </button>
                {/each}
              </section>
            {/each}
          {:else}
            {#if (snapshot?.timeline.length ?? 0) === 0}
              <p class="my-16 text-center text-studio-muted">Ask {agentName} something.</p>
            {/if}
            {#each snapshot?.timeline ?? [] as item (item.id)}
              {#if item.type === "message"}
                {@render messageItem(item.message)}
              {:else if item.type === "work"}
                {@render workItem(item.work)}
              {:else if item.type === "runtime-request"}
                {@render requestItem(item.request, createRuntimeRequestActions(item.request, thread))}
              {/if}
            {/each}
          {/if}
        </div>
      </div>

      {#if thread}
        <div class="px-6 pt-2 pb-4 [&_[data-hpd-thread-composer]]:mx-auto [&_[data-hpd-thread-composer]]:max-w-[46rem] [&_[data-hpd-thread-composer]]:rounded-[0.875rem] [&_[data-hpd-thread-composer]]:border [&_[data-hpd-thread-composer]]:border-studio-line [&_[data-hpd-thread-composer]]:bg-studio-panel [&_[data-hpd-thread-composer]]:py-2.5 [&_[data-hpd-thread-composer]]:pr-2.5 [&_[data-hpd-thread-composer]]:pl-3.5 [&_[data-hpd-thread-composer]:focus-within]:border-studio-accent-line [&_[data-hpd-thread-composer-textarea]]:block [&_[data-hpd-thread-composer-textarea]]:w-full [&_[data-hpd-thread-composer-textarea]]:resize-none [&_[data-hpd-thread-composer-textarea]]:bg-transparent [&_[data-hpd-thread-composer-textarea]]:text-studio-ink [&_[data-hpd-thread-composer-textarea]]:outline-none">
          <ThreadComposer {thread} {runConfig} placeholder={`Message ${agentName}`} minRows={1} maxRows={8}>
            {#snippet children({ props })}
              <div class="mt-1.5 flex flex-wrap items-center gap-x-3 gap-y-1.5 text-body-sm text-studio-muted">
                {@render modelPicker()}
                {#if busy}<span>Working…</span>{/if}
                <StudioButton {...props.submit} class="ml-auto pointer-coarse:min-h-11" variant="primary" size="small">Send message</StudioButton>
              </div>
            {/snippet}
          </ThreadComposer>
        </div>
      {/if}
    </section>

    {#if panelOpen}
      <aside class={["studio-panel min-h-0 overflow-auto !p-0", !wide && "absolute inset-y-0 right-0 z-10 w-[min(20rem,calc(100%-2rem))] shadow-lg"]} aria-label="Agent details">
        <section class={[sectionClass, "relative"]}>
          {#if !wide}
            <button class="absolute top-2 right-2 inline-flex size-8 cursor-pointer items-center justify-center rounded-studio-sm text-studio-muted hover:bg-studio-panel-soft hover:text-studio-ink pointer-coarse:size-11" type="button" aria-label="Close details" onclick={() => (panelChoice = false)}>✕</button>
          {/if}
          <h2 class="text-heading font-bold">{agentName}</h2>
          <p class="mt-1 text-body-sm text-studio-muted"><code class="font-mono">{agentId}</code> · {agent.source === "Stored" ? "Stored" : "Code"}</p>
        </section>
        {#if thread}
          <section class={sectionClass}>
            <h3 class={headingClass}>Runs on this thread <span class="font-normal text-studio-muted">{threadRuns.length || ""}</span></h3>
            {#if threadRuns.length === 0}<p class="text-body-sm text-studio-muted">None yet</p>{/if}
            <ol class="grid gap-1.5">
              {#each threadRuns as run (run.threadExecutionId)}
                <li class="grid grid-cols-[1fr_auto] gap-x-2 text-body-sm">
                  <span class="truncate font-mono" title={run.threadExecutionId}>{run.agentId === agentId ? agentName : run.agentId}</span>
                  <span class={["text-xs", statusTone(run.status)]}>{run.status}</span>
                  <span class="col-span-2 truncate font-mono text-xs text-studio-ink-soft" title={runModelsLabel(run)}>{runModelsLabel(run)}</span>
                  <span class="col-span-2 text-xs text-studio-muted">{when(run.startedAt)}{#if run.error?.message} · {run.error.message}{/if}</span>
                </li>
              {/each}
            </ol>
          </section>
        {/if}
        <section class={sectionClass}>
          <h3 class={headingClass}>Model</h3>
          <dl class="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-body-sm">
            {#if model.inCode}
              <dt class="text-studio-muted">Client</dt><dd class="text-right">Set in code</dd>
            {:else}
              <dt class="text-studio-muted">Provider</dt><dd class="text-right font-mono text-xs">{model.provider || "—"}</dd>
              <dt class="text-studio-muted">Model</dt><dd class="text-right font-mono text-xs">{model.model || "—"}</dd>
            {/if}
            <dt class="text-studio-muted">Max iterations</dt><dd class="text-right">{agent.config.maxAgenticIterations ?? "—"}</dd>
          </dl>
        </section>
        <section class={sectionClass}>
          <h3 class={headingClass}>Tools <span class="font-normal text-studio-muted">{capabilities ? capabilities.harnesses.reduce((n, h) => n + h.functions.length, 0) + capabilities.standalone.functions.length : ""}</span></h3>
          {#each capabilities?.harnesses ?? [] as harness, index (harness.id)}
            <p class={["mb-1.5 text-xs text-studio-muted", index > 0 && "mt-2"]}>{harness.name}{#if harness.collapsed}<span class="text-studio-disabled"> · collapsed</span>{/if}</p>
            <div class="flex flex-wrap gap-1.5">
              {#each harness.functions as fn (fn.id)}
                <span class={[chipClass, fn.collapsed && "!bg-transparent border border-dashed border-studio-line-strong !text-studio-muted"]} title={fn.description}>{#if fn.requiresPermission}<i class="size-1.5 rounded-full bg-studio-warning" aria-label="Needs approval"></i>{/if}{fn.name}</span>
              {/each}
            </div>
          {/each}
          {#if capabilities && capabilities.standalone.functions.length > 0}
            <p class="mt-2 mb-1.5 text-xs text-studio-muted">Registered directly</p>
            <div class="flex flex-wrap gap-1.5">{#each capabilities.standalone.functions as fn (fn.id)}<span class={chipClass}>{fn.name}</span>{/each}</div>
          {/if}
          {#if capabilities && capabilities.harnesses.length === 0 && capabilities.standalone.functions.length === 0}
            <p class="text-body-sm text-studio-muted">None</p>
          {/if}
        </section>
        <section class={sectionClass}>
          <h3 class={headingClass}>Subagents</h3>
          {#if capabilities && (capabilities.standalone.subAgents.length > 0 || capabilities.harnesses.some(h => h.subAgents.length > 0))}
            <div class="flex flex-wrap gap-1.5">
              {#each capabilities.standalone.subAgents as fn (fn.id)}<span class={chipClass}>{fn.name}</span>{/each}
              {#each capabilities.harnesses.flatMap(h => h.subAgents) as name (name)}<span class={chipClass}>{name}</span>{/each}
            </div>
          {:else}<p class="text-body-sm text-studio-muted">None</p>{/if}
        </section>
        <section class={sectionClass}>
          <h3 class={headingClass}>Instructions</h3>
          <p class="whitespace-pre-wrap text-body-sm text-studio-ink-soft">{agent.config.systemInstructions || "None"}</p>
        </section>
      </aside>
    {/if}
  </div>
{/if}

{#snippet messageItem(item: Message)}
  {#if item.role === "user"}
    <div class="flex justify-end"><div class="max-w-[85%] whitespace-pre-wrap rounded-[0.875rem] bg-studio-panel-soft px-3.5 py-2.5">{item.content}</div></div>
  {:else if item.content}
    <div>
      <p class="mb-1 text-xs font-medium text-studio-muted">{agentName}</p>
      <div class="whitespace-pre-wrap text-body">{item.content}</div>
    </div>
  {/if}
{/snippet}

{#snippet workItem(group: ThreadWorkGroup)}
  {#each group.parts as part (part.id)}
    {#if part.type === "tool"}
      {@const tool = part.tool}
      <div class="overflow-hidden rounded-studio border border-studio-line">
        <button type="button" class="flex w-full cursor-pointer items-center gap-2 px-3 py-2 text-left hover:bg-studio-panel-soft" aria-expanded={!!expanded[tool.callId]}
          onclick={() => (expanded[tool.callId] = !expanded[tool.callId])}>
          <span class={["w-4 text-xs", tool.status === "complete" ? "text-studio-good" : tool.status === "error" ? "text-studio-danger" : "text-studio-muted"]} aria-hidden="true">{tool.status === "complete" ? "✓" : tool.status === "error" ? "!" : "…"}</span>
          <span class="font-mono text-body-sm">{tool.name}</span>
          {#if tool.toolharnessName}<span class="text-xs text-studio-muted">{tool.toolharnessName}</span>{/if}
          <span class="ml-auto text-xs text-studio-muted">{duration(tool.startTime, tool.endTime)}</span>
        </button>
        {#if expanded[tool.callId]}
          <pre class={ioClass}>{json(tool.args)}{tool.resultText ? `\n→ ${tool.resultText}` : ""}{tool.error ? `\n✕ ${tool.error}` : ""}</pre>
        {/if}
      </div>
    {:else if part.type === "reasoning" && part.text}
      <p class="text-body-sm italic text-studio-muted">{part.text}</p>
    {/if}
  {/each}
{/snippet}

{#snippet requestItem(request: RuntimeRequest, actions: RuntimeRequestActions)}
  {#if request.kind === "permission"}
    <div class="rounded-studio border border-studio-warning bg-studio-warning-muted p-3">
      <p class="font-semibold">Approve tool call <span class="font-mono text-body-sm">{request.request.functionName ?? request.sourceName}</span></p>
      {#if request.request.arguments}<pre class={[ioClass, "mt-1.5 rounded-studio-sm !border-0"]}>{json(request.request.arguments)}</pre>{/if}
      <div class="mt-2 flex gap-2">
        <StudioButton size="small" variant="primary" type="button" onclick={() => void actions.approve()}>Approve</StudioButton>
        <StudioButton size="small" type="button" onclick={() => void actions.deny()}>Deny</StudioButton>
      </div>
    </div>
  {:else if request.kind === "clarification"}
    <form class="rounded-studio border border-studio-warning bg-studio-warning-muted p-3" onsubmit={event => { event.preventDefault(); const field = new FormData(event.currentTarget).get("answer"); void actions.clarify(String(field ?? "")); }}>
      <p class="mb-2 font-semibold">The agent asks a question</p>
      <input class="studio-input" name="answer" placeholder="Your answer" />
      <div class="mt-2 flex gap-2"><StudioButton size="small" variant="primary" type="submit">Answer</StudioButton></div>
    </form>
  {/if}
{/snippet}

{#snippet modelPicker()}
  {#if model.inCode}
    <span title="This code agent's chat client is a process-local part. It replaces a provider client, including one chosen for a run.">{composerModel}</span>
  {:else if chatProviders.length === 0}
    <span>{composerModel}</span>
  {:else}
    <label class="inline-flex items-center gap-1.5">
      <span class="sr-only">Provider for the next messages</span>
      <select class="max-w-[11rem] rounded-studio-sm border border-studio-line bg-studio-panel px-1.5 py-0.5 text-xs text-studio-ink"
        value={runProvider} onchange={event => chooseProvider(event.currentTarget.value)}>
        <option value="">{chatModelLabel(model)} (agent)</option>
        {#each chatProviders as provider (provider.key)}<option value={provider.key}>{provider.displayName}</option>{/each}
      </select>
    </label>
    {#if runProvider}
      <label class="inline-flex items-center gap-1.5">
        <span class="sr-only">Model for the next messages</span>
        {#if runProviderModels.length > 0}
          <select class="max-w-[13rem] rounded-studio-sm border border-studio-line bg-studio-panel px-1.5 py-0.5 font-mono text-xs text-studio-ink" bind:value={runModel}>
            {#each runProviderModels as item (item.id)}<option value={item.id}>{item.id}</option>{/each}
          </select>
        {:else}
          <input class="w-[11rem] rounded-studio-sm border border-studio-line bg-studio-panel px-1.5 py-0.5 font-mono text-xs text-studio-ink" bind:value={runModel} placeholder="model id" />
        {/if}
      </label>
      <span class="text-xs" title="Sent as runConfig.clients with each message while chosen. The agent's definition does not change.">per run</span>
    {/if}
  {/if}
{/snippet}
