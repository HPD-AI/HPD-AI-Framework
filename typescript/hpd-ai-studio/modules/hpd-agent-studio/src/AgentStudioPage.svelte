<script lang="ts">
  import AgentCatalog from "./AgentCatalog.svelte";
  import AgentPage from "./AgentPage.svelte";
  import AgentTabs from "./AgentTabs.svelte";
  import FunctionDetail from "./FunctionDetail.svelte";
  import HarnessCatalog from "./HarnessCatalog.svelte";
  import HarnessDetail from "./HarnessDetail.svelte";
  import ProviderCatalog from "./ProviderCatalog.svelte";
  import { onMount, untrack } from 'svelte';
  import {
    StudioButton, StudioEmptyState, StudioKeyValue, StudioList, StudioListRow, StudioNotice,
    StudioPageHeader, StudioSection, StudioStats, StudioStatusBadge, StudioTable, StudioTabs
  } from '@hpd-research/hpd-studio-design';
  import type { StudioOutwardResourceAuthority, StudioPageProps } from '@hpd-research/hpd-studio-core';
  import { pageRead } from './page-read.ts';
  import { readEventCatalog, readEventPayload, readExecution,
    readLiveEvent, readMetrics, readSession, readThreadDetail, readThreadKey, readTrace } from './read-model.ts';
  import type { AgentPendingRequestProjection, AgentTraceEventProjection } from './read-model.ts';
  import { requireAgentStudioRuntime, type AgentStudioClient } from './runtime-context.ts';
  import { agentHref, agentsHref } from './routes.ts';
  import { readAgentTabs, scopeOf, showAgent, writeAgentTabs, type AgentTabs as Tabs } from './scope.ts';

  let { route, resource, observation, commands }: StudioPageProps = $props();
  const agentRuntime = requireAgentStudioRuntime();
  const client: AgentStudioClient = agentRuntime.client;
  const pageId = $derived(route.routeId.endsWith('.route') ? route.routeId.slice(0, -6) : route.routeId);
  type SavedObservabilityView = Readonly<{
    id: string;
    name: string;
    section: string;
    query: Readonly<Record<string, string>>;
    createdAt: string;
  }>;
  const observabilityViewSection = $derived(
    pageId === "trace.catalog" || pageId === "trace.detail" ? "traces"
      : pageId === "observability.events" ? "events"
        : pageId === "observability.metrics" ? "metrics"
          : pageId === "observability.overview" ? "overview" : "");
  let phase: "loading" | "ready" | "failed" = $state("loading");
  let payload: unknown = $state(null);
  let failure: string = $state("");
  let savedViews = $state<SavedObservabilityView[]>([]);
  let savedViewName: string = $state("");
  let savedViewMessage: string = $state("");
  let sessionProjection = $derived(readSession(payload));
  let threadProjection = $derived(readThreadDetail(payload));
  let executionProjection = $derived(readExecution(payload)[0] ?? null);
  let traceProjection = $derived(readTrace(payload));
  const initialRouteQuery = untrack(() => route.query);
  // The agent tabs; the active tab's agent scopes these pages (empty for all agents). An agent's own page shows that agent.
  let tabs: Tabs = $state(readAgentTabs(initialRouteQuery));
  const scope = $derived(scopeOf(tabs));
  let traceSessionIdFilter: string = $state(text(initialRouteQuery.sessionId));
  let traceThreadIdFilter: string = $state(text(initialRouteQuery.threadId));
  let traceStateFilter: string = $state(text(initialRouteQuery.state));
  let traceAfterFilter: string = $state(routeMillisecondsToLocalInput(initialRouteQuery.after));
  let traceBeforeFilter: string = $state(routeMillisecondsToLocalInput(initialRouteQuery.before));
  let traceLimitFilter: string = $state(text(initialRouteQuery.limit) || "100");
  let traceTotal = $derived(recordNumber(payload, "total", rows(payload, "items").length));
  let traceOffset = $derived(recordNumber(payload, "offset", Number(text(route.query.offset) || "0")));
  let traceHasMore = $derived(recordBoolean(payload, "hasMore"));
  let metricsProjection = $derived(readMetrics(payload));
  let metricsSessionIdFilter: string = $state(text(initialRouteQuery.sessionId));
  let metricsThreadIdFilter: string = $state(text(initialRouteQuery.threadId));
  let metricsStateFilter: string = $state(text(initialRouteQuery.state));
  let metricsAfterFilter: string = $state(routeMillisecondsToLocalInput(initialRouteQuery.after));
  let metricsBeforeFilter: string = $state(routeMillisecondsToLocalInput(initialRouteQuery.before));
  let eventCatalog = $derived(readEventCatalog(payload));
  let eventSearch: string = $state("");
  let eventSessionIdFilter: string = $state(text(initialRouteQuery.sessionId));
  let eventThreadIdFilter: string = $state(text(initialRouteQuery.threadId));
  let eventTraceIdFilter: string = $state(text(initialRouteQuery.traceId));
  let eventSpanIdFilter: string = $state(text(initialRouteQuery.spanId));
  let eventTypeFilter: string = $state(text(initialRouteQuery.type));
  let eventAfterFilter: string = $state(routeMillisecondsToLocalInput(initialRouteQuery.after));
  let eventBeforeFilter: string = $state(routeMillisecondsToLocalInput(initialRouteQuery.before));
  let eventErrorsOnly: boolean = $state(initialRouteQuery.errors === "true");
  let eventLimitFilter: string = $state(text(initialRouteQuery.limit) || "250");
  let eventTotal = $derived(recordNumber(payload, "total", eventCatalog?.count ?? 0));
  let eventOffset = $derived(recordNumber(payload, "offset", Number(text(initialRouteQuery.offset) || "0")));
  let eventHasMore = $derived(recordBoolean(payload, "hasMore"));
  let liveEvents = $state<AgentTraceEventProjection[]>([]);
  let liveEventCursor: string = $state("");
  let eventStreamPhase: "connecting" | "live" | "paused" | "failed" = $state("connecting");
  let eventTailPaused: boolean = $state(false);
  let eventStreamFailure: string = $state("");
  let eventSubscription: AbortController | null = null;
  let eventPayloadProjection = $state<ReturnType<typeof readEventPayload>>(null);
  let eventPayloadBusy: boolean = $state(false);
  let eventPayloadRequestId: string = $state("");
  let eventPayloadFailure: string = $state("");
  let filteredEvents = $derived([...liveEvents, ...(eventCatalog?.events ?? [])]
    .filter((event, index, values) => values.findIndex(value => value.id === event.id) === index)
    .filter(event => {
    const query = eventSearch.trim().toLowerCase();
    if (!query) return true;
    return [event.type, event.source, event.agentId, event.sessionId, event.threadId,
      event.traceId, event.spanId, ...Object.values(event.attributes)]
      .some(value => value.toLowerCase().includes(query));
  }));
  let commandState: unknown = $state({ kind: "closed" });
  let commandBusy: boolean = $state(false);
  let commandFailure: string = $state("");
  let deleteAccepted: boolean = $state(false);
  let deleteRecursive: boolean = $state(false);
  let deleteBusy: boolean = $state(false);
  let deleteFailure: string = $state("");
  let commandKind = $derived(readCommandKind(commandState));
  let commandPreview = $derived(readCommandPreview(commandState));
  // An agent's page scopes to that agent; with an agent scoped, the Agents list (the all-agents view) opens its page.
  $effect(() => {
    const agentId = pageId === "agent.workspace" ? text(resource?.agentId) : "";
    // Only the page decides this: reading `tabs` here would undo a tab change made on the page.
    if (agentId) untrack(() => { tabs = showAgent(tabs, agentId); writeAgentTabs(tabs); });
    else if (pageId === "agent.catalog" && scope) globalThis.location.replace(agentHref(agentRuntime.applicationId, scope));
  });
  const read = $derived(pageRead(route.parameters, resource, observation));
  const readKind = $derived(read.kind);
  const readKey = $derived(read.kind === "read" ? read.key : null);
  // Reads the page once what it is about is known, and again when it is about another record.
  $effect(() => {
    void readKey;
    if (readKind !== "read") {
      payload = null;
      phase = readKind === "waiting" ? "loading" : "failed";
      failure = "It does not exist any more, or you are not allowed to see it.";
      return;
    }
    const controller = new AbortController();
    untrack(() => void load(controller.signal));
    return () => controller.abort();
  });
  // The shell replaces the commands with each authority renewal, so the page follows the ones it has now.
  const activeCommands = $derived(commands);
  $effect(() => {
    const current = activeCommands;
    const unsubscribe = current.subscribe(value => commandState = value);
    return () => {
      unsubscribe();
      current.close();
    };
  });
  onMount(() => {
    savedViews = readSavedViews();
    return stopEventStream;
  });

  async function load(signal: AbortSignal): Promise<void> {
    phase = "loading";
    failure = "";
    try {
      payload = await readPage(client, pageId, route.parameters, resource, signal);
      if (!signal.aborted) {
        phase = "ready";
        if (pageId === "observability.events") startEventStream();
      }
    } catch (error) {
      if (signal.aborted) return;
      failure = error instanceof Error ? error.message : "Agent Studio observation failed.";
      phase = "failed";
    }
  }

  function rows(value: unknown, key = "items"): readonly Record<string, unknown>[] {
    if (!value || typeof value !== "object") return [];
    const candidate = (value as Record<string, unknown>)[key];
    return Array.isArray(candidate)
      ? candidate.filter((item): item is Record<string, unknown> => Boolean(item) && typeof item === "object")
      : [];
  }

  function text(value: unknown): string {
    return typeof value === "string" ? value : "";
  }

  function recordNumber(value: unknown, key: string, fallback: number): number {
    if (!value || typeof value !== "object") return fallback;
    const candidate = (value as Record<string, unknown>)[key];
    return typeof candidate === "number" && Number.isFinite(candidate) ? candidate : fallback;
  }

  function recordBoolean(value: unknown, key: string): boolean {
    if (!value || typeof value !== "object") return false;
    return (value as Record<string, unknown>)[key] === true;
  }

  function routeMillisecondsToLocalInput(value: string | undefined): string {
    if (!value || !/^\d+$/u.test(value)) return "";
    const date = new Date(Number(value));
    if (!Number.isFinite(date.getTime())) return "";
    const pad = (part: number): string => String(part).padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
  }

  function localInputToRouteMilliseconds(value: string): string {
    if (!value) return "";
    const milliseconds = new Date(value).getTime();
    return Number.isFinite(milliseconds) ? String(milliseconds) : "";
  }

  function applyTraceFilters(): void {
    const query: Record<string, string> = {};
    if (traceSessionIdFilter.trim()) query.sessionId = traceSessionIdFilter.trim();
    if (traceThreadIdFilter.trim()) query.threadId = traceThreadIdFilter.trim();
    if (traceStateFilter) query.state = traceStateFilter;
    const after = localInputToRouteMilliseconds(traceAfterFilter);
    const before = localInputToRouteMilliseconds(traceBeforeFilter);
    if (after) query.after = after;
    if (before) query.before = before;
    if (traceLimitFilter) query.limit = traceLimitFilter;
    navigateTraceQuery(query);
  }

  function resetTraceFilters(): void {
    navigateTraceQuery({ limit: "100" });
  }

  function pageTraces(direction: -1 | 1): void {
    const limit = Number(traceLimitFilter) || 100;
    const nextOffset = Math.max(0, traceOffset + direction * limit);
    navigateTraceQuery({ ...route.query, offset: String(nextOffset) });
  }

  function applyEventFilters(): void {
    const query: Record<string, string> = {};
    if (eventSessionIdFilter.trim()) query.sessionId = eventSessionIdFilter.trim();
    if (eventThreadIdFilter.trim()) query.threadId = eventThreadIdFilter.trim();
    if (eventTraceIdFilter.trim()) query.traceId = eventTraceIdFilter.trim();
    if (eventSpanIdFilter.trim()) query.spanId = eventSpanIdFilter.trim();
    if (eventTypeFilter.trim()) query.type = eventTypeFilter.trim();
    const after = localInputToRouteMilliseconds(eventAfterFilter);
    const before = localInputToRouteMilliseconds(eventBeforeFilter);
    if (after) query.after = after;
    if (before) query.before = before;
    if (eventErrorsOnly) query.errors = "true";
    if (eventLimitFilter) query.limit = eventLimitFilter;
    navigateObservabilityQuery("events", query);
  }

  function resetEventFilters(): void {
    navigateObservabilityQuery("events", { limit: "250" });
  }

  function startEventStream(): void {
    stopEventStream();
    eventTailPaused = false;
    eventStreamPhase = "live";
    eventStreamFailure = "";
    const controller = new AbortController();
    eventSubscription = controller;
    void runEventSubscription(controller);
  }

  async function runEventSubscription(controller: AbortController): Promise<void> {
    while (!controller.signal.aborted) {
      try {
        for await (const value of agentRuntime.subscribeEvents(controller.signal)) {
          if (controller.signal.aborted) return;
          const event = readLiveEvent(value);
          if (!event) continue;
          liveEvents = [event, ...liveEvents.filter(value => value.id !== event.id)].slice(0, 500);
          liveEventCursor = event.id;
          eventStreamPhase = "live";
          eventStreamFailure = "";
        }
        if (!controller.signal.aborted) eventStreamPhase = "connecting";
      } catch (error) {
        if (controller.signal.aborted) return;
        eventStreamPhase = "failed";
        eventStreamFailure = error instanceof Error ? error.message : "Live event observation failed.";
      }
      if (!controller.signal.aborted)
        await new Promise(resolve => setTimeout(resolve, 750));
    }
  }

  function stopEventStream(): void {
    eventSubscription?.abort();
    eventSubscription = null;
  }

  function toggleEventTail(): void {
    if (eventTailPaused) {
      startEventStream();
      return;
    }
    stopEventStream();
    eventTailPaused = true;
    eventStreamPhase = "paused";
  }

  async function inspectEventPayload(eventId: string): Promise<void> {
    if (eventPayloadBusy || !eventId) return;
    eventPayloadBusy = true;
    eventPayloadRequestId = eventId;
    eventPayloadFailure = "";
    try {
      const response = await client.getEventPayload(eventId, new AbortController().signal);
      const projection = readEventPayload(response);
      if (!projection) throw new TypeError("The server returned an invalid event payload projection.");
      eventPayloadProjection = projection;
    } catch (error) {
      eventPayloadProjection = null;
      eventPayloadFailure = commandFailureText(error, "Event payload inspection was denied or unavailable.");
    } finally {
      eventPayloadBusy = false;
      eventPayloadRequestId = "";
    }
  }

  function pageEvents(direction: -1 | 1): void {
    const limit = Number(eventLimitFilter) || 250;
    const nextOffset = Math.max(0, eventOffset + direction * limit);
    navigateObservabilityQuery("events", { ...route.query, offset: String(nextOffset) });
  }

  function applyMetricsFilters(): void {
    const query: Record<string, string> = {};
    if (metricsSessionIdFilter.trim()) query.sessionId = metricsSessionIdFilter.trim();
    if (metricsThreadIdFilter.trim()) query.threadId = metricsThreadIdFilter.trim();
    if (metricsStateFilter) query.state = metricsStateFilter;
    const after = localInputToRouteMilliseconds(metricsAfterFilter);
    const before = localInputToRouteMilliseconds(metricsBeforeFilter);
    if (after) query.after = after;
    if (before) query.before = before;
    navigateObservabilityQuery("metrics", query);
  }

  function resetMetricsFilters(): void {
    navigateObservabilityQuery("metrics", {});
  }

  function navigateTraceQuery(query: Readonly<Record<string, string>>): void {
    navigateObservabilityQuery("traces", query);
  }

  function navigateObservabilityQuery(
    section: "events" | "metrics" | "traces", query: Readonly<Record<string, string>>
  ): void {
    const members = Object.entries(scope ? { ...query, agentId: scope } : query)
      .filter(([, value]) => value.length > 0)
      .sort(([left], [right]) => left < right ? -1 : left > right ? 1 : 0)
      .map(([name, value]) => `${encodeURIComponent(name)}=${encodeURIComponent(value)}`);
    globalThis.location.assign(`/studio/operations/observability/${section}${members.length ? `?${members.join("&")}` : ""}`);
  }

  function savedViewsStorageKey(): string {
    return `hpd.agent.studio.saved-views.v1.${agentRuntime.principalGeneration}`;
  }

  function readSavedViews(): SavedObservabilityView[] {
    try {
      const raw = globalThis.localStorage.getItem(savedViewsStorageKey());
      if (!raw) return [];
      const values = JSON.parse(raw) as unknown;
      if (!Array.isArray(values)) return [];
      return values.flatMap(value => {
        if (!value || typeof value !== "object") return [];
        const item = value as Record<string, unknown>;
        const id = text(item.id);
        const name = text(item.name);
        const section = text(item.section);
        const createdAt = text(item.createdAt);
        const query = item.query !== null && typeof item.query === "object"
          ? Object.fromEntries(Object.entries(item.query as Record<string, unknown>)
              .flatMap(([key, member]) => typeof member === "string" ? [[key, member]] : []))
          : {};
        return id && name && section === observabilityViewSection
          ? [{ id, name, section, query, createdAt }]
          : [];
      }).slice(0, 32);
    } catch {
      return [];
    }
  }

  function saveCurrentView(): void {
    const name = savedViewName.trim();
    if (!observabilityViewSection || name.length < 1 || name.length > 64) {
      savedViewMessage = "Enter a saved-view name up to 64 characters.";
      return;
    }
    const all = readAllSavedViews();
    const value: SavedObservabilityView = Object.freeze({
      id: globalThis.crypto?.randomUUID?.() ?? `view-${Date.now()}`,
      name,
      section: observabilityViewSection,
      query: Object.freeze({ ...route.query }),
      createdAt: new Date().toISOString()
    });
    const retained = all.filter(item =>
      item.section !== value.section || item.name.toLowerCase() !== value.name.toLowerCase());
    retained.unshift(value);
    persistSavedViews(retained.slice(0, 32));
    savedViews = retained.filter(item => item.section === value.section).slice(0, 32);
    savedViewName = "";
    savedViewMessage = `Saved “${value.name}”.`;
  }

  function applySavedView(view: SavedObservabilityView): void {
    const members = Object.entries(view.query)
      .sort(([left], [right]) => left < right ? -1 : left > right ? 1 : 0)
      .map(([name, value]) => `${encodeURIComponent(name)}=${encodeURIComponent(value)}`);
    globalThis.location.assign(`/studio/operations/observability/${view.section}${members.length ? `?${members.join("&")}` : ""}`);
  }

  function deleteSavedView(id: string): void {
    const retained = readAllSavedViews().filter(item => item.id !== id);
    persistSavedViews(retained);
    savedViews = retained.filter(item => item.section === observabilityViewSection);
    savedViewMessage = "Saved view deleted.";
  }

  function readAllSavedViews(): SavedObservabilityView[] {
    try {
      const raw = globalThis.localStorage.getItem(savedViewsStorageKey());
      const parsed = raw ? JSON.parse(raw) as unknown : [];
      if (!Array.isArray(parsed)) return [];
      return parsed.flatMap(value => {
        if (!value || typeof value !== "object") return [];
        const item = value as Record<string, unknown>;
        const id = text(item.id);
        const name = text(item.name);
        const section = text(item.section);
        const query = item.query !== null && typeof item.query === "object"
          ? Object.fromEntries(Object.entries(item.query as Record<string, unknown>)
              .flatMap(([key, member]) => typeof member === "string" ? [[key, member]] : []))
          : {};
        return id && name && section
          ? [{ id, name, section, query, createdAt: text(item.createdAt) }]
          : [];
      });
    } catch {
      return [];
    }
  }

  function persistSavedViews(values: readonly SavedObservabilityView[]): void {
    try {
      globalThis.localStorage.setItem(savedViewsStorageKey(), JSON.stringify(values.slice(0, 32)));
      savedViewMessage = "";
    } catch {
      savedViewMessage = "Saved views could not be stored on this device.";
    }
  }

  function exportCurrentProjection(): void {
    if (!observabilityViewSection) return;
    const payloadRecord = payload !== null && typeof payload === "object"
      ? payload as Record<string, unknown>
      : { value: payload };
    const projection = pageId === "observability.events"
      ? {
          ...payloadRecord,
          items: [...liveEvents, ...rows(payload)]
            .filter((event, index, values) =>
              values.findIndex(value => value.id === event.id) === index)
        }
      : payloadRecord;
    const artifact = JSON.stringify({
      state: "authorized-export",
      section: observabilityViewSection,
      pageId,
      exportedAt: new Date().toISOString(),
      route: { query: route.query },
      projection,
      selectedEventPayload: pageId === "observability.events" ? eventPayloadProjection : null
    }, null, 2);
    const blob = new Blob([artifact], { type: "application/json" });
    const url = URL.createObjectURL(blob);
    const anchor = document.createElement("a");
    anchor.href = url;
    anchor.download = `hpd-agent-${observabilityViewSection}-${new Date().toISOString().replaceAll(":", "-")}.json`;
    anchor.click();
    URL.revokeObjectURL(url);
  }

  // Pages that read the public agent client render their own header and state.
  const clientPages = new Set(["agent.catalog", "agent.workspace", "harness.catalog", "harness.detail",
    "aiFunction.detail", "provider.catalog"]);
  const observabilityTabs = [
    { id: "overview", label: "Overview", href: "/studio/operations/observability" },
    { id: "traces", label: "Traces", href: "/studio/operations/observability/traces" },
    { id: "metrics", label: "Metrics", href: "/studio/operations/observability/metrics" },
    { id: "events", label: "Events & logs", href: "/studio/operations/observability/events" },
  ];
  const filters = "grid grid-cols-[repeat(auto-fill,minmax(11rem,1fr))] items-end gap-3";
  const field = "grid gap-1 text-body-sm text-studio-muted";

  function back(): { href: string; label: string } | undefined {
    if (pageId === "session.detail") return { href: "/studio/operations/sessions", label: "Sessions" };
    if (pageId === "trace.detail") return { href: "/studio/operations/observability/traces", label: "Traces" };
    return undefined;
  }

  function stateTone(state: string, otherwise: "warning" | "neutral" = "warning"): "success" | "danger" | "warning" | "neutral" {
    const value = state.toLowerCase();
    return value === "completed" ? "success" : value === "failed" ? "danger" : otherwise;
  }

  function title(): string {
    return ({
      "agent.catalog": "Agents",
      "harness.catalog": "Harnesses",
      "provider.catalog": "Providers",
      "session.catalog": "Sessions",
      "session.detail": text(resource?.sessionId) || "Session",
      "thread.detail": text(resource?.threadId) || "Thread",
      "execution.detail": text(resource?.threadExecutionId) || "Execution",
      "observability.overview": "Observability",
      "observability.metrics": "Metrics",
      "observability.events": "Events & logs",
      "trace.catalog": "Traces",
      "trace.detail": traceProjection?.name || text(resource?.traceId) || "Trace",
    } as Record<string, string>)[pageId] ?? "Agent Studio";
  }

  async function readPage(
    client: AgentStudioClient,
    pageId: string,
    parameters: Readonly<Record<string, string>>,
    resource: StudioOutwardResourceAuthority | null,
    signal: AbortSignal,
  ): Promise<unknown> {
    // Agents, the runtime's composition, and providers are read by their pages with the public agent client.
    if (clientPages.has(pageId)) return null;
    if (pageId === "session.catalog") return scopeSessions(await client.listSessions(signal), signal);
    if (pageId === "session.detail") {
      const sessionId = requiredText(resource, "sessionId");
      const [session, threads] = await Promise.all([client.getSession(sessionId, signal), client.listThreads(sessionId, signal)]);
      return { ...(session as object), threads: rows(threads) };
    }
    if (pageId === "thread.detail") {
      const sessionId = requiredText(resource, "sessionId");
      const threadId = requiredText(resource, "threadId");
      const response = await client.getThread(sessionId, threadId, signal) as Record<string, unknown>;
      const thread = (response.thread !== null && typeof response.thread === "object"
        ? response.thread : response) as Record<string, unknown>;
      const [threads, executions] = await Promise.all([
        client.listThreads(sessionId, signal),
        client.listExecutions(sessionId, threadId, signal)
      ]);
      return {
        ...thread,
        childThreads: rows(threads).filter(item => {
          const parent = readThreadKey(item.parentThread);
          return parent?.sessionId === sessionId && parent.threadId === threadId;
        }),
        executions: rows(executions)
      };
    }
    if (pageId === "execution.detail") {
      const sessionId = requiredText(resource, "sessionId");
      const threadId = requiredText(resource, "threadId");
      const executionId = requiredText(resource, "threadExecutionId");
      const execution = await client.getExecution(sessionId, threadId, executionId, signal);
      return { ...(execution as object), sessionId, threadId };
    }
    const query = scope ? { ...route.query, agentId: scope } : route.query;
    if (pageId === "observability.overview")
      return scope ? client.queryMetrics({ agentId: scope }, signal) : client.observabilitySummary(signal);
    if (pageId === "observability.metrics") return client.queryMetrics(query, signal);
    if (pageId === "observability.events") return client.listEvents(query, signal);
    if (pageId === "trace.catalog") return client.listTraces(query, signal);
    if (pageId === "trace.detail") return client.getTrace(requiredText(resource, "traceId"), signal);
    throw new TypeError(`Agent Studio page '${pageId}' is not registered. ${parameters.resource ?? ""}`);
  }

  // The sessions the scoped agent has run in: the session list has no agent filter, so it is matched to the agent's executions.
  async function scopeSessions(sessions: unknown, signal: AbortSignal): Promise<unknown> {
    if (!scope || !agentRuntime.agentClient) return sessions;
    const runs = await agentRuntime.agentClient.agents.executions(scope, { limit: 500 }, { signal });
    const ids = new Set(runs.map(run => run.sessionId));
    return { ...(sessions as object), items: rows(sessions).filter(item => ids.has(text(item.id))) };
  }

  // A tab's agent changing leaves a page about one record for its section's list; the same agent stays put.
  function changeTabs(next: Tabs): void {
    const before = scope;
    tabs = next;
    writeAgentTabs(next);
    const agentId = scopeOf(next);
    if (agentId === before) return;
    const section = pageId.startsWith("agent.") ? (agentId ? agentHref(agentRuntime.applicationId, agentId) : agentsHref)
      : ["session.catalog", "session.detail", "thread.detail", "execution.detail"].includes(pageId) ? "/studio/operations/sessions"
        : pageId === "trace.catalog" || pageId === "trace.detail" ? "/studio/operations/observability/traces"
          : pageId === "observability.metrics" ? "/studio/operations/observability/metrics"
            : pageId === "observability.events" ? "/studio/operations/observability/events"
              : pageId === "observability.overview" ? "/studio/operations/observability" : "";
    if (!section) return;
    const scoped = agentId && section.startsWith("/studio/operations/observability/") ? `${section}?agentId=${encodeURIComponent(agentId)}` : section;
    globalThis.location.assign(scoped);
  }

  // A metric as a stat: a count reads as a bare number; other units follow the value.
  function measureStat(measure: { label: string; available: boolean; value: number | null; unit: string }): { label: string; value: string } {
    if (!measure.available || measure.value === null) return { label: measure.label, value: "—" };
    const value = Number.isInteger(measure.value) ? String(measure.value) : measure.value.toFixed(1);
    return { label: measure.label, value: measure.unit === "count" ? value : `${value} ${measure.unit}` };
  }

  function crumbs(): string[] {
    const section = pageId.startsWith("session.") || pageId === "thread.detail" || pageId === "execution.detail" ? "Sessions"
      : pageId.startsWith("harness.") || pageId === "aiFunction.detail" ? "Harnesses"
        : pageId === "provider.catalog" ? "Providers"
          : pageId.startsWith("observability.") || pageId.startsWith("trace.") ? "Observability" : "";
    return [section, clientPages.has(pageId) ? "" : title()].filter((value, index, all) => value && all.indexOf(value) === index);
  }

  function requiredText(resource: StudioOutwardResourceAuthority | null, name: string): string {
    const value = resource?.[name];
    if (typeof value !== "string" || value.length === 0) throw new TypeError(`Agent Studio resource '${name}' is unavailable.`);
    return value;
  }

  function studioLink(section: string, token: string | null | undefined): string {
    return token ? `/studio/operations/${section}/${encodeURIComponent(token)}` : "#";
  }

  function permissionTone(kind: string): "neutral" | "info" | "warning" | "danger" | "success" {
    if (kind.toLowerCase() === "deny") return "danger";
    if (kind.toLowerCase() === "ask") return "warning";
    if (kind.toLowerCase() === "allow") return "success";
    return "neutral";
  }

  function commandFailureText(error: unknown, fallback: string): string {
    return error instanceof Error ? error.message : fallback;
  }

  function shortTimestamp(value: unknown): string {
    const raw = text(value);
    if (!raw) return "";
    const parsed = new Date(raw);
    return Number.isNaN(parsed.valueOf()) ? raw : parsed.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  }

  function when(value: unknown): string {
    const raw = text(value);
    if (!raw) return "";
    const parsed = new Date(raw);
    if (Number.isNaN(parsed.valueOf())) return raw;
    const seconds = Math.round((Date.now() - parsed.valueOf()) / 1000);
    if (seconds >= 0 && seconds < 45) return "Just now";
    if (seconds >= 0 && seconds < 3600) return `${Math.round(seconds / 60)} min ago`;
    if (seconds >= 0 && seconds < 86400) return `${Math.round(seconds / 3600)} h ago`;
    return parsed.toLocaleString([], { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
  }

  function duration(value: unknown): string {
    const ms = typeof value === "number" ? value : Number(value);
    if (value === null || value === undefined || Number.isNaN(ms)) return "—";
    if (ms < 1000) return `${Math.round(ms)} ms`;
    if (ms < 60000) return `${(ms / 1000).toFixed(1)} s`;
    return `${Math.floor(ms / 60000)} min ${Math.round((ms % 60000) / 1000)} s`;
  }

  function count(value: unknown): string {
    const n = typeof value === "number" ? value : Number(value);
    if (value === null || value === undefined || Number.isNaN(n)) return "—";
    if (n >= 1_000_000) return `${(n / 1_000_000).toFixed(1)}M`;
    if (n >= 10_000) return `${(n / 1000).toFixed(1)}k`;
    return n.toLocaleString();
  }

  function deletionCommandId(): string | null {
    if (pageId === "session.detail") return "agent.session.delete";
    if (pageId === "thread.detail") return "agent.thread.delete";
    return null;
  }

  function deletionTarget(): StudioOutwardResourceAuthority | null {
    if (pageId === "session.detail" && resource?.kind === "agentSession") return resource;
    if (pageId === "thread.detail" && resource?.kind === "agentThread") return resource;
    return null;
  }

  function setDeleteRecursive(value: boolean): void {
    if (deleteRecursive === value) return;
    deleteRecursive = value;
    if (commandKind === "review" || commandKind === "draft" || commandKind === "previewing") {
      commands.close();
      deleteAccepted = false;
      deleteFailure = "The deletion scope changed. Review the command again.";
    }
  }

  async function reviewDeletion(): Promise<void> {
    if (deleteBusy || !deletionTarget()) return;
    const commandId = deletionCommandId();
    const target = deletionTarget();
    if (!commandId || !target) return;
    deleteBusy = true;
    deleteAccepted = false;
    deleteFailure = "";
    try {
      commands.open(commandId, target, pageId === "thread.detail"
        ? Object.freeze({ recursive: deleteRecursive })
        : Object.freeze({}));
      await commands.preview();
      if (readCommandKind(commandState) !== "review") {
        commands.close();
        deleteFailure = "The server rejected the deletion review. Refresh the resource before trying again.";
      }
    } catch (error) {
      commands.close();
      deleteFailure = commandFailureText(error, "Deletion review failed.");
    } finally {
      deleteBusy = false;
    }
  }

  function acknowledgeDeletionImpact(accepted: boolean): void {
    deleteAccepted = accepted;
    const acknowledgement = commandPreview?.acknowledgements[0];
    if (acknowledgement) {
      commands.acknowledge(`${acknowledgement.purposeId}\0${acknowledgement.impactId}`, accepted);
    }
  }

  async function executeDeletion(): Promise<void> {
    if (deleteBusy || commandKind !== "review" || !deleteAccepted) return;
    deleteBusy = true;
    deleteFailure = "";
    try {
      await commands.execute();
      const kind = readCommandKind(commandState);
      if (kind === "confirmed" || kind === "duplicate") {
        const deletedSessionId = text(resource?.sessionId);
        commands.close();
        deleteAccepted = false;
        if (pageId === "session.detail") {
          globalThis.location.assign("/studio/operations/sessions");
        } else {
          await returnAfterThreadDeletion(deletedSessionId);
        }
        return;
      }
      deleteFailure = deletionCommandFailure(kind);
    } catch (error) {
      deleteFailure = commandFailureText(error, "Deletion did not complete.");
    } finally {
      deleteBusy = false;
    }
  }

  async function returnAfterThreadDeletion(sessionId: string): Promise<void> {
    if (sessionId) {
      try {
        const response = await client.getSession(sessionId, new AbortController().signal) as Record<string, unknown>;
        const resourceToken = text(response.resourceToken);
        if (resourceToken) {
          globalThis.location.assign(`/studio/operations/sessions/${encodeURIComponent(resourceToken)}`);
          return;
        }
      } catch {
        // The session may no longer be disclosed; the catalog is the safe parent destination.
      }
    }
    globalThis.location.assign("/studio/operations/sessions");
  }

  function deletionCommandFailure(kind: string): string {
    if (kind === "freshAuthenticationUnsupported")
      return "This host authentication integration does not support the multi-factor fresh authentication required for deletion.";
    if (kind === "freshAuthenticationRequired")
      return "Complete the fresh authentication challenge, then execute the same reviewed deletion.";
    if (kind === "retryable")
      return "The host rejected the deletion before influence. Review the current resource state before retrying.";
    if (kind === "unresolved")
      return "Deletion outcome is indeterminate. Do not retry blindly; refresh and verify whether the resource still exists.";
    if (kind === "failed")
      return "Deletion did not pass its checksum, review, or host lifecycle validation.";
    return "Deletion did not reach a confirmed outcome.";
  }

  function readCommandKind(value: unknown): string {
    if (value === null || typeof value !== "object") return "closed";
    const state = value as { kind?: unknown; mode?: unknown };
    if (typeof state.kind === "string") return state.kind;
    return state.mode === "execute" ? "confirmed" : "closed";
  }

  function readCommandPreview(value: unknown): {
    acknowledgements: readonly { purposeId: string; impactId: string }[];
    previewChecksum: string;
    expiresAtUtc: string;
  } | null {
    if (value === null || typeof value !== "object" || (value as { kind?: unknown }).kind !== "review")
      return null;
    const candidate = (value as { preview?: unknown }).preview;
    if (candidate === null || typeof candidate !== "object") return null;
    const preview = candidate as Record<string, unknown>;
    return {
      acknowledgements: Array.isArray(preview.acknowledgements)
        ? preview.acknowledgements.flatMap(item => {
            if (item === null || typeof item !== "object") return [];
            const entry = item as Record<string, unknown>;
            return typeof entry.purposeId === "string" && typeof entry.impactId === "string"
              ? [{ purposeId: entry.purposeId, impactId: entry.impactId }]
              : [];
          })
        : [],
      previewChecksum: text(preview.previewChecksum),
      expiresAtUtc: text(preview.expiresAtUtc),
    };
  }

  function displayDiffValue(value: string | null): string {
    if (value === null) return "—";
    return value.length > 220 ? `${value.slice(0, 220)}…` : value;
  }
</script>

<main class="min-h-0 px-4 py-5 @2xl:px-8 @2xl:py-8">
  {#snippet deletionWorkflow()}
    <StudioSection title="Danger zone">
      <div class="grid gap-3 rounded-studio border border-studio-danger/30 p-4">
        <div class="grid gap-1">
          <p class="text-body font-semibold">{pageId === "session.detail" ? "Delete this session" : "Delete this thread"}</p>
          <p class="max-w-prose text-body-sm text-studio-muted studio-text-safe">
            {pageId === "session.detail"
              ? "Removes the session, its threads and what was projected from their journals. Telemetry kept elsewhere may remain."
              : "Removes this thread and its transcript."}
            You can't undo this. Review checks the exact target and expires after five minutes; deleting asks for multi-factor sign-in again.
          </p>
        </div>
        {#if pageId === "thread.detail"}
          <label class="flex items-start gap-2 text-body-sm">
            <input class="mt-1" type="checkbox" checked={deleteRecursive}
              onchange={event => setDeleteRecursive(event.currentTarget.checked)} disabled={deleteBusy}>
            <span>Also delete every child thread. <span class="text-studio-muted">Leave this off and the host refuses while child threads exist.</span></span>
          </label>
        {/if}
        {#if commandKind !== "review"}
          <div><StudioButton variant="danger" type="button" loading={deleteBusy}
            disabled={commandKind === "unresolved"} onclick={() => void reviewDeletion()}>Review deletion</StudioButton></div>
        {/if}
        {#if commandKind !== "closed"}
          <div class="flex flex-wrap gap-1.5">
            <StudioStatusBadge tone={commandKind === "review" ? "warning" : commandKind === "confirmed" || commandKind === "duplicate" ? "success" : commandKind === "failed" || commandKind === "freshAuthenticationUnsupported" ? "danger" : "info"}>{commandKind}</StudioStatusBadge>
            <StudioStatusBadge>{deletionCommandId() ?? "Deletion command"}</StudioStatusBadge>
            {#if deleteRecursive}<StudioStatusBadge tone="danger">Child threads too</StudioStatusBadge>{/if}
          </div>
          <StudioKeyValue items={[
            { label: "Target", value: (pageId === "session.detail" ? sessionProjection?.id : threadProjection?.id) ?? "", code: true },
            { label: "Review expires", value: commandPreview?.expiresAtUtc || "Awaiting review" },
            ...(commandPreview?.previewChecksum ? [{ label: "Checksum", value: commandPreview.previewChecksum, code: true }] : []),
          ]} />
          {#if commandKind === "review"}
            <label class="flex items-start gap-2 text-body-sm">
              <input class="mt-1" type="checkbox" checked={deleteAccepted}
                onchange={event => acknowledgeDeletionImpact(event.currentTarget.checked)} disabled={deleteBusy}>
              <span>I checked this target and understand that deletion is permanent.</span>
            </label>
            <div class="flex flex-wrap gap-2">
              <StudioButton variant="danger" type="button" loading={deleteBusy} disabled={!deleteAccepted}
                onclick={() => void executeDeletion()}>Delete permanently</StudioButton>
              <StudioButton type="button" disabled={deleteBusy}
                onclick={() => { deleteAccepted = false; deleteFailure = ""; commands.close(); }}>Discard review</StudioButton>
            </div>
          {/if}
        {/if}
        {#if deleteFailure}
          <StudioNotice tone="danger" title="The deletion didn't go through"><p class="studio-text-safe">{deleteFailure}</p></StudioNotice>
        {/if}
      </div>
    </StudioSection>
  {/snippet}

  {#snippet pager(shown: number, noun: string, offset: number, hasMore: boolean, move: (step: -1 | 1) => void)}
    <div class="flex flex-wrap items-center justify-between gap-2">
      <p class="text-body-sm text-studio-muted">Showing {shown} {noun}{shown === 1 ? "" : "s"}{offset > 0 ? ` from ${offset}` : ""}.</p>
      <div class="flex gap-2">
        <StudioButton type="button" size="small" disabled={offset === 0} onclick={() => move(-1)}>Previous</StudioButton>
        <StudioButton type="button" size="small" disabled={!hasMore} onclick={() => move(1)}>Next</StudioButton>
      </div>
    </div>
  {/snippet}

  {#snippet filterButtons(reset: () => void)}
    <div class="flex gap-2">
      <StudioButton type="submit">Apply</StudioButton>
      <StudioButton type="button" variant="ghost" onclick={reset}>Reset</StudioButton>
    </div>
  {/snippet}

  <nav class="-mx-4 -mt-5 mb-5 flex min-w-0 items-center gap-1.5 border-b border-studio-line px-3 py-2 text-body-sm text-studio-muted @2xl:-mx-8 @2xl:-mt-8 @2xl:mb-8 @2xl:px-6" aria-label="Agent tabs">
    <AgentTabs value={tabs} onchange={changeTabs} />
    {#each crumbs() as crumb (crumb)}<span aria-hidden="true">/</span><span class="truncate">{crumb}</span>{/each}
  </nav>

  <div class="mx-auto grid w-full max-w-[80rem] gap-6">
    {#if !clientPages.has(pageId)}
      <StudioPageHeader title={title()} back={back()}>
        {#snippet actions()}
          {#if observabilityViewSection}<StudioButton variant="ghost" type="button" onclick={exportCurrentProjection}>Export JSON</StudioButton>{/if}
          <StudioButton variant="ghost" type="button" onclick={() => void load(new AbortController().signal)}>Refresh</StudioButton>
        {/snippet}
      </StudioPageHeader>
    {/if}

    {#if observabilityViewSection}
      <StudioTabs label="Observability sections" value={observabilityViewSection} items={observabilityTabs} />
      <div class="flex flex-wrap items-center gap-2 text-body-sm">
        <span class="text-studio-muted">Saved views</span>
        {#each savedViews as view (view.id)}
          <span class="inline-flex items-center rounded-studio-sm border border-studio-line">
            <button class="px-2 py-0.5 hover:text-studio-ink studio-focus-ring" type="button" onclick={() => applySavedView(view)}
              title={Object.entries(view.query).map(([key, value]) => `${key}=${value}`).join(" · ") || "No filters"}>{view.name}</button>
            <button class="border-l border-studio-line px-1.5 py-0.5 text-studio-muted hover:text-studio-danger studio-focus-ring" type="button"
              aria-label={`Delete saved view ${view.name}`} onclick={() => deleteSavedView(view.id)}>×</button>
          </span>
        {:else}
          <span class="text-studio-muted">· none yet, kept in this browser</span>
        {/each}
        <form class="ml-auto flex gap-2" onsubmit={event => { event.preventDefault(); saveCurrentView(); }}>
          <input class="studio-input w-44" bind:value={savedViewName} maxlength="64" placeholder="Name this view" aria-label="Saved view name" />
          <StudioButton type="submit" size="small">Save view</StudioButton>
        </form>
        {#if savedViewMessage}<p class="w-full text-studio-muted" role="status">{savedViewMessage}</p>{/if}
      </div>
    {/if}

    {#if phase === "loading"}
      <p class="text-body-sm text-studio-muted" role="status">Loading…</p>
    {:else if phase === "failed"}
      <StudioNotice tone="danger" title="Couldn't load this page"><p class="studio-text-safe">{failure}</p></StudioNotice>
    {:else if pageId === "agent.catalog"}
      {#if !scope}<AgentCatalog />{/if}
    {:else if pageId === "agent.workspace"}
      {#if text(resource?.agentId)}<AgentPage agentId={text(resource?.agentId)} />{/if}
    {:else if pageId === "harness.catalog"}
      <HarnessCatalog />
    {:else if pageId === "harness.detail"}
      {#if text(resource?.harnessId)}<HarnessDetail harnessId={text(resource?.harnessId)} />{/if}
    {:else if pageId === "aiFunction.detail"}
      {#if text(resource?.harnessId) && text(resource?.functionId)}
        <FunctionDetail harnessId={text(resource?.harnessId)} functionId={text(resource?.functionId)} />
      {/if}
    {:else if pageId === "provider.catalog"}
      <ProviderCatalog {commands} {resource} />
    {:else if pageId === "session.catalog"}
      {#if rows(payload).length === 0}
        <StudioEmptyState title="No sessions yet" description="A session starts the first time someone chats with an agent." />
      {:else}
        <StudioList label="Sessions">
          {#each rows(payload) as item (text(item.id))}
            <StudioListRow title={text(item.id)} href={studioLink("sessions", text(item.resourceToken))}>
              {#snippet meta()}<span>Created {when(item.createdAt) || "—"}</span><span>Last activity {when(item.lastActivity) || "—"}</span>{/snippet}
            </StudioListRow>
          {/each}
        </StudioList>
      {/if}
    {:else if pageId === "session.detail"}
      {#if sessionProjection}
        {#if sessionProjection.description}<p class="max-w-prose text-body text-studio-muted studio-text-safe">{sessionProjection.description}</p>{/if}
        <StudioKeyValue items={[
          { label: "Session", value: sessionProjection.id, code: true },
          { label: "Created", value: when(sessionProjection.createdAt) || "Unknown" },
          { label: "Last activity", value: when(sessionProjection.lastActivity) || "Unknown" },
          { label: "Threads", value: `${sessionProjection.threads.length}, ${sessionProjection.threads.filter(item => item.parentThread !== null).length} of them child threads` },
        ]} />
        <StudioSection title="Threads" description="Threads in this session and the threads that created them.">
          {#if sessionProjection.threads.length === 0}
            <p class="text-body-sm text-studio-muted">No threads.</p>
          {:else}
            <StudioList label="Threads">
              {#each sessionProjection.threads as item (item.id)}
                <StudioListRow title={item.name} href={studioLink("agent-threads", item.resourceToken)}>
                  {#snippet badges()}<StudioStatusBadge>{item.state}</StudioStatusBadge>{/snippet}
                  {#snippet meta()}<span>{item.messageCount} messages</span>{#if item.parentThread}<span>Child of <span class="font-mono">{item.parentThread.threadId}</span></span>{/if}{/snippet}
                </StudioListRow>
              {/each}
            </StudioList>
          {/if}
        </StudioSection>
        {@render deletionWorkflow()}
      {:else}
        <StudioNotice tone="danger" title="Couldn't read this session"><p>The response didn't match the session read model.</p></StudioNotice>
      {/if}
    {:else if pageId === "thread.detail"}
      {#if threadProjection}
        <StudioKeyValue items={[
          { label: "State", value: threadProjection.state },
          { label: "Messages", value: threadProjection.messageCount },
          { label: "Session", value: threadProjection.sessionId, code: true },
          { label: "Parent thread", value: threadProjection.parentThread?.threadId ?? "None (root thread)", code: !!threadProjection.parentThread },
          { label: "Last activity", value: when(threadProjection.lastActivity) || "Unknown" },
        ]} />
        {#if threadProjection.children.length > 0}
          <StudioSection title="Child threads" description="Threads this thread created.">
            <StudioList label="Child threads">
              {#each threadProjection.children as child (child.id)}
                <StudioListRow title={child.name} href={studioLink("agent-threads", child.resourceToken)}>
                  {#snippet badges()}<StudioStatusBadge>{child.state}</StudioStatusBadge>{/snippet}
                  {#snippet meta()}<span>{child.messageCount} messages</span>{/snippet}
                </StudioListRow>
              {/each}
            </StudioList>
          </StudioSection>
        {/if}
        <StudioSection title="Executions">
          {#if threadProjection.executions.length === 0}
            <p class="text-body-sm text-studio-muted">No executions in this thread.</p>
          {:else}
            <StudioList label="Executions">
              {#each threadProjection.executions as item (item.id)}
                <StudioListRow title={item.id} href={studioLink("agent-executions", item.resourceToken)}>
                  {#snippet badges()}<StudioStatusBadge tone={stateTone(item.state)}>{item.state}</StudioStatusBadge>{/snippet}
                  {#snippet meta()}<span>Started {when(item.startedAt) || "—"}</span><span>Finished {when(item.finishedAt) || "—"}</span><span>{duration(item.durationMs)}</span>{/snippet}
                </StudioListRow>
              {/each}
            </StudioList>
          {/if}
        </StudioSection>
        {@render deletionWorkflow()}
      {:else}
        <StudioNotice tone="danger" title="Couldn't read this thread"><p>The response didn't match the thread read model.</p></StudioNotice>
      {/if}
    {:else if pageId === "execution.detail"}
      {#if executionProjection}
        <div class="flex flex-wrap gap-1.5">
          <StudioStatusBadge tone={stateTone(executionProjection.state)}>{executionProjection.state}</StudioStatusBadge>
          <StudioStatusBadge tone={permissionTone(executionProjection.permission.kind)}>Permission: {executionProjection.permission.kind}</StudioStatusBadge>
        </div>
        <StudioKeyValue items={[
          { label: "Duration", value: duration(executionProjection.durationMs) },
          { label: "Agent", value: executionProjection.agentId, code: true },
          { label: "Session", value: executionProjection.sessionId, code: true },
          { label: "Thread", value: executionProjection.threadId, code: true },
          { label: "Harness", value: executionProjection.selectedHarnessId || "None", code: !!executionProjection.selectedHarnessId },
          { label: "Function", value: executionProjection.selectedFunctionId || "None", code: !!executionProjection.selectedFunctionId },
          { label: "Action", value: executionProjection.selectedActionId || "None", code: !!executionProjection.selectedActionId },
        ]} />
        <StudioSection title="Result">
          <p class="max-w-[72ch] whitespace-pre-wrap rounded-studio-sm bg-studio-panel-soft px-4 py-3 text-body text-studio-ink-soft studio-text-safe">{executionProjection.resultSummary || "No result summary."}</p>
        </StudioSection>
      {:else}
        <StudioNotice tone="danger" title="Couldn't read this execution"><p>The response didn't match the execution read model.</p></StudioNotice>
      {/if}
    {:else if pageId === "trace.catalog"}
      <form class={filters} onsubmit={event => { event.preventDefault(); applyTraceFilters(); }}>
        <label class={field}>Session<input class="studio-input" bind:value={traceSessionIdFilter} placeholder="session-id" /></label>
        <label class={field}>Thread<input class="studio-input" bind:value={traceThreadIdFilter} placeholder="thread-id" /></label>
        <label class={field}>Outcome
          <select class="studio-input" bind:value={traceStateFilter}>
            <option value="">All outcomes</option><option value="completed">Completed</option><option value="failed">Failed</option>
            <option value="running">Running</option><option value="cancelled">Cancelled</option>
          </select>
        </label>
        <label class={field}>Started after<input class="studio-input" type="datetime-local" bind:value={traceAfterFilter} /></label>
        <label class={field}>Started before<input class="studio-input" type="datetime-local" bind:value={traceBeforeFilter} /></label>
        <label class={field}>Per page
          <select class="studio-input" bind:value={traceLimitFilter}><option>25</option><option>50</option><option>100</option><option>200</option></select>
        </label>
        {@render filterButtons(resetTraceFilters)}
      </form>
      <p class="-mb-3 text-body-sm text-studio-muted">{traceTotal} matching trace{traceTotal === 1 ? "" : "s"}{traceHasMore ? ", more on the next page" : ""}.</p>
      {#if rows(payload).length === 0}
        <StudioEmptyState title="No traces" description="Nothing matches these filters, or no agent has run yet." />
      {:else}
        <StudioTable label="Traces">
          <thead><tr><th>Trace</th><th>Outcome</th><th>Agent / session / thread</th><th>Spans / events</th><th>Duration</th><th>Tokens</th></tr></thead>
          <tbody>{#each rows(payload) as item}
            {@const trace = readTrace(item)}
            {#if trace}<tr>
              <td><a class="font-medium hover:underline" href={studioLink("observability/traces", trace.resourceToken)}>{trace.name}</a><span class="block font-mono text-meta text-studio-muted">{trace.id}</span></td>
              <td><StudioStatusBadge tone={stateTone(trace.state)}>{trace.state}</StudioStatusBadge></td>
              <td class="font-mono text-meta studio-text-safe">{trace.agentId} / {trace.sessionId} / {trace.threadId}</td>
              <td class="tabular-nums">{trace.spanCount} / {trace.eventCount}</td>
              <td class="whitespace-nowrap tabular-nums">{duration(trace.durationMs)}</td>
              <td class="tabular-nums">{count(trace.totalTokens)}</td>
            </tr>{/if}
          {/each}</tbody>
        </StudioTable>
      {/if}
      {@render pager(rows(payload).length, "trace", traceOffset, traceHasMore, pageTraces)}
    {:else if pageId === "trace.detail"}
      {#if traceProjection}
        <div class="flex flex-wrap gap-1.5">
          <StudioStatusBadge tone={stateTone(traceProjection.state)}>{traceProjection.state}</StudioStatusBadge>
          <StudioStatusBadge>{traceProjection.spanSource === "otel-activity-projection" ? "OTel spans" : "Spans from the journal"}</StudioStatusBadge>
        </div>
        {#if traceProjection.error}<StudioNotice tone="danger" title="The trace failed"><p class="studio-text-safe">{traceProjection.error}</p></StudioNotice>{/if}
        <StudioKeyValue items={[
          { label: "Duration", value: duration(traceProjection.durationMs) },
          { label: "Spans and events", value: `${traceProjection.spans.length} spans, ${traceProjection.events.length} events` },
          { label: "Tokens", value: traceProjection.totalTokens === null ? "Unknown" : `${traceProjection.totalTokens} (${traceProjection.inputTokens ?? "?"} in, ${traceProjection.outputTokens ?? "?"} out)` },
          { label: "Agent", value: traceProjection.agentId || "Unknown", code: true },
          { label: "Session", value: traceProjection.sessionId || "Unknown", code: true },
          { label: "Thread", value: traceProjection.threadId || "Unknown", code: true },
          { label: "Execution", value: traceProjection.executionId || "Unknown", code: true },
        ]} />
        <StudioSection title="Spans" description="In the order they started.">
          {#if traceProjection.spans.length === 0}
            <p class="text-body-sm text-studio-muted">No spans in this trace.</p>
          {:else}
            <StudioList label="Spans">
              {#each traceProjection.spans as span (span.id)}
                <li class={["grid gap-2 py-3 pr-4", span.parentSpanId ? "pl-9" : "pl-4"]}>
                  <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
                    <span class="font-semibold studio-text-safe">{span.name}</span>
                    <StudioStatusBadge tone={stateTone(span.status, "neutral")}>{span.status}</StudioStatusBadge>
                    <span class="text-meta text-studio-muted">{span.kind}</span>
                    <span class="ml-auto text-body-sm tabular-nums text-studio-muted">{duration(span.durationMs)}</span>
                  </div>
                  {#if Object.keys(span.attributes).length > 0}
                    <StudioKeyValue items={Object.entries(span.attributes).map(([label, value]) => ({ label, value, code: true }))} />
                  {/if}
                  {#if span.spanEvents.length > 0}
                    <details class="text-body-sm">
                      <summary class="cursor-pointer text-studio-muted hover:text-studio-ink">{span.spanEvents.length} span event{span.spanEvents.length === 1 ? "" : "s"}</summary>
                      <div class="mt-2 grid gap-3 border-l border-studio-line pl-3">
                        {#each span.spanEvents as spanEvent}
                          <div class="grid gap-1">
                            <p><strong>{spanEvent.name}</strong> <span class="text-meta text-studio-muted">{shortTimestamp(spanEvent.timestamp)}</span></p>
                            {#if Object.keys(spanEvent.attributes).length > 0}
                              <StudioKeyValue items={Object.entries(spanEvent.attributes).map(([label, value]) => ({ label, value, code: true }))} />
                            {/if}
                          </div>
                        {/each}
                      </div>
                    </details>
                  {/if}
                </li>
              {/each}
            </StudioList>
          {/if}
        </StudioSection>
        <StudioSection title="Events" description="What was recorded during this trace.">
          <StudioTable label="Trace events" class="max-h-[32rem]">
            <thead><tr><th>#</th><th>Event</th><th>Session / thread</th><th>Span</th><th>Time</th></tr></thead>
            <tbody>{#each traceProjection.events as event (event.id)}
              <tr>
                <td class="font-mono text-meta">{event.sequenceNumber}</td>
                <td><span class="font-medium">{event.type}</span><span class="block text-meta text-studio-muted">{event.kind} · {event.channel}</span></td>
                <td class="font-mono text-meta studio-text-safe">{event.sessionId} / {event.threadId}</td>
                <td class="font-mono text-meta studio-text-safe">{event.spanId || "—"}</td>
                <td class="whitespace-nowrap text-meta">{shortTimestamp(event.occurredAt)}</td>
              </tr>
            {:else}
              <tr><td colspan="5" class="text-studio-muted">No events in this trace.</td></tr>
            {/each}</tbody>
          </StudioTable>
        </StudioSection>
      {:else}
        <StudioNotice tone="danger" title="Couldn't read this trace"><p>The response didn't match the trace read model.</p></StudioNotice>
      {/if}
    {:else if pageId === "observability.metrics"}
      {#if metricsProjection}
        <form class={filters} onsubmit={event => { event.preventDefault(); applyMetricsFilters(); }}>
          <label class={field}>Session<input class="studio-input" bind:value={metricsSessionIdFilter} placeholder="session-id" /></label>
          <label class={field}>Thread<input class="studio-input" bind:value={metricsThreadIdFilter} placeholder="thread-id" /></label>
          <label class={field}>Outcome
            <select class="studio-input" bind:value={metricsStateFilter}>
              <option value="">All outcomes</option><option value="completed">Completed</option><option value="failed">Failed</option>
              <option value="running">Running</option><option value="cancelled">Cancelled</option>
            </select>
          </label>
          <label class={field}>Started after<input class="studio-input" type="datetime-local" bind:value={metricsAfterFilter} /></label>
          <label class={field}>Started before<input class="studio-input" type="datetime-local" bind:value={metricsBeforeFilter} /></label>
          {@render filterButtons(resetMetricsFilters)}
        </form>
        <StudioStats items={metricsProjection.measures.map(measureStat)} />
        <div class="grid gap-6 @5xl:grid-cols-2">
          <StudioSection title="By agent">
            <StudioTable label="Metrics by agent">
              <thead><tr><th>Agent</th><th>Traces</th><th>Failed</th><th>Avg latency</th><th>Tokens</th></tr></thead>
              <tbody>{#each metricsProjection.agents as agent (agent.id)}
                <tr><td class="font-mono text-meta studio-text-safe">{agent.id || "Unknown"}</td><td class="tabular-nums">{agent.traces}</td><td class="tabular-nums">{agent.failed}</td><td class="whitespace-nowrap tabular-nums">{duration(agent.averageDurationMs)}</td><td class="tabular-nums">{count(agent.totalTokens)}</td></tr>
              {:else}
                <tr><td colspan="5" class="text-studio-muted">No agent metrics yet.</td></tr>
              {/each}</tbody>
            </StudioTable>
          </StudioSection>
          <StudioSection title="Function calls">
            <StudioTable label="Function calls">
              <thead><tr><th>Harness</th><th>Function</th><th>Calls</th></tr></thead>
              <tbody>{#each metricsProjection.functions as fn (`${fn.harness}:${fn.function}`)}
                <tr><td class="font-mono text-meta studio-text-safe">{fn.harness || "Unattributed"}</td><td class="studio-text-safe">{fn.function}</td><td class="tabular-nums">{fn.calls}</td></tr>
              {:else}
                <tr><td colspan="3" class="text-studio-muted">No function calls yet.</td></tr>
              {/each}</tbody>
            </StudioTable>
          </StudioSection>
        </div>
        <p class="text-body-sm text-studio-muted">
          Time range: {metricsProjection.capabilities.timeRange}. Server filtering {metricsProjection.capabilities.serverFiltering ? "is" : "isn't yet"} available; payload inspection {metricsProjection.capabilities.payloadInspection ? "is" : "isn't yet"}.
        </p>
      {:else}
        <StudioNotice tone="danger" title="Couldn't read metrics"><p>The response didn't match the metrics read model.</p></StudioNotice>
      {/if}
    {:else if pageId === "observability.events"}
      {#if eventCatalog}
        <form class={filters} onsubmit={event => { event.preventDefault(); applyEventFilters(); }}>
          <label class={field}>Session<input class="studio-input" bind:value={eventSessionIdFilter} placeholder="session-id" /></label>
          <label class={field}>Thread<input class="studio-input" bind:value={eventThreadIdFilter} placeholder="thread-id" /></label>
          <label class={field}>Event type<input class="studio-input" bind:value={eventTypeFilter} placeholder="MessageTurnFinishedEvent" /></label>
          <label class={field}>Trace<input class="studio-input" bind:value={eventTraceIdFilter} placeholder="trace-id" /></label>
          <label class={field}>Span<input class="studio-input" bind:value={eventSpanIdFilter} placeholder="span-id" /></label>
          <label class={field}>After<input class="studio-input" type="datetime-local" bind:value={eventAfterFilter} /></label>
          <label class={field}>Before<input class="studio-input" type="datetime-local" bind:value={eventBeforeFilter} /></label>
          <label class={field}>Per page
            <select class="studio-input" bind:value={eventLimitFilter}><option>50</option><option>100</option><option>250</option><option>500</option><option>1000</option></select>
          </label>
          <label class="flex items-center gap-2 pb-2 text-body-sm"><input type="checkbox" bind:checked={eventErrorsOnly} />Errors only</label>
          {@render filterButtons(resetEventFilters)}
        </form>
        <div class="flex flex-wrap items-center gap-x-3 gap-y-2 text-body-sm text-studio-muted">
          <StudioStatusBadge tone={eventStreamPhase === "live" ? "success" : eventStreamPhase === "failed" ? "danger" : eventStreamPhase === "paused" ? "neutral" : "warning"}>
            {eventStreamPhase === "live" ? "Live" : eventStreamPhase === "failed" ? "Live tail unavailable" : eventStreamPhase === "paused" ? "Paused" : "Connecting"}
          </StudioStatusBadge>
          <span>{eventTotal} matching events{liveEvents.length > 0 ? `, ${liveEvents.length} live` : ""}{eventCatalog.truncated ? " (bounded)" : ""}</span>
          <span>{eventCatalog.capabilities.payloadInspection ? "Payloads can be inspected" : "Metadata only"}</span>
          <StudioButton type="button" size="small" variant="ghost" onclick={toggleEventTail}>{eventTailPaused ? "Resume" : "Pause"}</StudioButton>
          <input class="studio-input ml-auto w-64" type="search" bind:value={eventSearch} placeholder="Search this page" aria-label="Search this page" />
        </div>
        {#if eventStreamFailure}<StudioNotice tone="danger" title="The live tail stopped"><p>{eventStreamFailure}</p></StudioNotice>{/if}
        <StudioTable label="Events">
          <thead><tr><th>#</th><th>Event</th><th>Source</th><th>Agent / session / thread</th><th>Trace / span</th><th>Attributes</th><th>Time</th><th><span class="sr-only">Payload</span></th></tr></thead>
          <tbody>{#each filteredEvents as event (event.id)}
            <tr>
              <td class="font-mono text-meta">{event.sequenceNumber}</td>
              <td><span class={["font-medium", event.isError && "text-studio-danger"]}>{event.type}</span><span class="block text-meta text-studio-muted">{event.kind} · {event.channel}</span></td>
              <td class="text-meta studio-text-safe">{event.source}</td>
              <td class="font-mono text-meta studio-text-safe">{event.agentId} / {event.sessionId} / {event.threadId}</td>
              <td class="font-mono text-meta studio-text-safe">{event.traceId || "—"} / {event.spanId || "—"}</td>
              <td class="max-w-80 text-meta studio-text-safe">{Object.entries(event.attributes).map(([key, value]) => `${key}=${value}`).join(" · ") || "—"}</td>
              <td class="whitespace-nowrap text-meta">{shortTimestamp(event.occurredAt)}</td>
              <td class="text-right"><StudioButton type="button" size="small" variant="ghost" loading={eventPayloadBusy && eventPayloadRequestId === event.id} onclick={() => void inspectEventPayload(event.id)}>Payload</StudioButton></td>
            </tr>
          {:else}
            <tr><td colspan="8" class="text-studio-muted">No events match.</td></tr>
          {/each}</tbody>
        </StudioTable>
        {#if eventPayloadFailure}
          <StudioNotice tone="danger" title="Couldn't read the payload"><p>{eventPayloadFailure}</p></StudioNotice>
        {:else if eventPayloadProjection}
          <StudioSection title="Payload" description={`${eventPayloadProjection.type} · ${eventPayloadProjection.format}${eventPayloadProjection.redacted ? " · sanitized" : ""}`}>
            {#if eventPayloadProjection.state === "authorized" && eventPayloadProjection.payload}
              <pre class="max-h-[28rem] overflow-auto whitespace-pre-wrap rounded-studio-sm border border-studio-line bg-studio-panel-soft p-4 font-mono text-code text-studio-ink-soft studio-text-safe">{eventPayloadProjection.payload}</pre>
            {:else if eventPayloadProjection.state === "denied"}
              <StudioNotice tone="warning" title="You can't see this payload"><p>You may read event metadata, but not payloads.</p></StudioNotice>
            {:else}
              <p class="text-body-sm text-studio-muted">This event has no payload.</p>
            {/if}
          </StudioSection>
        {/if}
        {@render pager(filteredEvents.length, "event", eventOffset, eventHasMore, pageEvents)}
      {:else}
        <StudioNotice tone="danger" title="Couldn't read events"><p>The response didn't match the event read model.</p></StudioNotice>
      {/if}
    {:else if pageId === "observability.overview" && scope}
      <StudioStats items={(readMetrics(payload)?.measures ?? []).map(measureStat)} />
    {:else if pageId === "observability.overview"}
      {@const summary = (payload ?? {}) as Record<string, unknown>}
      <StudioStats items={[
        { label: "Agents", value: count(summary.agents) }, { label: "Sessions", value: count(summary.sessions) },
        { label: "Threads", value: count(summary.threads) }, { label: "Traces", value: count(summary.traces) },
        { label: "Failed traces", value: count(summary.failedTraces) }, { label: "Events", value: count(summary.events) },
        { label: "P95 latency", value: duration(summary.p95DurationMs) }, { label: "Total tokens", value: count(summary.totalTokens) },
      ]} />
    {/if}
  </div>
</main>
