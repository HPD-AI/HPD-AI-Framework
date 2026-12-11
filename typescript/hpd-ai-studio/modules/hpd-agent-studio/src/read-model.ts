export interface PermissionProjection {
  readonly kind: string;
  readonly requiresPermission: boolean;
  readonly authority: string | null;
  readonly policyId: string | null;
  readonly risk: string | null;
  readonly reason: string | null;
  readonly source: string | null;
}

export interface AgentThreadKeyProjection {
  readonly sessionId: string;
  readonly threadId: string;
}

export interface AgentThreadProjection {
  readonly id: string;
  readonly sessionId: string;
  /** The thread that created this one, or null for a root thread. */
  readonly parentThread: AgentThreadKeyProjection | null;
  readonly name: string;
  readonly state: string;
  readonly messageCount: number;
  readonly createdAt: string;
  readonly lastActivity: string;
  readonly resourceToken: string | null;
}

export interface AgentSessionProjection {
  readonly id: string;
  readonly createdAt: string;
  readonly lastActivity: string;
  readonly description: string;
  readonly threads: readonly AgentThreadProjection[];
  readonly resourceToken: string | null;
}

export interface AgentExecutionProjection {
  readonly id: string;
  readonly sessionId: string;
  readonly threadId: string;
  readonly agentId: string;
  readonly state: string;
  readonly startedAt: string;
  readonly finishedAt: string;
  readonly durationMs: number;
  readonly selectedHarnessId: string;
  readonly selectedFunctionId: string;
  readonly selectedActionId: string;
  readonly permission: PermissionProjection;
  readonly resultSummary: string;
  readonly resourceToken: string | null;
}

export interface AgentThreadDetailProjection extends AgentThreadProjection {
  readonly children: readonly AgentThreadProjection[];
  readonly executions: readonly AgentExecutionProjection[];
}

export interface AgentPendingRequestProjection {
  readonly kind: string;
  readonly eventType: string;
  readonly requestId: string;
  readonly sourceName: string;
  readonly functionName: string;
  readonly action: string;
  readonly authority: string;
  readonly reason: string;
  readonly risk: string;
  readonly resource: string;
  readonly currentIteration: number;
  readonly maxIterations: number;
  readonly toolName: string;
  readonly callId: string;
  readonly description: string;
  readonly argumentsJson: string;
  readonly choices: readonly {
    readonly id: string;
    readonly label: string;
    readonly kind: string;
  }[];
  readonly questions: readonly {
    readonly id: string;
    readonly text: string;
    readonly header: string;
    readonly multiple: boolean;
    readonly recommendedOptionId: string;
    readonly options: readonly {
      readonly id: string;
      readonly label: string;
      readonly description: string;
    }[];
  }[];
}

export interface AgentTraceSpanProjection {
  readonly id: string;
  readonly parentSpanId: string | null;
  readonly name: string;
  readonly kind: string;
  readonly status: string;
  readonly startedAt: string;
  readonly durationMs: number;
  readonly attributes: Readonly<Record<string, string>>;
  readonly spanEvents: readonly AgentTraceSpanEventProjection[];
}

export interface AgentTraceSpanEventProjection {
  readonly name: string;
  readonly timestamp: string;
  readonly attributes: Readonly<Record<string, string>>;
}

export interface AgentTraceProjection {
  readonly id: string;
  readonly name: string;
  readonly state: string;
  readonly startedAt: string;
  readonly durationMs: number;
  readonly agentId: string;
  readonly sessionId: string;
  readonly threadId: string;
  readonly executionId: string;
  readonly spanCount: number;
  readonly eventCount: number;
  readonly inputTokens: number | null;
  readonly outputTokens: number | null;
  readonly totalTokens: number | null;
  readonly error: string;
  readonly spanSource: string;
  readonly spans: readonly AgentTraceSpanProjection[];
  readonly events: readonly AgentTraceEventProjection[];
  readonly resourceToken: string | null;
}

