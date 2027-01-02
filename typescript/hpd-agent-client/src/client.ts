import {
  AgentClient as EndpointClient,
  type EvaluationsServiceGetEvaluationChecksArgs,
  type EvaluationsServiceGetEvaluationRunsArgs,
} from './generated/services.js';
import type {
  HpdAgentInputEvent,
  HpdAgentResponseInput,
} from './generated/events.js';
import type {
  AIContentDataContent, AIContentTextContent, AIContentUriContent, AgentCapabilitiesDto, AgentDefinitionDto,
  AgentRunConfig, ContentDto, CreateAgentRequest, CreateSessionRequest, CreateThreadRequest, EventCatalogDto,
  ForkThreadRequest, HPDAgentClientToolsClientToolInvokeOutcomeEvent, InputCatalogDto, MiddlewareDescriptorDto,
  ProviderDescriptorDto, SearchSessionsRequest, SessionDto, ThreadDto, ThreadExecutionDto, ThreadGraphDto,
  ToolHarnessDescriptorDto, UpdateAgentRequest, UpdateSessionRequest, UpdateThreadRequest,
} from './generated/models.js';
import { isRecord } from './event-schema.js';
import { observeThread, waitForRetry, type ObserveOptions } from './observation.js';
import {
  HpdApiError,
  HpdStreamError,
  type ClientOptions,
  type ClientToolRegistry,
  type RequestOptions,
} from './runtime.js';
import { ThreadHistoryProjection, type ThreadHistory } from './projection.js';

export interface AgentClientOptions extends ClientOptions {
  baseUrl: string;
}

export class AgentClient {
  readonly api: EndpointClient;
  readonly agents: Agents;
  readonly composition: Composition;
  readonly evaluations: Evaluations;
  readonly sessions: Sessions;

  constructor({ baseUrl, ...options }: AgentClientOptions) {
    this.api = new EndpointClient(baseUrl, options);
    this.agents = new Agents(this.api);
    this.composition = new Composition(this.api);
    this.evaluations = new Evaluations(this.api);
    this.sessions = new Sessions(this.api);
  }
}

/**
 * The agent definitions the runtime runs: code agents, which are read-only and may carry
 * process-local parts, and stored agents, which can be created, changed, and deleted.
 */
export class Agents {
  constructor(private readonly api: EndpointClient) {}

  /** Lists every definition, code agents first. */
  list(options: RequestOptions = {}): Promise<AgentDefinitionDto[]> {
    return this.api.agents.listAgents({}, options);
  }

  get(agentId: string, options: RequestOptions = {}): Promise<AgentDefinitionDto> {
    return this.api.agents.getAgent({ agentId }, options);
  }

  /**
   * Reads the capabilities the agent exposes to its model. Functions are grouped under the
   * ToolHarness that owns them; functions and subagents registered directly on the agent are
   * under `standalone`.
   */
  capabilities(agentId: string, options: RequestOptions = {}): Promise<AgentCapabilitiesDto> {
    return this.api.agents.getAgentCapabilities({ agentId }, options);
  }

  /**
   * Lists the agent's executions across sessions, newest first: the threads it ran on and how
   * each run went. Pass `sessionId` to read one session.
   */
  executions(
    agentId: string,
    query: { sessionId?: string; limit?: number } = {},
    options: RequestOptions = {},
  ): Promise<ThreadExecutionDto[]> {
    return this.api.executions.queryExecutions({ agentId, ...query }, options);
  }

  /**
   * Saves a stored agent. A refused definition rejects with a 400 `HpdApiError` whose problem
   * `errors` are keyed by code (`agent_definition_process_local`, `agent_provider_unknown`,
   * `agent_harness_unknown`, ...), each naming its definition path; a code agent's id rejects
   * with a 409 whose problem `code` is `agent_definition_read_only`.
   */
  create(input: CreateAgentRequest, options: RequestOptions = {}): Promise<AgentDefinitionDto> {
    return this.api.agents.createAgent({ input }, options);
  }

  /** Patches a stored agent. Errors are those of `create`. */
  update(
    agentId: string,
    input: UpdateAgentRequest,
    options: RequestOptions = {},
  ): Promise<AgentDefinitionDto> {
    return this.api.agents.updateAgent({ agentId, input }, options);
  }

  /** Deletes a stored agent; a code agent rejects with a 409 `agent_definition_read_only`. */
  async delete(agentId: string, options: RequestOptions = {}): Promise<void> {
    await this.api.agents.deleteAgent({ agentId }, options);
  }
}

