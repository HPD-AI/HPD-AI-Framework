import { clientToolText, EventTypes, type AgentClient, type ThreadObservation } from '@hpd-research/hpd-agent-client';
import type {
  AIContent, AgentEvent, AgentResponseInput, AgentRunInputEvent, ClientToolInvokeOutcome,
  InputSubmissionResult, RespondResult, ThreadJournalCursor,
  UserMessageContent,
} from './types.js';
import { createThreadProjection } from './thread-projection.js';
import { loadThreadSnapshot } from './load-thread-snapshot.js';
import { getTextSubmissionState } from './selectors.js';
import { eventBelongsToScope, withThreadScope } from './scope.js';
import type {
  ThreadController,
  ThreadControllerOptions,
  ConnectOptions,
  ClientToolOutcomeInput,
  ClientToolRuntimeRequest,
  QuestionAnswer,
  QuestionOutcome,
  QuestionRuntimeRequest,
  InterruptOptions,
  ThreadExtensionEventContext,
  PermissionRuntimeRequest,
  AnswerClientToolRequestOptions,
  RehydrateOptions,
  SendMessageInput,
  SendMessageOptions,
} from './types.js';

export function createThreadController(options: ThreadControllerOptions): ThreadController {
  return new ThreadControllerImpl(options);
}

/** The controller observes its exact thread, whose SSE cursor is that thread's journal sequence number. */
function journalCursor(cursor: Readonly<{ value: string }> | undefined): ThreadJournalCursor | undefined {
  if (cursor === undefined || !/^\d+$/.test(cursor.value)) return undefined;
  return { sequenceNumber: Number(cursor.value) };
}

class ThreadControllerImpl implements ThreadController {
  readonly scope;
  readonly projection;
  private readonly client: AgentClient;
  private readonly autoConnectOnSend: boolean;
  private readonly allowScopeLessEvents: boolean;
  private observation?: ThreadObservation;
  private disposed = false;
  private _connected = false;
  private _loading = false;
  private _error: string | null = null;
  private appliedCursor: ThreadJournalCursor = { sequenceNumber: 0 };
  private optimisticInputIndex = 0;
  private readonly runAgentId: string | undefined;

  constructor(options: ThreadControllerOptions) {
    this.client = options.client;
    this.scope = {
      sessionId: options.sessionId,
      threadId: options.threadId,
    };
    this.runAgentId = options.runAgentId;
    if (options.projection && options.extensions?.length) {
      throw new Error('Configure extensions on the supplied projection instead of passing both projection and extensions.');
    }
    this.projection = options.projection ?? createThreadProjection({ extensions: options.extensions });
    this.autoConnectOnSend = options.autoConnectOnSend ?? true;
    this.allowScopeLessEvents = options.allowScopeLessEvents ?? false;
  }

  get connected(): boolean {
    return this._connected;
  }

  get loading(): boolean {
    return this._loading;
  }

  get error(): string | null {
    return this._error;
  }

  clearError(): void {
    this._error = null;
    this.projection.clearError();
  }

  async start(options: RehydrateOptions & ConnectOptions = {}): Promise<void> {
    await this.rehydrate(options);
    await this.connect(options);
  }

  async rehydrate(options: RehydrateOptions = {}): Promise<void> {
    this.throwIfDisposed();
    this._loading = true;
    this._error = null;
    try {
      const snapshot = await loadThreadSnapshot({
        client: this.client,
        ...this.scope,
      }, options);
      // Live observation resumes after everything the snapshot already projected.
      const lastRead = snapshot.events.reduce(
        (last, event) => Math.max(last, event.threadSequenceNumber ?? 0),
        snapshot.observedCursor.sequenceNumber,
      );
      this.appliedCursor = { sequenceNumber: lastRead };
      this.projection.rehydrate(snapshot);
    } catch (error) {
      this._error = error instanceof Error ? error.message : String(error);
      throw error;
    } finally {
      this._loading = false;
    }
  }

  async connect(options: ConnectOptions = {}): Promise<void> {
    this.throwIfDisposed();
    if (this.connected) return;

    try {
      const { sessionId, threadId } = this.scope;
      const thread = await (await this.client.sessions.get(sessionId)).threads.get(threadId);
      const observation = await thread.observe({
        after: { value: String(this.appliedCursor.sequenceNumber) },
        signal: options.signal,
        onEvent: ({ event, phase, route, cursor }) =>
          this.handleEvent(event, {
            phase,
            route,
            cursor: journalCursor(cursor),
          }),
        onUnknownEvent: ({ event, phase, route, cursor }) =>
          this.handleEvent(event as AgentEvent, {
            phase,
            route,
            cursor: journalCursor(cursor),
          }),
      });
      this.observation = observation;
      this._connected = true;
      void observation.done.catch(error => {
        this._error = error instanceof Error ? error.message : String(error);
      }).finally(() => {
        if (this.observation === observation) this._connected = false;
      });
    } catch (error) {
      this._error = error instanceof Error ? error.message : String(error);
      throw error;
    }
  }

