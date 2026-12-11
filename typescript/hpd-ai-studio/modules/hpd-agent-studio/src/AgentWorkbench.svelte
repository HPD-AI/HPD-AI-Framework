<script lang="ts">
  import type {
    AgentCapabilitiesDto, AgentDefinitionDto, AgentRunConfig, ProviderDescriptorDto, ThreadExecutionDto,
  } from "@hpd-research/hpd-agent-client";
  import { HpdApiError } from "@hpd-research/hpd-agent-client";
  import {
    createThreadEventLogExtension,
    createThreadState,
    createThreadUsageExtension,
    getThreadEventLog,
    getThreadUsage,
    getThreadActivityPhase,
    getThreadUsageTotal,
    getTurnUsage,
    Message,
    MessageParts,
    ThreadComposer,
    ThreadScrollToBottom,
    ThreadTimeline,
    ThreadTimelineViewport,
    ThreadWorkParts,
    type ThreadState,
    type ThreadStateSnapshot,
  } from "@hpd-research/hpd-agent-headless-ui-svelte";
  import { StudioButton, StudioNotice, StudioTabs } from "@hpd-research/hpd-studio-design";
  import { chatModel, chatModelLabel, runModelsLabel } from "./definition.ts";
  import { readDraft, writeDraft } from "./drafts.ts";
  import ModelPicker from "./ModelPicker.svelte";
  import ModelSettings from "./ModelSettings.svelte";
  import PanelContext from "./PanelContext.svelte";
  import PanelEvents from "./PanelEvents.svelte";
  import PanelTurn from "./PanelTurn.svelte";
  import { applicableSettings, chatSettings, readSettings, settingsSurface, type ModelSettingsSurface, type RunModelSettings } from "./model-settings.ts";
  import type { PickedModel } from "./provider-connections.ts";
  import { isChatModel, readProviderModels } from "./provider-setup.ts";
  import { usageDetail, usageSummary, type UsageCatalogs } from "./usage-display.ts";
  import { requireAgentStudioRuntime } from "./runtime-context.ts";

  const sectionClass = "border-b border-studio-line px-4 py-3.5 last:border-b-0";
  const headingClass = "mb-2 text-body-sm font-semibold";
  const chipClass = "inline-flex items-center gap-1.5 rounded-studio-xs bg-studio-panel-soft px-1.5 py-0.5 font-mono text-xs text-studio-ink-soft";

  let { agent }: { agent: AgentDefinitionDto } = $props();

  const runtime = requireAgentStudioRuntime();
  const client = runtime.agentClient;

  const agentId = $derived(agent.id);
  const agentName = $derived(agent.config.name || agent.id);
  let capabilities = $state<AgentCapabilitiesDto | null>(null);
  let threadRuns: ThreadExecutionDto[] = $state([]);
  // A new chat is a draft: no session exists until its first message is sent, as in the HPD-OS TUI.
  let draftText = $state("");
  let draftBusy = $state(false);
  // The draft's message, sent once the session it created is open.
  let firstMessage: { text: string; runConfig: AgentRunConfig | undefined } | null = null;
  // The open thread and the per-run model survive the page being mounted again.
  interface ChatState { sessionId: string; threadId: string; runProvider: string; runModel: string; runBackend?: string; runSettings?: RunModelSettings; }
  // svelte-ignore state_referenced_locally
  const kept = readDraft<ChatState>(`chat:${agent.id}`);
  let sessionId = $state(kept?.sessionId ?? "");
  let threadId = $state(kept?.threadId ?? "");
  let loadError = $state("");
  let thread = $state<ThreadState | null>(null);
  let snapshot = $state<ThreadStateSnapshot | null>(null);
  // The agent panel sits beside the chat when the workbench has room, and opens over it when it does not.
  let width = $state(0);
  let panelChoice = $state<boolean | null>(null);
  const wide = $derived(width >= 896);
  // Once open, the panel sits beside the chat and narrows it; it covers the chat only when there is no room for both.
  const beside = $derived(width >= 640);
  const panelOpen = $derived(panelChoice ?? wide);
  // The panel's views. The tab row stays put; each view scrolls, and its long lists scroll inside their own areas.
  type PanelTab = "agent" | "context" | "turn" | "events";
  const panelTabs: readonly { id: PanelTab; label: string }[] = [
    { id: "agent", label: "Agent" }, { id: "context", label: "Context" }, { id: "turn", label: "Turn" }, { id: "events", label: "Events" },
  ];
  let panelTab = $state<PanelTab>("agent");
  // The chat fills the page below the agent's tabs: every pixel from its top edge to the bottom of the window.
  let frame = $state<HTMLElement | null>(null);
  let frameTop = $state(0);
  $effect(() => {
    if (!frame) return;
    const element = frame;
    const measure = () => { frameTop = element.getBoundingClientRect().top + window.scrollY; };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(document.documentElement);
    return () => observer.disconnect();
  });

  // Draft when asked for, or when there is nothing to list yet.
  // The chat is a new session until one is picked on the Sessions tab or the first message creates it.
  const showDraft = $derived(!thread && !sessionId);
  const busy = $derived(snapshot?.activity.status === "working" || snapshot?.activity.status === "requesting");
  // Working with nothing on screen: just after sending, or between steps. Everything else shows itself.
  const thinking = $derived(snapshot ? getThreadActivityPhase(snapshot.projection) === "thinking" : false);
  // Each turn's usage, shown under its reply. Prices come from each provider's models.dev catalog, read once per
  // provider the session's usage names.
  const usageTotal = $derived(snapshot ? getThreadUsageTotal(snapshot.projection) : null);
  let usageCatalogs = $state<UsageCatalogs>({});
  $effect(() => {
    if (!usageTotal) return;
    for (const key of new Set(usageTotal.models.map(model => model.providerKey).filter((value): value is string => !!value))) {
      if (key in usageCatalogs) continue;
      usageCatalogs = { ...usageCatalogs, [key]: null };
      runtime.client.listProviderModels(key)
        .then(result => { usageCatalogs = { ...usageCatalogs, [key]: readProviderModels(result).models.filter(isChatModel) }; })
        .catch(() => { /* Usage shows tokens only. */ });
    }
  });
  /** The usage of the turn whose reply this is, so it shows once, under the turn's last message. */
  function replyUsage(messageId: string) {
    if (!snapshot) return null;
    const work = snapshot.projection.workGroups.find(group => group.finalMessageId === messageId);
    return work ? getTurnUsage(snapshot.projection, work.turnId) : null;
  }

  // Stop was pressed and the run has not ended yet: say so at once, since ending can take a moment.
  let stopping = $state(false);
  $effect(() => {
    if (!busy) stopping = false;
  });
  function stop() {
    if (!thread || stopping) return;
    stopping = true;
    thread.interrupt().catch(() => { stopping = false; });
  }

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
  let runBackend = $state(kept?.runBackend ?? "");
  // Reasoning, temperature and output length for this chat's runs, kept when the model changes; a setting the new
  // model lacks is kept but not sent.
  let runSettings = $state<RunModelSettings>(readSettings(kept?.runSettings));
  let settingsFor = $state<ModelSettingsSurface>(settingsSurface(null));
  $effect(() => { writeDraft(`chat:${agentId}`, { sessionId, threadId, runProvider, runModel, runBackend, runSettings } satisfies ChatState); });
  const chatProviders = $derived(providers.filter(provider => provider.families.includes("Chat")));
  // No authentication is sent: the run uses the backend's default connection, chosen on the Providers page.
  // Settings with no model picked name the agent's own provider and model: a run's chat config is a whole client, not
  // a patch on the agent's, while its options still layer over the agent's.
  const sentSettings = $derived(chatSettings(applicableSettings(runSettings, settingsFor)));
  const settingsModel = $derived(runProvider && runModel.trim()
    ? { providerKey: runProvider, modelId: runModel.trim() }
    : !model.inCode && model.provider && model.model ? { providerKey: model.provider, modelId: model.model } : null);
  const runConfig = $derived<AgentRunConfig | undefined>(runProvider && runModel.trim()
    ? { clients: { chat: { provider: { key: runProvider, ...(runBackend ? { backend: runBackend } : {}) }, modelName: runModel.trim(), ...sentSettings } } }
    : settingsModel && Object.keys(sentSettings).length > 0
      ? { clients: { chat: { provider: { key: settingsModel.providerKey }, modelName: settingsModel.modelId, ...sentSettings } } }
      : undefined);
  const picked = $derived<PickedModel | null>(runProvider && runModel.trim()
    ? { providerKey: runProvider, backendKey: runBackend || null, modelId: runModel.trim() } : null);
  const composerModel = $derived(runProvider && runModel.trim() ? `${runProvider} / ${runModel.trim()}` : chatModelLabel(model));

  $effect(() => {
    if (!client) return;
    const signal = new AbortController();
    client.composition.providers({ signal: signal.signal })
      .then(value => { providers = value; })
      .catch(() => { /* The picker stays empty; the agent's own model still runs. */ });
    return () => signal.abort();
  });

  function choose(value: PickedModel | null): void {
    runProvider = value?.providerKey ?? "";
    runBackend = value?.backendKey ?? "";
    runModel = value?.modelId ?? "";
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
    const state = createThreadState({ client, sessionId, threadId, runAgentId: agentId, extensions: [createThreadUsageExtension(), createThreadEventLogExtension()] });
    thread = state;
    const unsubscribe = state.subscribe(value => { snapshot = value; });
    void state.start({ includeExecutions: true }).then(() => {
      const first = firstMessage;
      firstMessage = null;
      if (first) void state.sendMessage({ contents: [{ $type: "text", text: first.text }] }, { runConfig: first.runConfig })
        .catch(error => { loadError = message(error); });
    }, error => {
      // A session kept from an earlier visit can be gone (an in-memory store restarted): start a draft instead of a
      // thread that silently drops what is sent to it.
      if (error instanceof HpdApiError && error.status === 404) { closeThread(); return; }
      loadError = message(error);
    });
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
      capabilities = await client.agents.capabilities(agentId, { signal });
    } catch (error) {
      if (!signal.aborted) loadError = message(error);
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
  }

  /** Creates the session the draft becomes, then sends the draft's message on its main thread. */
  async function sendDraft(): Promise<void> {
    const text = draftText.trim();
    if (!client || !text || draftBusy) return;
    draftBusy = true;
    loadError = "";
    try {
      const { session, thread } = await client.sessions.create({}, { agentId });
      firstMessage = { text, runConfig };
      draftText = "";
      openThread(session.id, thread.id);
    } catch (error) {
      loadError = message(error);
    } finally {
      draftBusy = false;
    }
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
</script>

{#if !client}
  <StudioNotice tone="warning" title="Chat is unavailable">
    <p>The host does not expose the agent API to Studio. Map it with <code>MapHPDAgent()</code> and protect it with <code>RequireStudioAuthorization()</code>.</p>
  </StudioNotice>
{:else}
  <!-- Full bleed: out of the page's centred column to the work area's edges (100cqw is the shell's work area), and
       down past the page's bottom padding to the bottom of the window. -->
  <div bind:this={frame} bind:clientWidth={width} style:height={`max(28rem, calc(100dvh - ${frameTop}px))`}
    class={["relative -mb-5 ml-[calc(50%-50cqw)] grid w-[100cqw] grid-cols-1 border-t border-studio-line @2xl:-mb-8", beside && panelOpen && "grid-cols-[minmax(0,1fr)_20rem]"]}>
    <section class="grid min-h-0 grid-rows-[auto_auto_minmax(0,1fr)_auto] overflow-hidden bg-studio-panel" aria-label="Chat">
      <header class="flex items-center gap-2 border-b border-studio-line px-4 py-2 @2xl:px-8">
        <div class="flex min-w-0 flex-wrap items-center gap-2">
          {#if showDraft}
            <span class="text-body-sm text-studio-muted">New session · starts when you send</span>
          {:else}
            <span class="truncate font-mono text-body-sm text-studio-muted" title={sessionId}>Session {shortId(sessionId)} / {threadId}</span>
            <StudioButton class="pointer-coarse:min-h-11" size="small" type="button" onclick={closeThread}>New session</StudioButton>
          {/if}
        </div>
        <StudioButton class="ml-auto shrink-0 whitespace-nowrap pointer-coarse:min-h-11" size="small" variant="ghost" type="button" aria-pressed={panelOpen} onclick={() => (panelChoice = !panelOpen)}>
          {panelOpen ? "Hide details" : "Show details"}
        </StudioButton>
      </header>

      {#if loadError}
        <div class="px-3.5 pt-3"><StudioNotice tone="danger" title="Something failed">{loadError}</StudioNotice></div>
      {:else}
        <div></div>
      {/if}

      {#if showDraft}
        <div class="overflow-auto px-6 pt-6 pb-3">
          <p class="my-16 text-center text-studio-muted">Ask {agentName} something.</p>
        </div>
      {:else if !thread}
        <p class="px-6 py-16 text-center text-body-sm text-studio-muted" role="status">Opening session…</p>
      {:else}
        <ThreadTimelineViewport {thread} class="relative overflow-auto px-4 pt-5 pb-2" ariaLabel={`Conversation with ${agentName}`}>
          <ThreadTimeline {thread} class="studio-chat mx-auto max-w-[48rem]">
            {#snippet empty()}
              <p class="my-16 text-center text-studio-muted">Ask {agentName} something.</p>
            {/snippet}
            {#snippet message({ message })}
              <Message {message} showActions>
                {#snippet children({ message })}
                  <MessageParts {message} />
                {/snippet}
              </Message>
              {@const turnUsage = replyUsage(message.id)}
              {#if turnUsage}
                <p data-studio-turn-usage title={usageDetail(turnUsage.usage, turnUsage.models)}>{usageSummary(turnUsage.usage, turnUsage.models, usageCatalogs)}</p>
              {/if}
            {/snippet}
            <!-- A turn's work as flat rows: reasoning, tools and the reply as it streams, without a box around them. -->
            {#snippet work({ work })}
              <div data-hpd-thread-work-group data-work-id={work.id} data-work-status={work.status} aria-label={work.label}>
                <!-- Every run of calls is one row, even a single call, so a run that grows only changes its text. -->
                <ThreadWorkParts {work} groupTools={{ minSize: 1 }} />
                {#if work.status === "cancelled"}<p data-studio-work-stopped>Stopped</p>{/if}
                {#if work.error}<p data-hpd-thread-work-error>{work.error}</p>{/if}
              </div>
            {/snippet}
          </ThreadTimeline>
          {#if stopping}
            <div class="studio-chat mx-auto mt-[1.125rem] max-w-[48rem]"><p data-studio-thinking data-stopping role="status">Stopping</p></div>
          {:else if thinking}
            <div class="studio-chat mx-auto mt-[1.125rem] max-w-[48rem]"><p data-studio-thinking role="status">Thinking</p></div>
          {/if}
          <ThreadScrollToBottom class="studio-button studio-button-sm sticky bottom-2 mx-auto mt-2 flex w-fit rounded-full shadow-sm data-[at-bottom]:hidden">Jump to latest</ThreadScrollToBottom>
        </ThreadTimelineViewport>
      {/if}

      {#if showDraft}
        <form class="px-4 pt-1 pb-4" onsubmit={event => { event.preventDefault(); void sendDraft(); }}>
          <div class="studio-composer">
            <textarea rows="1" bind:value={draftText}
              placeholder={`Message ${agentName}`} aria-label={`Message ${agentName}`} disabled={draftBusy}
              onkeydown={event => { if (event.key === "Enter" && !event.shiftKey && !event.isComposing) { event.preventDefault(); void sendDraft(); } }}></textarea>
            <div data-composer-actions>
              {@render modelPicker()}
              <button class="studio-send" type="submit" aria-label="Send message" disabled={!draftText.trim() || draftBusy}>{@render arrowUp()}</button>
            </div>
          </div>
        </form>
      {:else if thread}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <div oninput={() => { if (snapshot?.error) thread?.clearError(); }} class="px-4 pt-1 pb-4 [&_[data-hpd-thread-composer]]:studio-composer">
          <!-- The thread's blocking error: sending waits until it is dismissed. Each failed run keeps its own error in the
               timeline, so typing the next message dismisses it too. -->
          {#if snapshot?.error}
            <div class="studio-status studio-status-danger mx-auto mb-2 flex max-w-[48rem] items-start gap-3" role="alert">
              <div class="min-w-0">
                <strong class="block text-body font-semibold">The run failed</strong>
                <p class="mt-0.5 text-body-sm text-studio-ink-soft">{snapshot.error}</p>
              </div>
              <StudioButton class="ml-auto pointer-coarse:min-h-11" size="small" variant="ghost" type="button" onclick={() => thread?.clearError()}>Dismiss</StudioButton>
            </div>
          {/if}
          <ThreadComposer {thread} {runConfig} placeholder={`Message ${agentName}`} minRows={1} maxRows={8}>
            {#snippet children({ props })}
              <div data-composer-actions>
                {@render modelPicker()}
                {#if busy}
                  <button class="studio-send" type="button" aria-label={stopping ? "Stopping" : "Stop"} title={stopping ? "Stopping" : "Stop"} disabled={stopping} onclick={stop}>{@render stopSquare()}</button>
                {:else}
                  <button {...props.submit} class="studio-send" aria-label="Send message">{@render arrowUp()}</button>
                {/if}
              </div>
            {/snippet}
          </ThreadComposer>
        </div>
      {/if}
    </section>

    {#if panelOpen}
      <aside class={["flex min-h-0 flex-col border-l border-studio-line bg-studio-panel", !beside && "absolute inset-y-0 right-0 z-10 w-[min(20rem,calc(100%-2rem))] shadow-lg"]} aria-label="Agent details">
        <div class="flex shrink-0 items-end gap-2 px-4 pt-2">
          <div class="min-w-0 flex-1"><StudioTabs label="Details" items={panelTabs} value={panelTab} onchange={(next: PanelTab) => (panelTab = next)} /></div>
          {#if !beside}
            <button class="mb-1.5 inline-flex size-8 shrink-0 cursor-pointer items-center justify-center rounded-studio-sm text-studio-muted hover:bg-studio-panel-soft hover:text-studio-ink pointer-coarse:size-11" type="button" aria-label="Close details" onclick={() => (panelChoice = false)}>✕</button>
          {/if}
        </div>
        <div class="min-h-0 flex-1 overflow-y-auto" role="tabpanel" aria-label={panelTabs.find(tab => tab.id === panelTab)?.label}>
        {#if panelTab !== "agent"}
          {#if !snapshot}
            <p class="px-4 py-3.5 text-body-sm text-studio-muted">Start a chat to see its {panelTab === "events" ? "events" : panelTab === "turn" ? "turns" : "usage"}.</p>
          {:else if panelTab === "context"}
            <PanelContext usage={getThreadUsage(snapshot.projection)} catalogs={usageCatalogs} />
          {:else if panelTab === "turn"}
            <PanelTurn projection={snapshot.projection} />
          {:else}
            <PanelEvents log={getThreadEventLog(snapshot.projection)} />
          {/if}
        {:else}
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
        {/if}
        </div>
      </aside>
    {/if}
  </div>
{/if}

{#snippet arrowUp()}
  <svg viewBox="0 0 16 16" width="16" height="16" aria-hidden="true"><path d="M8 13V3M3.5 7.5 8 3l4.5 4.5" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round"/></svg>
{/snippet}

{#snippet stopSquare()}
  <svg viewBox="0 0 16 16" width="12" height="12" aria-hidden="true"><rect x="2" y="2" width="12" height="12" rx="2" fill="currentColor"/></svg>
{/snippet}

{#snippet modelPicker()}
  {#if model.inCode}
    <span title="This code agent's chat client is a process-local part. It replaces a provider client, including one chosen for a run.">{composerModel}</span>
  {:else if chatProviders.length === 0}
    <span>{composerModel}</span>
  {:else}
    <ModelPicker providers={chatProviders} agent={model} value={picked} onchange={choose} />
  {/if}
  {#if settingsModel}
    <ModelSettings providerKey={settingsModel.providerKey} modelId={settingsModel.modelId} value={runSettings}
      onchange={next => { runSettings = next; }} onsurface={next => { settingsFor = next; }} />
  {/if}
{/snippet}