/**
 * What the runtime can run agents with, fixed when it was built: the providers, harnesses, and
 * middleware a definition can name, and the events and inputs its agents use.
 */
export class Composition {
  constructor(private readonly api: EndpointClient) {}

  /** The providers a definition can name, with their families, secret names, and models. */
  providers(options: RequestOptions = {}): Promise<ProviderDescriptorDto[]> {
    return this.api.composition.listCompositionProviders({}, options);
  }

  /** The tool harnesses a definition can reference, by activation identity, with their functions. */
  harnesses(options: RequestOptions = {}): Promise<ToolHarnessDescriptorDto[]> {
    return this.api.composition.listCompositionHarnesses({}, options);
  }

  /** The middleware a definition can declare. */
  middleware(options: RequestOptions = {}): Promise<MiddlewareDescriptorDto[]> {
    return this.api.composition.listCompositionMiddleware({}, options);
  }

  /** The events the runtime's agents emit, with the digest a client checks before decoding them. */
  events(options: RequestOptions = {}): Promise<EventCatalogDto> {
    return this.api.composition.getCompositionEvents({}, options);
  }

  /** The inputs the runtime's agents accept, with their compatibility digest. */
  inputs(options: RequestOptions = {}): Promise<InputCatalogDto> {
    return this.api.composition.getCompositionInputs({}, options);
  }
}

export class Sessions {
  constructor(
    private readonly api: EndpointClient
  ) {}

  /**
   * Creates a session and its first thread, and returns both. `agentId` selects the agent the returned
   * thread handle runs; without it the handle uses the runtime's default agent.
   */
  async create(input: CreateSessionRequest = {}, options: ScopeOptions = {}) {
    const { agentId, ...requestOptions } = options;
    const dto = await this.api.sessions.createSession({ input }, requestOptions);
    if (!dto.firstThreadId) {
      throw new Error(`Session '${dto.id}' was created without a first thread.`);
    }
    return {
      session: new Session(this.api, dto),
      thread: new Thread(this.api, dto.id, dto.firstThreadId, agentId),
    };
  }

  async get(sessionId: string, options: RequestOptions = {}): Promise<Session> {
    return new Session(this.api, await this.api.sessions.getSession({ sessionId }, options));
  }

  async search(
    input: Partial<SearchSessionsRequest> = {},
    options: RequestOptions = {},
  ): Promise<Session[]> {
    const sessions = await this.api.sessions.searchSessions({
      input: { metadata: null, ...input },
    }, options);
    return sessions.map(dto => new Session(this.api, dto));
  }

  async update(
    sessionId: string,
    input: UpdateSessionRequest,
    options: RequestOptions = {},
  ): Promise<Session> {
    return new Session(
      this.api,
      await this.api.sessions.updateSession({ sessionId, input }, options));
  }

  async delete(sessionId: string, options: RequestOptions = {}): Promise<void> {
    await this.api.sessions.deleteSession({ sessionId }, options);
  }
}

export class Session {
  readonly threads: Threads;

  constructor(
    private readonly api: EndpointClient,
    readonly descriptor: SessionDto
  ) {
    this.threads = new Threads(api, descriptor.id);
  }

  get id(): string { return this.descriptor.id; }

  async update(input: UpdateSessionRequest, options: RequestOptions = {}): Promise<Session> {
    return new Session(
      this.api,
      await this.api.sessions.updateSession({ sessionId: this.id, input }, options));
  }

  async delete(options: RequestOptions = {}): Promise<void> {
    await this.api.sessions.deleteSession({ sessionId: this.id }, options);
  }
}

export class Threads {
  constructor(
    private readonly api: EndpointClient,
    private readonly sessionId: string
  ) {}

  async list(options: RequestOptions = {}): Promise<Thread[]> {
    const threads = await this.api.threads.listThreads({ sessionId: this.sessionId }, options);
    return threads.map(dto => this.fromDescriptor(dto));
  }

  async get(threadId: string, options: RequestOptions = {}): Promise<Thread> {
    return this.fromDescriptor(await this.api.threads.getThread(
      { sessionId: this.sessionId, threadId },
      options));
  }