  async disconnect(): Promise<void> {
    const observation = this.observation;
    this.observation = undefined;
    this._connected = false;
    await observation?.close();
  }

  async dispose(): Promise<void> {
    if (this.disposed) return;
    this.disposed = true;
    await this.disconnect();
  }

  async sendMessage(input: SendMessageInput, options: SendMessageOptions = {}): Promise<void> {
    this.throwIfDisposed();
    const contents = [...input.contents];
    if (contents.length === 0) {
      throw new Error('Thread message submission requires at least one content item.');
    }

    const submission = getTextSubmissionState(this.projection.getSnapshot());
    if (!submission.canSubmit) {
      throw new Error(`Thread message submission is blocked: ${submission.reason ?? 'unknown'}.`);
    }

    if (!this.connected) {
      if (!this.autoConnectOnSend) {
        throw new Error('Thread controller is not connected.');
      }
      await this.connect({ signal: options.signal });
    }

    const clientInputId = `client:user:${Date.now()}:${this.optimisticInputIndex++}`;
    this.projectOptimisticUserMessage(contents, clientInputId, input.additionalProperties);
    // While an execution runs, the message joins it, so it goes to the agent running it.
    const running = this.projection.getSnapshot().threadExecution;
    const runningAgentId = running?.status === 'active' ? running.agentId : undefined;

    try {
      await this.run({
        type: 'USER_MESSAGES_INPUT',
        sessionId: this.scope.sessionId,
        threadId: this.scope.threadId,
        messages: [{
          role: 'user',
          contents: contents as UserMessageContent[],
          additionalProperties: input.additionalProperties,
        }],
        runConfig: options.runConfig,
        clientInputId,
      }, runningAgentId);
    } catch (error) {
      // The input was not accepted: the message it showed at once was never sent.
      this.projection.removeOptimisticUserMessage(clientInputId);
      throw error;
    }
  }

  /** Submits input to `agentId`, or to this controller's run agent, or to the runtime's default agent. */
  async run(input: AgentRunInputEvent, agentId?: string): Promise<InputSubmissionResult> {
    this.throwIfDisposed();
    const runAgent = agentId ?? this.runAgentId;
    return this.client.api.agentRuntime.submitAgentInput({
      ...this.scope,
      input: { ...input, ...(runAgent ? { agentId: runAgent } : {}), version: '1.0' },
    });
  }

  async respond(input: AgentResponseInput): Promise<RespondResult> {
    this.throwIfDisposed();
    return this.client.api.agentInteractions.respondToAgentRequest({ ...this.scope, input: { ...input, version: '1.0' } });
  }

  async interrupt(options: InterruptOptions = {}): Promise<InputSubmissionResult> {
    this.throwIfDisposed();
    options.signal?.throwIfAborted();
    const state = await this.client.api.agentRuntime.getAgentThreadRuntimeState(this.scope);
    if (!state.activeExecution) {
      return {
        admission: { type: 'noExecution' },
        result: { type: 'control', disposition: 'no_active_execution', threadExecutionId: null },
      };
    }
    const result = await this.client.api.executions.cancelThreadExecution({
      ...this.scope,
      threadExecutionId: state.activeExecution.threadExecutionId,
    });
    return {
      admission: { type: 'noExecution' },
      result: {
        type: 'control',
        disposition: result.cancellationApplied ? 'accepted' : 'no_active_execution',
        threadExecutionId: result.threadExecutionId,
      },
    };
  }

  async approve(requestId: string, choiceId?: string): Promise<RespondResult> {
    this.throwIfDisposed();
    const pending = this.projection.getSnapshot().pendingRuntimeRequests
      .find((request): request is PermissionRuntimeRequest =>
        request.kind === 'permission' && request.id === requestId);
    if (!pending) return missingRequest(requestId);

    return this.respond({
      type: EventTypes.PERMISSION_RESPONSE,
      requestId,
      sourceName: pending.request.sourceName,
      choiceId: (() => {
        const choice = pending.request.choices.find(candidate => candidate.kind === 'Allow' &&
          (choiceId === undefined || candidate.id === choiceId));
        if (!choice) throw new Error('No matching declared Allow choice');
        return choice.id;
      })(),
    });
  }

  async deny(requestId: string, reason?: string): Promise<RespondResult> {
    this.throwIfDisposed();
    const pending = this.projection.getSnapshot().pendingRuntimeRequests
      .find((request): request is PermissionRuntimeRequest =>
        request.kind === 'permission' && request.id === requestId);
    if (!pending) return missingRequest(requestId);

    return this.respond({
      type: EventTypes.PERMISSION_RESPONSE,
      requestId,
      sourceName: pending.request.sourceName,
      choiceId: (() => {
        const choice = pending.request.choices.find(candidate => candidate.kind === 'Deny');
        if (!choice) throw new Error('No declared Deny choice');
        return choice.id;
      })(),
      feedback: reason,
    });
  }