export interface AgentTraceEventProjection {
  readonly id: string;
  readonly type: string;
  readonly kind: string;
  readonly channel: string;
  readonly sequenceNumber: number;
  readonly occurredAt: string;
  readonly threadExecutionId: string;
  readonly sessionId: string;
  readonly threadId: string;
  readonly traceId: string;
  readonly spanId: string;
  readonly parentSpanId: string;
  readonly agentId: string;
  readonly source: string;
  readonly isError: boolean;
  readonly payloadState: string;
  readonly attributes: Readonly<Record<string, string>>;
}

export interface AgentMetricProjection {
  readonly id: string;
  readonly label: string;
  readonly value: number | null;
  readonly unit: string;
  readonly available: boolean;
}

export interface AgentMetricsProjection {
  readonly source: string;
  readonly measures: readonly AgentMetricProjection[];
  readonly agents: readonly {
    readonly id: string;
    readonly traces: number;
    readonly failed: number;
    readonly averageDurationMs: number;
    readonly totalTokens: number;
  }[];
  readonly functions: readonly {
    readonly harness: string;
    readonly function: string;
    readonly calls: number;
  }[];
  readonly capabilities: {
    readonly serverFiltering: boolean;
    readonly liveTail: boolean;
    readonly payloadInspection: boolean;
    readonly timeRange: string;
    readonly truncated: boolean;
  };
}

export interface AgentEventCatalogProjection {
  readonly source: string;
  readonly count: number;
  readonly truncated: boolean;
  readonly capabilities: {
    readonly liveTail: boolean;
    readonly payloadInspection: boolean;
    readonly serverFiltering: boolean;
    readonly cursor: string;
  };
  readonly events: readonly AgentTraceEventProjection[];
}

export interface AgentEventPayloadProjection {
  readonly state: string;
  readonly eventId: string;
  readonly type: string;
  readonly format: string;
  readonly redacted: boolean;
  readonly payload: string | null;
}

export function readSession(value: unknown): AgentSessionProjection | null {
  const item = record(value);
  if (!item) return null;
  const id = text(item.id ?? item.sessionId);
  if (!id) return null;
  return {
    id,
    createdAt: text(item.createdAt),
    lastActivity: text(item.lastActivity),
    description: text(item.description),
    threads: list(item.threads).flatMap(readThread),
    resourceToken: text(item.resourceToken) || null
  };
}

export function readThread(value: unknown): AgentThreadProjection[] {
  const item = record(value);
  if (!item) return [];
  const id = text(item.id ?? item.threadId);
  if (!id) return [];
  return [{
    id,
    sessionId: text(item.sessionId),
    parentThread: readThreadKey(item.parentThread),
    name: text(item.name) || id,
    state: text(item.state ?? item.status) || 'Unavailable',
    messageCount: count(item.messageCount),
    createdAt: text(item.createdAt),
    lastActivity: text(item.lastActivity),
    resourceToken: text(item.resourceToken) || null
  }];
}

/** Reads a `{ sessionId, threadId }` thread key, or null when the value is not one. */
export function readThreadKey(value: unknown): AgentThreadKeyProjection | null {
  const item = record(value);
  const sessionId = text(item?.sessionId);
  const threadId = text(item?.threadId);
  return sessionId && threadId ? { sessionId, threadId } : null;
}

export function readThreadDetail(value: unknown): AgentThreadDetailProjection | null {
  const item = record(value);
  const thread = readThread(record(item?.thread) ?? item)[0];
  if (!item || !thread) return null;
  return {
    ...thread,
    children: list(item.childThreads).flatMap(readThread),
    executions: list(item.executions).flatMap(readExecution)
  };
}