  /** Creates a thread. Threads belong to no agent: pick one per call or with `withAgent`. */
  async create(
    input: Pick<CreateThreadRequest, 'threadId'> & Partial<CreateThreadRequest>,
    options: RequestOptions = {},
  ): Promise<Thread> {
    const dto = await this.api.threads.createThread({
      sessionId: this.sessionId,
      input: { name: null, description: null, tags: null, ...input },
    }, options);
    return this.fromDescriptor(dto);
  }

  private fromDescriptor(dto: ThreadDto): Thread {
    return new Thread(this.api, dto.sessionId, dto.id);
  }
}

export type MessageContent =
  | (Omit<AIContentTextContent, '$type'> & { $type: 'text' })
  | (Omit<AIContentDataContent, '$type'> & { $type: 'data' })
  | (Omit<AIContentUriContent, '$type'> & { $type: 'uri' })
  | StoredAttachment;

export interface StoredAttachment {
  $type: 'hpd:stored-content-reference';
  address: { scope: { value: string }; contentId: string; version: string };
  mediaType: string;
  name?: string;
}

export function storedAttachment(content: ContentDto, sessionId: string, name?: string): StoredAttachment {
  return {
    $type: 'hpd:stored-content-reference',
    address: { scope: { value: sessionId }, contentId: content.contentId, version: content.version },
    mediaType: content.contentType,
    name,
  };
}

export interface ThreadObserveOptions extends ObserveOptions {
  clientTools?: {
    registry: ClientToolRegistry;
    responderId?: string;
    responderGroup?: string;
  };
}

/**
 * How a sent message was admitted. It joins the running turn (`joined`), starts one (`started`), or waits behind a turn
 * it cannot join, such as another agent's (`queued`), and starts after it; its execution then appears on the thread's
 * events. It is never refused for being busy.
 */
export type SendResult =
  | { admission: Extract<AgentAdmission, { type?: 'started' | 'joined' | 'interrupted' | null }>; execution: Execution }
  | { admission: Extract<AgentAdmission, { type?: 'queued' | null }>; execution?: undefined };
export type ThreadRuntimeState = Awaited<
  ReturnType<EndpointClient['agentRuntime']['getAgentThreadRuntimeState']>
>;
export type ThreadContextUsage = Awaited<
  ReturnType<EndpointClient['agentRuntime']['estimateAgentThreadContextUsage']>
>;
export type AdmissionResult = Awaited<
  ReturnType<EndpointClient['agentRuntime']['submitAgentInput']>
>;
/** How the runtime admitted an input: `started`, `interrupted`, `joined`, `queued`, `rejected`, `duplicate` (a `clientInputId` the session already received) or `noExecution`. */
export type AgentAdmission = AdmissionResult['admission'];
export type RespondResult = Awaited<
  ReturnType<EndpointClient['agentInteractions']['respondToAgentRequest']>
>;
export type ExecutionCancellationResult = Awaited<
  ReturnType<EndpointClient['executions']['cancelThreadExecution']>
>;

export type ScopeOptions = RequestOptions & { agentId?: string };
export type SendOptions = ScopeOptions & {
  runConfig?: AgentRunConfig;
  /** Names this input. A queued input's execution lists it in `inputs` on `THREAD_EXECUTION_STARTED`. */
  clientInputId?: string;
};
export type ThreadDeleteOptions = RequestOptions & { recursive?: boolean };
export type ThreadHistoryOptions = RequestOptions;
export type ForkOptions =
  Partial<Omit<ForkThreadRequest, 'fromMessageId'>>
  & ScopeOptions;

/** A thread on the runtime. Reading a thread names no agent; running work on it does. */
interface ThreadScope {
  sessionId: string;
  threadId: string;
}

type UserMessageContent = NonNullable<
  NonNullable<
    NonNullable<
      Extract<HpdAgentInputEvent, { type: 'USER_MESSAGES_INPUT' }>['messages']
    >[number]['contents']
  >[number]
>;

function messageInput(
  input: string | readonly MessageContent[],
  runConfig?: AgentRunConfig,
  agentId?: string,
  clientInputId?: string,
): Extract<HpdAgentInputEvent, { type: 'USER_MESSAGES_INPUT' }> & { version: '1.0' } {
  return {
    version: '1.0',
    type: 'USER_MESSAGES_INPUT',
    ...(agentId ? { agentId } : {}),
    ...(clientInputId ? { clientInputId } : {}),
    runConfig,
    messages: [{
      role: 'user' as const,
      contents: (typeof input === 'string'
        ? [{ $type: 'text', text: input }]
        : [...input]) as UserMessageContent[],
    }],
  };
}