  async answerQuestion(requestId: string, answer: string): Promise<RespondResult> {
    this.throwIfDisposed();
    const pending = this.findQuestion(requestId);
    const question = pending?.request.questions[0];
    if (!pending || !question) return missingRequest(requestId);

    return this.respond({
      type: 'QUESTION_RESPONSE',
      requestId,
      sourceName: pending.request.sourceName,
      outcome: 'Answered',
      answers: [{ questionId: question.id, selectedOptionIds: [], customText: answer }],
    });
  }

  async answerQuestions(
    requestId: string,
    answers: readonly QuestionAnswer[],
    outcome: QuestionOutcome = 'Answered',
  ): Promise<RespondResult> {
    this.throwIfDisposed();
    const pending = this.findQuestion(requestId);
    if (!pending) return missingRequest(requestId);

    return this.respond({
      type: 'QUESTION_RESPONSE',
      requestId,
      sourceName: pending.request.sourceName,
      outcome,
      answers: answers.map((answer) => ({ ...answer, selectedOptionIds: [...answer.selectedOptionIds] })),
    });
  }

  private findQuestion(requestId: string): QuestionRuntimeRequest | undefined {
    return this.projection.getSnapshot().pendingRuntimeRequests
      .find((request): request is QuestionRuntimeRequest =>
        request.kind === 'question' && request.id === requestId);
  }

  async answerClientToolRequest(
    requestId: string,
    outcome: ClientToolOutcomeInput,
    options: AnswerClientToolRequestOptions = {},
  ): Promise<RespondResult> {
    this.throwIfDisposed();
    const pending = this.projection.getSnapshot().pendingRuntimeRequests
      .find((request): request is ClientToolRuntimeRequest =>
        request.kind === 'client-tool' && request.id === requestId);
    if (!pending) return missingRequest(requestId);

    const normalized = normalizeClientToolOutcome(requestId, outcome);

    return this.respond({
      type: EventTypes.CLIENT_TOOL_INVOKE_OUTCOME,
      requestId,
      outcome: normalized.outcome,
      content: normalized.content,
      errorMessage: normalized.errorMessage,
      clientOperationId: normalized.clientOperationId,
      augmentation: normalized.augmentation ?? options.augmentation,
      responderId: options.responderId,
      responderGroup: options.responderGroup,
      capabilities: options.capabilities,
    });
  }

  private handleEvent(event: AgentEvent, context: ThreadExtensionEventContext): void {
    if (!eventBelongsToScope(event, this.scope, { allowScopeLess: this.allowScopeLessEvents })) {
      return;
    }
    this.projection.project(event, context);
    if (event.threadSequenceNumber && event.threadSequenceNumber > this.appliedCursor.sequenceNumber) {
      this.appliedCursor = { sequenceNumber: event.threadSequenceNumber };
    }
  }

  private projectOptimisticUserMessage(
    contents: readonly AIContent[],
    clientInputId: string,
    additionalProperties?: Record<string, unknown>,
  ): void {
    const messageId = `optimistic:user:${clientInputId}`;

    this.projection.project(withThreadScope({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId,
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      persistence: 'ThreadHistory',
      clientInputId,
      optimistic: true,
      additionalProperties,
    }, this.scope));
    for (const content of contents) {
      if (content.$type === 'text' && typeof content.text === 'string') {
        this.projection.project(withThreadScope({
          type: EventTypes.TEXT_DELTA,
          messageId,
          text: content.text,
        }, this.scope));
      } else {
        this.projection.project(withThreadScope({
          type: EventTypes.CONTENT_ADDED,
          messageId,
          content,
        }, this.scope));
      }
    }
    this.projection.project(withThreadScope({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId,
    }, this.scope));
  }

  private throwIfDisposed(): void {
    if (this.disposed) {
      throw new Error('Thread controller has been disposed.');
    }
  }


}

function missingRequest(requestId: string): RespondResult {
  return {
    status: 1,
    requestId,
    message: 'The request is not pending in this thread projection.',
    accepted: false,
  };
}

function normalizeClientToolOutcome(
  requestId: string,
  outcome: ClientToolOutcomeInput,
): ClientToolInvokeOutcome {
  if (typeof outcome === 'string' || Array.isArray(outcome)) {
    return typeof outcome === 'string'
      ? {
          requestId,
          ...clientToolText(outcome),
          augmentation: undefined as ClientToolInvokeOutcome['augmentation'],
        }
      : { requestId, outcome: 'Completed', content: outcome };
  }

  if (outcome.requestId !== requestId) {
    throw new Error('Client tool outcome requestId must match the pending request.');
  }

  return outcome;
}