export function readExecution(value: unknown): AgentExecutionProjection[] {
  const item = record(value);
  if (!item) return [];
  const id = text(item.id ?? item.executionId ?? item.threadExecutionId);
  if (!id) return [];
  return [{
    id,
    sessionId: text(item.sessionId),
    threadId: text(item.threadId),
    agentId: text(item.agentId),
    state: text(item.state ?? item.status) || 'Unavailable',
    startedAt: text(item.startedAt),
    finishedAt: text(item.finishedAt),
    durationMs: number(item.durationMs),
    selectedHarnessId: text(item.selectedHarnessId),
    selectedFunctionId: text(item.selectedFunctionId),
    selectedActionId: text(item.selectedActionId),
    permission: permission(item.permission),
    resultSummary: text(item.resultSummary),
    resourceToken: text(item.resourceToken) || null
  }];
}

export function readTrace(value: unknown): AgentTraceProjection | null {
  const item = record(value);
  if (!item) return null;
  const id = text(item.id ?? item.traceId);
  if (!id) return null;
  const scope = record(item.scope);
  return {
    id,
    name: text(item.name) || id,
    state: text(item.state) || 'Unavailable',
    startedAt: text(item.startedAt),
    durationMs: number(item.durationMs),
    agentId: text(item.agentId ?? scope?.agentId),
    sessionId: text(item.sessionId ?? scope?.sessionId),
    threadId: text(item.threadId ?? scope?.threadId),
    executionId: text(item.executionId ?? scope?.executionId),
    spanCount: count(item.spanCount),
    eventCount: count(item.eventCount),
    inputTokens: nullableCount(item.inputTokens),
    outputTokens: nullableCount(item.outputTokens),
    totalTokens: nullableCount(item.totalTokens),
    error: text(item.error),
    spanSource: text(item.spanSource) || 'Unavailable',
    spans: list(item.spans).flatMap(readSpan),
    events: list(item.events).flatMap(readTraceEvent),
    resourceToken: text(item.resourceToken) || null
  };
}

export function readMetrics(value: unknown): AgentMetricsProjection | null {
  const item = record(value);
  if (!item || text(item.source) !== 'canonical-thread-journal') return null;
  const capabilities = record(item.capabilities);
  return {
    source: text(item.source),
    measures: list(item.measures).flatMap(readMetric),
    agents: list(item.agents).flatMap(entry => {
      const agent = record(entry);
      const id = text(agent?.id);
      return id ? [{
        id,
        traces: count(agent?.traces),
        failed: count(agent?.failed),
        averageDurationMs: number(agent?.averageDurationMs),
        totalTokens: count(agent?.totalTokens)
      }] : [];
    }),
    functions: list(item.functions).flatMap(entry => {
      const fn = record(entry);
      const name = text(fn?.function);
      return name ? [{
        harness: text(fn?.harness),
        function: name,
        calls: count(fn?.calls)
      }] : [];
    }),
    capabilities: {
      serverFiltering: capabilities?.serverFiltering === true,
      liveTail: capabilities?.liveTail === true,
      payloadInspection: capabilities?.payloadInspection === true,
      timeRange: text(capabilities?.timeRange) || 'Unavailable',
      truncated: capabilities?.truncated === true
    }
  };
}

export function readEventCatalog(value: unknown): AgentEventCatalogProjection | null {
  const item = record(value);
  if (!item || text(item.source) !== 'canonical-thread-journal') return null;
  const capabilities = record(item.capabilities);
  return {
    source: text(item.source),
    count: count(item.count),
    truncated: item.truncated === true,
    capabilities: {
      liveTail: capabilities?.liveTail === true,
      payloadInspection: capabilities?.payloadInspection === true,
      serverFiltering: capabilities?.serverFiltering === true,
      cursor: text(capabilities?.cursor)
    },
    events: list(item.items).flatMap(readTraceEvent)
  };
}

export function readLiveEvent(value: unknown): AgentTraceEventProjection | null {
  return readTraceEvent(value)[0] ?? null;
}

export function readEventPayload(value: unknown): AgentEventPayloadProjection | null {
  const item = record(value);
  const eventId = text(item?.eventId);
  if (!item || !eventId) return null;
  return {
    state: text(item.state) || 'unavailable',
    eventId,
    type: text(item.type),
    format: text(item.payloadFormat),
    redacted: item.redacted === true,
    payload: text(item.payload) || null
  };
}