export class Thread {
  readonly content: ThreadContent;
  readonly executions: ThreadExecutions;

  constructor(
    private readonly api: EndpointClient,
    readonly sessionId: string,
    readonly id: string,
    /** The agent this handle runs; undefined uses the runtime's default agent. */
    readonly agentId?: string,
  ) {
    this.content = new ThreadContent(api, sessionId, id);
    this.executions = new ThreadExecutions(api, this.threadScope(), agentId);
  }

  /** A handle to this thread that runs `agentId` when a call that runs work names no agent. */
  withAgent(agentId: string): Thread {
    return new Thread(this.api, this.sessionId, this.id, agentId);
  }

  get(options: RequestOptions = {}): Promise<ThreadDto> {
    return this.api.threads.getThread(
      { sessionId: this.sessionId, threadId: this.id },
      options);
  }

  /** The thread's journal head, its active execution whichever agent runs it, and its pending requests. */
  state(options: RequestOptions = {}): Promise<ThreadRuntimeState> {
    return this.api.agentRuntime.getAgentThreadRuntimeState(this.threadScope(), options);
  }

  async observe(options: ThreadObserveOptions = {}) {
    options.signal?.throwIfAborted();
    const scope = this.threadScope();
    const cursor = options.after ?? { value: '0' };
    const tools = options.clientTools;
    return observeThread(this.api.agentEvents, scope, cursor, tools === undefined ? options : {
      ...options,
      onEvent: async delivery => {
        await options.onEvent?.(delivery);
        const { event, route, phase } = delivery;
        if (event.type !== 'CLIENT_TOOL_INVOKE_REQUEST'
          || !tools.registry.canHandle(event.toolName)) return;
        const capabilities = tools.registry.capabilities;
        const target = event.target;
        if ((target?.responderId && target.responderId !== tools.responderId)
          || (target?.responderGroup && target.responderGroup !== tools.responderGroup)
          || target?.requiredCapabilities?.some(capability => !capabilities.includes(capability))) return;

        if (phase === 'replay') {
          const state = await this.api.agentRuntime.getAgentThreadRuntimeState(
            { sessionId: route.origin.sessionId, threadId: route.origin.threadId },
            options);
          if (!state.pendingRequests.some(({ request }) =>
            isRecord(request) && request.requestId === event.requestId)) return;
        }
        const result = await tools.registry.invoke({ ...event, arguments: { ...event.arguments } });
        // The runtime routes the answer to the agent that raised the request.
        const response = await this.api.agentInteractions.respondToAgentRequest(
          {
            sessionId: route.origin.sessionId,
            threadId: route.origin.threadId,
            input: {
              ...result,
              type: 'CLIENT_TOOL_INVOKE_OUTCOME',
              version: '1.0',
              requestId: event.requestId,
              sourceName: event.sourceName,
              responderId: tools.responderId,
              responderGroup: tools.responderGroup,
              capabilities,
              augmentation: result.augmentation as
                HPDAgentClientToolsClientToolInvokeOutcomeEvent['augmentation'],
            },
          },
          options);
        if (!response.accepted) throw new HpdStreamError(response.message ?? 'Client tool response was not accepted');
      },
    });
  }

  /** Sends a message. It runs `options.agentId`, this handle's agent, or the runtime's default agent. */
  async send(input: string | readonly MessageContent[], options: SendOptions = {}): Promise<SendResult> {
    const agentId = options.agentId ?? this.agentId;
    const result = await this.api.agentRuntime.submitAgentInput(
      { ...this.threadScope(), input: messageInput(input, options.runConfig, agentId, options.clientInputId) },
      options);
    const admission = result.admission;
    switch (admission.type) {
      case 'queued':
        return { admission };
      case 'started':
      case 'joined':
      case 'interrupted':
        return { admission, execution: new Execution(this.api, this.threadScope(), admission.threadExecutionId, agentId) };
      default:
        throw new HpdStreamError(`Unexpected message admission '${admission.type}'`);
    }
  }

  /** Answers a pending request. The runtime routes it to the agent that raised the request. */
  respond(input: HpdAgentResponseInput, options: RequestOptions = {}): Promise<RespondResult> {
    return this.api.agentInteractions.respondToAgentRequest(
      { ...this.threadScope(), input: { ...input, version: '1.0' } },
      options);
  }

  contextUsage(options: RequestOptions = {}): Promise<ThreadContextUsage> {
    return this.api.agentRuntime.estimateAgentThreadContextUsage(this.threadScope(), options);
  }

  graph(options: RequestOptions = {}): Promise<ThreadGraphDto> {
    return this.api.threads.getThreadGraph({ sessionId: this.sessionId }, options);
  }

  async update(input: UpdateThreadRequest, options: RequestOptions = {}): Promise<Thread> {
    const descriptor = await this.api.threads.updateThread(
      { sessionId: this.sessionId, threadId: this.id, input },
      options);
    return new Thread(this.api, descriptor.sessionId, descriptor.id, this.agentId);
  }

  async delete(options: ThreadDeleteOptions = {}): Promise<void> {
    await this.api.threads.deleteThread(
      {
        sessionId: this.sessionId,
        threadId: this.id,
        recursive: options.recursive,
      },
      options);
  }

  async history(options: ThreadHistoryOptions = {}): Promise<ThreadHistory> {
    const state = await this.api.agentRuntime.getAgentThreadRuntimeState(this.threadScope(), options);
    const sequence = state.observedCursor.sequenceNumber;
    if (sequence == null || !Number.isSafeInteger(sequence) || sequence < 0) {
      throw new HpdStreamError('Runtime state did not provide a valid journal head');
    }
    // History observes the exact thread, whose cursor is the thread's own sequence number.
    const head = { value: String(sequence) };
    if (sequence === 0) {
      return { messages: [], appliedCursor: Object.freeze({ ...head }) };
    }

    const projection = new ThreadHistoryProjection();
    let settle!: () => void;
    const reachedHead = new Promise<void>(resolve => {
      settle = resolve;
    });
    const observation = await this.observe({
      ...options,
      after: { value: '0' },
      onEvent: delivery => {
        projection.project(delivery.event);
        const position: unknown = (delivery.event as unknown as Record<string, unknown>).threadSequenceNumber;
        if (delivery.cursor !== undefined && typeof position === 'number' && position >= sequence) {
          settle();
        }
      },
    });
    try {
      await Promise.race([
        reachedHead,
        observation.done.then(() => {
          throw new HpdStreamError('Observation ended before the history head was reached');
        }),
      ]);
    } finally {
      await observation.close();
    }
    return {
      messages: projection.snapshot(),
      appliedCursor: Object.freeze({ ...head }),
    };
  }

  async fork(fromMessageId: string, options: ForkOptions = {}): Promise<Thread> {
    const { agentId, signal, timeoutMs, headers, ...input } = options;
    const requestOptions = { signal, timeoutMs, headers };
    const { target } = await this.api.threads.forkThread(
      {
        ...this.threadScope(),
        input: {
          newThreadId: null, name: null, description: null, tags: null,
          agentId: agentId ?? this.agentId ?? null,
          ...input,
          fromMessageId,
        },
      },
      requestOptions);
    return new Thread(this.api, target.sessionId, target.id, this.agentId);
  }

  private threadScope(): ThreadScope {
    return { sessionId: this.sessionId, threadId: this.id };
  }
}

export type ContentHandle = ContentDto & {
  toMessageContent(name?: string): StoredAttachment;
};

export class ThreadContent {
  constructor(
    private readonly api: EndpointClient,
    private readonly sessionId: string,
    private readonly threadId: string,
  ) {}

  async upload(file: Blob, name?: string, options: RequestOptions = {}): Promise<ContentHandle> {
    const input = new FormData();
    if (name === undefined) input.append('file', file);
    else input.append('file', file, name);
    return this.handle(await this.api.content.uploadContent(
      { sessionId: this.sessionId, threadId: this.threadId, input },
      options));
  }

  async list(options: RequestOptions = {}): Promise<ContentHandle[]> {
    const content = await this.api.content.listContent(
      { sessionId: this.sessionId, threadId: this.threadId },
      options);
    return content.map(item => this.handle(item));
  }

  download(contentId: string, options: RequestOptions = {}): Promise<ArrayBuffer> {
    return this.api.content.downloadContent(
      { sessionId: this.sessionId, threadId: this.threadId, contentId },
      options);
  }

  async delete(contentId: string, options: RequestOptions = {}): Promise<void> {
    await this.api.content.deleteContent(
      { sessionId: this.sessionId, threadId: this.threadId, contentId },
      options);
  }

  private handle(content: ContentDto): ContentHandle {
    return Object.assign(content, {
      toMessageContent: (name?: string) => storedAttachment(content, this.sessionId, name),
    });
  }
}