function readSpan(value: unknown): AgentTraceSpanProjection[] {
  const item = record(value);
  if (!item) return [];
  const id = text(item.id ?? item.spanId);
  if (!id) return [];
  const attributes = record(item.attributes);
  return [{
    id,
    parentSpanId: text(item.parentSpanId) || null,
    name: text(item.name) || id,
    kind: text(item.kind) || 'Internal',
    status: text(item.status) || 'Unavailable',
    startedAt: text(item.startedAt),
    durationMs: number(item.durationMs),
    attributes: Object.freeze(Object.fromEntries(Object.entries(attributes ?? {})
      .flatMap(([key, member]) => typeof member === 'string' ? [[key, member]] : []))),
    spanEvents: list(item.spanEvents).flatMap(readSpanEvent)
  }];
}

function readSpanEvent(value: unknown): AgentTraceSpanEventProjection[] {
  const item = record(value);
  const name = text(item?.name);
  if (!item || !name) return [];
  const attributes = record(item.attributes);
  return [{
    name,
    timestamp: text(item.timestamp),
    attributes: Object.freeze(Object.fromEntries(Object.entries(attributes ?? {})
      .flatMap(([key, member]) => typeof member === 'string' ? [[key, member]] : [])))
  }];
}

function readTraceEvent(value: unknown): AgentTraceEventProjection[] {
  const item = record(value);
  const id = text(item?.id);
  if (!item || !id) return [];
  return [{
    id,
    type: text(item.type) || 'AgentEvent',
    kind: text(item.kind),
    channel: text(item.channel),
    sequenceNumber: count(item.sequenceNumber),
    occurredAt: text(item.occurredAt),
    threadExecutionId: text(item.threadExecutionId),
    sessionId: text(item.sessionId),
    threadId: text(item.threadId),
    traceId: text(item.traceId),
    spanId: text(item.spanId),
    parentSpanId: text(item.parentSpanId),
    agentId: text(item.agentId),
    source: text(item.source),
    isError: item.isError === true,
    payloadState: text(item.payloadState),
    attributes: Object.fromEntries(Object.entries(record(item.attributes) ?? {}).flatMap(([key, value]) => {
      const textValue = text(value);
      return textValue ? [[key, textValue] as const] : [];
    }))
  }];
}

function readMetric(value: unknown): AgentMetricProjection[] {
  const item = record(value);
  const id = text(item?.id);
  if (!item || !id) return [];
  return [{
    id,
    label: text(item.label) || id,
    value: nullableNumber(item.value),
    unit: text(item.unit),
    available: item.available === true
  }];
}

function permission(value: unknown): PermissionProjection {
  const item = record(value);
  return {
    kind: text(item?.kind) || 'Unavailable',
    requiresPermission: item?.requiresPermission === true,
    authority: text(item?.authority) || null,
    policyId: text(item?.policyId) || null,
    risk: text(item?.risk) || null,
    reason: text(item?.reason) || null,
    source: text(item?.source) || null
  };
}

function record(value: unknown): Record<string, unknown> | null {
  return value !== null && typeof value === 'object' && !Array.isArray(value)
    ? value as Record<string, unknown>
    : null;
}

function list(value: unknown): readonly unknown[] {
  return Array.isArray(value) ? value : [];
}

function strings(value: unknown): readonly string[] {
  return list(value).flatMap(item => {
    const value = text(item);
    return value ? [value] : [];
  });
}

function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

function count(value: unknown): number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : 0;
}

function number(value: unknown): number {
  return typeof value === 'number' && Number.isFinite(value) ? value : 0;
}

function nullableCount(value: unknown): number | null {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : null;
}

function nullableNumber(value: unknown): number | null {
  return typeof value === 'number' && Number.isFinite(value) ? value : null;
}