export class ThreadExecutions {
  constructor(
    private readonly api: EndpointClient,
    private readonly thread: ThreadScope,
    private readonly agentId?: string,
  ) {}

  /** Every execution on the thread, whichever agent ran it, in start order. */
  list(options: RequestOptions = {}): Promise<ThreadExecutionDto[]> {
    return this.api.executions.listThreadExecutions(this.thread, options);
  }

  get(threadExecutionId: string, _options: RequestOptions = {}): Promise<Execution> {
    return Promise.resolve(new Execution(this.api, this.thread, threadExecutionId, this.agentId));
  }
}

export class Execution {
  constructor(
    private readonly api: EndpointClient,
    private readonly thread: ThreadScope,
    readonly id: string,
    /** The agent that runs this execution, when the caller already knows it. */
    private agentId?: string,
  ) {}

  get(options: RequestOptions = {}): Promise<ThreadExecutionDto> {
    return this.api.executions.getThreadExecution(
      { ...this.thread, threadExecutionId: this.id },
      options);
  }

  async wait(options: RequestOptions = {}): Promise<ThreadExecutionDto> {
    while (true) {
      options.signal?.throwIfAborted();
      try {
        const state = await this.get(options);
        options.signal?.throwIfAborted();
        if (state.finishedAt != null || state.status.toLowerCase() === 'interrupted') return state;
      } catch (error) {
        // Admission can precede the first committed execution event.
        if (!(error instanceof HpdApiError) || error.status !== 404) throw error;
      }
      await waitForRetry(500, options.signal);
    }
  }

  cancel(options: RequestOptions = {}): Promise<ExecutionCancellationResult> {
    return this.api.executions.cancelThreadExecution(
      { ...this.thread, threadExecutionId: this.id },
      options);
  }
}

export interface EvaluationRange {
  from?: string;
  to?: string;
}

export class Evaluations {
  constructor(private readonly api: EndpointClient) {}

  catalog(options: RequestOptions = {}) {
    return this.api.evaluations.getEvaluatorCatalog({}, options);
  }

  /** Every check with how often it passed. */
  summary(range: EvaluationRange = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getCheckSummary(range, options);
  }

  /** What checks said: by check, agent, thread, turn or experiment. */
  checks(query: EvaluationsServiceGetEvaluationChecksArgs = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getEvaluationChecks(query, options);
  }

  /** The names of the stored batches, the newest first. */
  experiments(count?: number, options: RequestOptions = {}) {
    return this.api.evaluations.getEvaluationExperiments({ count }, options);
  }

  /** The runs of batches: by experiment, case, repeat, agent or outcome. */
  runs(query: EvaluationsServiceGetEvaluationRunsArgs = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getEvaluationRuns(query, options);
  }

  /** How often a check passed and failed. */
  rates(checkId: string, range: EvaluationRange = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getCheckRates({ checkId, ...range }, options);
  }

  /** A check over time. The step is an ISO 8601 duration, an hour when it is left out. */
  trend(
    checkId: string,
    range: Required<Pick<EvaluationRange, 'from' | 'to'>>,
    step?: string,
    options: RequestOptions = {},
  ) {
    return this.api.evaluations.getCheckTrend({ checkId, ...range, step }, options);
  }

  /** The calls and tokens of judges, by evaluator. */
  judgeUsage(range: EvaluationRange = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getJudgeUsage(range, options);
  }

  compareAgents(
    checkId: string,
    agentIds: readonly string[],
    range: EvaluationRange = {},
    options: RequestOptions = {},
  ) {
    return this.api.evaluations.getAgentComparison({ checkId, agentIds: agentIds.join(','), ...range }, options);
  }

  compareThreads(
    checkIds: readonly string[],
    sessionId: string,
    threadId1: string,
    threadId2: string,
    options: RequestOptions = {},
  ) {
    return this.api.evaluations.getThreadComparison(
      { checkIds: checkIds.join(','), sessionId, threadId1, threadId2 },
      options);
  }

  toolUsage(range: EvaluationRange = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getToolUsage(range, options);
  }

  safety(range: EvaluationRange = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getSafetyAnalytics(range, options);
  }

  /** How the attacks of red team batches went. */
  redTeam(query: EvaluationRange & { experiment?: string } = {}, options: RequestOptions = {}) {
    return this.api.evaluations.getRedTeamAnalytics(query, options);
  }
}
