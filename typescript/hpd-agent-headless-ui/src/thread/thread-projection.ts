import { EventTypes, type HpdAgentEvent as KnownAgentEvent, type ThreadExecutionDto,
  type InlineHPDAgentMessageTurnFinishedEventUsage as MessageTurnUsageSummary } from '@hpd-research/hpd-agent-client';
import type {
  AgentMessagePersistence, AgentMessageSource, AgentMessageVisibility, AIContent, AgentEvent, AgentQuestion, AgentRequestEvent,
  ClientToolRequest,
  Message,
  MessagePlacement,
  MessageRole,
  PermissionRequest,
  QuestionRequest,
  RuntimeRequest,
  RuntimeRequestBase,
  ThreadActivity,
  ThreadContextUsage,
  ThreadEventExtension,
  ThreadExtensionEventContext,
  ThreadExtensionReduceContext,
  ThreadTimelineExtensionItem,
  ThreadWorkExtensionPart,
  ThreadExtensionState,
  ThreadProjection,
  ThreadProjectionListener,
  ThreadProjectionOptions,
  ThreadProjectionSnapshot,
  ThreadExecutionView,
  SubAgentInvocation,
  ThreadSnapshot,
  ThreadTimelineItem,
  ThreadWorkGroup,
  ThreadWorkPart,
  ToolCall,
  Unsubscribe,
} from './types.js';

interface ProjectionContext {
  turnId: string | null;
  executionId: string | null;
  sequenceNumber?: number;
  timestamp?: string;
}

interface ProjectionEventContext {
  messageTurnId?: string | null;
  threadExecutionId?: string | null;
  sequenceNumber?: number;
  timestamp?: string | null;
}

interface MessagePolicy {
  source?: AgentMessageSource;
  visibility?: AgentMessageVisibility;
  persistence?: AgentMessagePersistence;
}

const missingEventTimestamp = new Date(0);

export function createThreadProjection(options: ThreadProjectionOptions = {}): ThreadProjection {
  return new ThreadProjectionImpl(options);
}

class ThreadProjectionImpl implements ThreadProjection {
  private snapshot: ThreadProjectionSnapshot = createInitialSnapshot();
  private readonly extensions = new Map<string, ThreadEventExtension>();
  private listeners = new Set<ThreadProjectionListener>();
  private muted = false;
  private emitRevision = 0;
  /** Messages showing live text the journal has not stored yet; their stored delta, read after a reconnect, replaces it. */
  private readonly uncommittedText = new Set<string>();
  /** Tool calls extensions claimed, by call id, mapped to the claiming extension's key. */
  private readonly claims = new Map<string, string>();
  /** Rows extensions wrote, by item id; a row is placed where its first write found a place. */
  private readonly extensionRows = new Map<string, ExtensionRowPlacement>();

  constructor(options: ThreadProjectionOptions) {
    for (const extension of options.extensions ?? []) {
      if (!extension.key.trim()) {
        throw new Error('Thread event extensions require a non-empty key.');
      }
      if (this.extensions.has(extension.key)) {
        throw new Error(`Duplicate thread event extension '${extension.key}'.`);
      }
      this.extensions.set(extension.key, extension);
    }
    this.snapshot = createInitialSnapshot(this.extensionState());
  }

  getSnapshot(): ThreadProjectionSnapshot {
    return cloneSnapshot(this.snapshot);
  }

  subscribe(listener: ThreadProjectionListener): Unsubscribe {
    this.listeners.add(listener);
    listener(this.getSnapshot());
    return () => {
      this.listeners.delete(listener);
    };
  }

  rehydrate(snapshot: ThreadSnapshot): void {
    const threadExecution = selectThreadExecution(snapshot.activeExecution, snapshot.executions);
    this.uncommittedText.clear();
    this.claims.clear();
    this.extensionRows.clear();
    this.snapshot = {
      ...createInitialSnapshot(this.extensionState()),
      thread: snapshot.thread ?? this.snapshot.thread,
      threadExecution,
      currentExecutionId: threadExecution?.status === 'active' ? threadExecution.threadExecutionId : null,
      error: threadExecution?.status === 'failed' ? threadExecution.errorMessage ?? 'Thread execution failed' : null,
    };
    this.snapshot = refreshSnapshot(this.snapshot);

    this.muted = true;
    try {
      for (const event of snapshot.events) {
        this.project(event, { phase: 'rehydrate' });
      }
      for (const pending of snapshot.pendingRequests ?? []) {
        this.project({
          ...pending.request,
          timestamp: pending.request.timestamp ?? pending.createdAt,
        }, { phase: 'rehydrate' });
      }
    } finally {
      this.muted = false;
    }

    const replayedThreadExecution = selectThreadExecution(snapshot.activeExecution, snapshot.executions);
    if (replayedThreadExecution) {
      const replayedExecutionIsActive = replayedThreadExecution.status === 'active';
      this.snapshot = refreshSnapshot({
        ...this.snapshot,
        threadExecution: replayedThreadExecution,
        currentExecutionId: replayedExecutionIsActive
          ? this.snapshot.currentExecutionId ?? replayedThreadExecution.threadExecutionId
          : this.snapshot.currentExecutionId,
        error: replayedThreadExecution.status === 'failed'
          ? replayedThreadExecution.errorMessage ?? 'Thread execution failed'
          : this.snapshot.error,
      });
    }

    this.emit();
  }

  project(event: AgentEvent, context: ThreadExtensionEventContext = { phase: 'live' }): void {
    const emitRevision = this.emitRevision;
    const extensionWrites = this.applyExtensions(event, context);
    const known = event as KnownAgentEvent;

    switch (known.type) {
      case EventTypes.CONTENT_ADDED:
        this.onContentAdded(known, known.messageId, known.content);
        break;
      case EventTypes.USER_MESSAGE:
        this.onUserMessage(known, known.messageId, known.text);
        break;
      case EventTypes.TEXT_MESSAGE_START:
        this.onTextMessageStart(known, known.messageId, known.role);
        break;
      case EventTypes.TEXT_DELTA:
        // A delta the journal stored carries its sequence number; a live one does not.
        this.onTextDelta(known.messageId, known.text, (known.threadSequenceNumber ?? 0) > 0);
        break;
      case EventTypes.TEXT_MESSAGE_END:
        this.onTextMessageEnd(known.messageId);
        break;
      case EventTypes.THREAD_MESSAGE_REPLACED:
        this.onThreadMessageReplaced(known.messageId, {
          ...known.replacement,
          messageId: known.replacement.messageId ?? known.messageId,
          role: typeof known.replacement.role === 'string' ? known.replacement.role : 'assistant',
          contents: readContents(known.replacement.contents),
          additionalProperties: readRecordProperty(known.replacement, 'additionalProperties'),
        });
        break;
      case EventTypes.REASONING_MESSAGE_START:
        this.onReasoningMessageStart(known, known.messageId);
        break;
      case EventTypes.REASONING_DELTA:
        this.onReasoningDelta(known, known.messageId, known.text);
        break;
      case EventTypes.REASONING_MESSAGE_END:
        this.onReasoningMessageEnd(known.messageId);
        break;
      case EventTypes.TOOL_CALL_START:
        this.onToolCallStart(known, {
          callId: known.callId,
          name: known.name,
          messageId: known.messageId,
          toolharnessName: known.toolHarnessName ?? undefined,
          callType: known.callType ?? undefined,
        });
        break;
      case EventTypes.TOOL_CALL_ARGS:
        this.onToolCallArgs(known.callId, known.argsJson);
        break;
      case EventTypes.TOOL_CALL_RESULT:
        this.onToolCallResult(known);
        break;
      case EventTypes.TOOL_CALL_END:
        this.onToolCallEnd(known);
        break;
      case EventTypes.PERMISSION_REQUEST:
        this.addPermission(known, known);
        break;
      case 'PERMISSION_RESPONSE':
        this.removePendingRequest(known.requestId);
        break;
      case EventTypes.USER_QUESTION_REQUEST:
        if (known.questions.length === 0) break;
        this.addQuestion({
          requestId: known.requestId,
          sourceName: known.sourceName,
          questions: known.questions.map(cloneQuestion),
          agentName: known.metadata?.agentName,
        }, known);
        break;
      case 'QUESTION_RESPONSE':
        this.removeQuestion(known.requestId);
        break;
      case EventTypes.CLIENT_TOOL_INVOKE_REQUEST:
        this.addClientToolRequest({
          requestId: known.requestId,
          sourceName: known.sourceName ?? undefined,
          toolName: known.toolName,
          callId: known.callId,
          arguments: { ...known.arguments },
          description: known.description ?? undefined,
          responsePolicy: known.responsePolicy ?? undefined,
          target: known.target,
          visibility: known.visibility ?? undefined,
        }, known);
        break;
      case EventTypes.CLIENT_TOOL_INVOKE_OUTCOME:
        this.removeClientToolRequest(known.requestId);
        break;
      case EventTypes.AGENT_REQUEST_TERMINATED:
        this.removePendingRequest(known.requestId);
        break;
      case EventTypes.MESSAGE_TURN_STARTED:
        this.startWorkGroup({
          turnId: known.messageTurnId,
          executionId: this.snapshot.currentExecutionId,
          sequenceNumber: known.threadSequenceNumber ?? undefined,
        }, known.agentName, known.timestamp ?? undefined);
        break;
      case EventTypes.AGENT_TURN_FINISHED:
        this.recordAgentTurnUsage(known.usage ?? undefined, known.timestamp ?? undefined);
        break;
      case EventTypes.MESSAGE_TURN_FINISHED:
        this.finishWorkGroup(
          known.messageTurnId,
          'worked',
          known.timestamp ?? undefined,
          undefined,
          aggregateMessageTurnUsage(known.usage),
        );
        this.snapshot = refreshSnapshot({
          ...this.snapshot,
          currentTurnId: null,
        });
        this.emit();
        break;
      case EventTypes.MESSAGE_TURN_ERROR: {
        // A turn ended by Stop (or another cancellation) carries `cancellation`: it was stopped, not failed, so it
        // finishes as cancelled and blocks nothing.
        const cancelled = known.cancellation != null;
        this.finishWorkGroup(
          this.snapshot.currentTurnId ?? known.messageTurnId ?? null,
          cancelled ? 'cancelled' : 'failed',
          event.timestamp ?? undefined,
          cancelled ? null : known.errorMessage,
          aggregateMessageTurnUsage(known.usage),
        );
        this.snapshot = refreshSnapshot({
          ...this.snapshot,
          error: cancelled ? this.snapshot.error : known.errorMessage,
        });
        this.emit();
        break;
      }
      case EventTypes.THREAD_EXECUTION_STARTED:
        this.snapshot = refreshSnapshot({
          ...this.snapshot,
          threadExecution: {
            threadExecutionId: known.threadExecutionId,
            agentId: known.agentId,
            status: 'active',
            startedAt: known.startedAt,
          },
          currentExecutionId: known.threadExecutionId,
          error: null,
        });
        this.emit();
        break;
      case EventTypes.THREAD_EXECUTION_FINISHED: {
        const status = known.outcome === 'Failed'
          ? 'failed'
          : known.outcome === 'Cancelled'
            ? 'cancelled'
            : 'succeeded';
        const currentExecution = this.snapshot.threadExecution;
        // Only work still running ends with the execution; a turn that already ended keeps its own outcome.
        if ((status === 'failed' || status === 'cancelled')
          && findCurrentWorkGroup(this.snapshot, this.snapshot.currentTurnId)?.status === 'working') {
          this.finishWorkGroup(this.snapshot.currentTurnId, status, known.finishedAt, known.error?.message ?? null);
        }
        this.snapshot = refreshSnapshot({
          ...this.snapshot,
          threadExecution: {
            threadExecutionId: known.threadExecutionId,
            agentId: known.agentId,
            status,
            startedAt: currentExecution && currentExecution.threadExecutionId === known.threadExecutionId
              ? currentExecution.startedAt
              : undefined,
            finishedAt: known.finishedAt,
            errorType: known.error?.type,
            errorMessage: known.error?.message,
          },
          currentExecutionId: null,
          // A stopped run is not an error to show, even when it carries the cancellation's message.
          error: status === 'failed' ? known.error?.message ?? this.snapshot.error : this.snapshot.error,
        });
        this.emit();
        break;
      }
      case EventTypes.SUBAGENT_INVOCATION_STARTED:
        this.updateSubAgentInvocation({
          invocationId: known.invocationId,
          parentToolCallId: known.parentToolCallId,
          childAgentId: known.childAgentId,
          childSessionId: known.childSessionId,
          childThreadId: known.childThreadId,
          roleName: known.roleName,
          mode: known.mode,
          status: 'active',
          startedAt: known.timestamp ?? undefined,
        });
        break;
      case EventTypes.SUBAGENT_INVOCATION_COMPLETED:
        this.completeSubAgentInvocation(known.invocationId, {
          status: 'completed',
          summary: known.summary,
          completedAt: known.timestamp ?? undefined,
        });
        break;
      case EventTypes.SUBAGENT_INVOCATION_FAILED:
        this.completeSubAgentInvocation(known.invocationId, {
          status: 'failed',
          errorType: known.errorType,
          errorMessage: known.message,
          completedAt: known.timestamp ?? undefined,
        });
        break;
      case EventTypes.SUBAGENT_INVOCATION_CANCELLED:
        this.completeSubAgentInvocation(known.invocationId, {
          status: 'cancelled',
          errorMessage: known.reason,
          completedAt: known.timestamp ?? undefined,
        });
        break;
      default:
        if (isErrorEvent(event)) {
          this.snapshot = refreshSnapshot({
            ...this.snapshot,
            error: event.errorMessage,
          });
          this.emit();
        } else if (isAgentResponseEvent(event)) {
          this.removePendingRequest(event.requestId);
        } else if (isAgentRequestEvent(event)) {
          this.addCustomRequest(event);
        }
        break;
    }
    // Rows go in after the event was applied, so a row an extension writes lands after what the event added.
    this.applyExtensionRows(extensionWrites.rows, event);
    if (extensionWrites.changed && this.emitRevision === emitRevision) {
      this.emit();
    }
  }

  clearError(): void {
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      error: null,
    });
    this.emit();
  }

  reset(): void {
    this.uncommittedText.clear();
    this.claims.clear();
    this.extensionRows.clear();
    this.snapshot = createInitialSnapshot(this.extensionState());
    this.emit();
  }

  removeOptimisticUserMessage(clientInputId: string): boolean {
    const message = this.snapshot.transcriptMessages.find((candidate) =>
      candidate.placement === 'optimistic' && candidate.clientInputId === clientInputId);
    if (!message) return false;
    this.uncommittedText.delete(message.id);
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      transcriptMessages: this.snapshot.transcriptMessages.filter((candidate) => candidate.id !== message.id),
      timeline: this.snapshot.timeline.filter((item) => item.type !== 'message' || item.message.id !== message.id),
    });
    this.emit();
    return true;
  }

  private extensionState(): ThreadExtensionState {
    return Object.fromEntries(
      [...this.extensions.values()].map(extension => [
        extension.key,
        cloneExtensionValue(extension.initialState),
      ]),
    );
  }

  private applyExtensions(event: AgentEvent, context: ThreadExtensionEventContext): ExtensionWrites {
    let extensions = this.snapshot.extensions;
    let changed = false;
    const rows: ExtensionRowWrite[] = [];
    for (const extension of this.extensions.values()) {
      if (!extension.matches(event)) continue;
      const writes: ExtensionRowWrite[] = [];
      const claims: string[] = [];
      let active = true;
      const guard = () => {
        if (!active) throw new Error('Extension rows and claims can only be written while the extension reduces an event.');
      };
      const reduceContext: ThreadExtensionReduceContext = {
        ...context,
        items: {
          upsert: (id, payload) => {
            guard();
            requireRowId(id);
            writes.push({ kind: 'upsert', key: extension.key, id, payload });
          },
          remove: (id) => {
            guard();
            requireRowId(id);
            writes.push({ kind: 'remove', key: extension.key, id });
          },
        },
        claim: (callId) => {
          guard();
          if (!callId.trim()) throw new Error('A claim needs a tool call id.');
          claims.push(callId);
        },
      };
      let next: unknown;
      try {
        next = extension.reduce(extensions[extension.key], event, reduceContext);
      } finally {
        active = false;
      }
      extensions = { ...extensions, [extension.key]: next };
      changed = true;
      // A reducer that threw wrote nothing: the writes are applied only once it returned.
      for (const callId of claims) this.claim(extension.key, callId);
      rows.push(...writes);
    }
    if (changed) {
      this.snapshot = refreshSnapshot({ ...this.snapshot, extensions });
    }
    return { changed, rows };
  }

  private claim(key: string, callId: string): void {
    if (this.claims.has(callId)) return;
    this.claims.set(callId, key);
    const claimed = (tool: ToolCall): ToolCall => tool.claimedBy === undefined ? { ...tool, claimedBy: key } : tool;
    const workGroups = this.snapshot.workGroups.map((work) => ({
      ...work,
      parts: work.parts.map((part): ThreadWorkPart => part.type === 'tool' && part.tool.callId === callId
        ? { ...part, tool: claimed(part.tool) }
        : part),
    }));
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      workGroups,
      timeline: this.snapshot.timeline.map((item) => {
        if (item.type !== 'work') return item;
        const work = workGroups.find((candidate) => candidate.id === item.work.id);
        return work ? { ...item, work } : item;
      }),
      activeTools: this.snapshot.activeTools.map((tool) => tool.callId === callId ? claimed(tool) : tool),
    });
  }

  private applyExtensionRows(rows: readonly ExtensionRowWrite[], event: AgentEvent): void {
    if (rows.length === 0) return;
    for (const write of rows) {
      const itemId = extensionItemId(write.key, write.id);
      if (write.kind === 'remove') this.removeExtensionRow(itemId);
      else this.upsertExtensionRow(write.key, write.id, itemId, write.payload, event);
    }
    this.emit();
  }

  private upsertExtensionRow(key: string, rowId: string, itemId: string, payload: unknown, event: AgentEvent): void {
    const placed = this.extensionRows.get(itemId);
    if (placed?.where === 'work') {
      const work = this.snapshot.workGroups.find((candidate) => candidate.id === placed.workId);
      if (work?.parts.some((part) => part.id === itemId)) {
        this.replaceWorkGroup({
          ...work,
          parts: work.parts.map((part) => part.id === itemId && part.type === 'extension' ? { ...part, payload } : part),
        });
        return;
      }
    } else if (placed?.where === 'timeline') {
      const item = this.snapshot.timeline.find((candidate) => candidate.id === itemId);
      if (item?.type === 'extension') {
        this.snapshot = refreshSnapshot({
          ...this.snapshot,
          timeline: this.snapshot.timeline.map((candidate) => candidate.id === itemId ? { ...item, payload } : candidate),
        });
        return;
      }
    }

    const context = this.createContext(event);
    const work = findCurrentWorkGroup(this.snapshot, context.turnId);
    if (work && work.status === 'working') {
      const part: ThreadWorkExtensionPart = { type: 'extension', id: itemId, extensionKey: key, rowId, payload };
      this.replaceWorkGroup({ ...work, parts: [...work.parts.filter((candidate) => candidate.id !== itemId), part] });
      this.extensionRows.set(itemId, { where: 'work', workId: work.id });
      return;
    }
    const item: ThreadTimelineExtensionItem = {
      type: 'extension',
      id: itemId,
      extensionKey: key,
      rowId,
      payload,
      turnId: context.turnId,
      executionId: context.executionId,
    };
    this.snapshot = refreshSnapshot({ ...this.snapshot, timeline: upsertTimelineItem(this.snapshot.timeline, item) });
    this.extensionRows.set(itemId, { where: 'timeline' });
  }

  private removeExtensionRow(itemId: string): void {
    const placed = this.extensionRows.get(itemId);
    if (!placed) return;
    this.extensionRows.delete(itemId);
    if (placed.where === 'work') {
      const work = this.snapshot.workGroups.find((candidate) => candidate.id === placed.workId);
      if (work) this.replaceWorkGroup({ ...work, parts: work.parts.filter((part) => part.id !== itemId) });
      return;
    }
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      timeline: this.snapshot.timeline.filter((item) => item.id !== itemId),
    });
  }

  private replaceWorkGroup(work: ThreadWorkGroup): void {
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      workGroups: upsertWorkGroup(this.snapshot.workGroups, work),
      timeline: upsertTimelineItem(this.snapshot.timeline, createWorkTimelineItem(work)),
    });
  }

  private startWorkGroup(context: ProjectionContext, agentName?: string, startedAt?: string): void {
    const work = createWorkGroup(context, agentName, startedAt);
    const workGroups = upsertWorkGroup(this.snapshot.workGroups, work);
    const timeline = upsertTimelineItem(this.snapshot.timeline, createWorkTimelineItem(work));
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      workGroups,
      timeline,
      currentTurnId: context.turnId,
      currentExecutionId: context.executionId,
      error: null,
    });
    this.emit();
  }

  private finishWorkGroup(
    turnId: string | null,
    status: ThreadWorkGroup['status'],
    completedAt?: string,
    error?: string | null,
    usage?: ThreadContextUsage['usage'] | null,
  ): void {
    const work = findCurrentWorkGroup(this.snapshot, turnId);
    if (!work) return;

    const finalMessage = findFinalAssistantDraft(work);
    // A run that ends without finishing (stopped, or failed) leaves its unfinished calls and reply settled, not running.
    const unfinished = status === 'worked' ? [] : work.parts.flatMap((part) =>
      part.type === 'tool' && (part.tool.status === 'pending' || part.tool.status === 'executing') ? [part.tool.callId] : []);
    const settledAt = completedAt ? new Date(completedAt) : new Date();
    const parts = status === 'worked' ? work.parts : work.parts.map((part): ThreadWorkPart => {
      if (part.type === 'tool' && unfinished.includes(part.tool.callId)) {
        return { ...part, tool: { ...part.tool, status: 'cancelled', endTime: part.tool.endTime ?? settledAt } };
      }
      if (part.type === 'assistant-draft' && part.message.streaming) {
        return { ...part, message: { ...part.message, streaming: false, thinking: false } };
      }
      if (part.type === 'reasoning' && part.status === 'streaming') return { ...part, status: 'complete' };
      return part;
    });
    const updatedWork: ThreadWorkGroup = {
      ...work,
      parts,
      status,
      openByDefault: false,
      completedAt: completedAt ?? new Date().toISOString(),
      error,
      finalMessageId: finalMessage?.id ?? work.finalMessageId,
      usage: usage ?? work.usage,
    };

    let transcriptMessages = this.snapshot.transcriptMessages;
    let timeline = upsertTimelineItem(this.snapshot.timeline, createWorkTimelineItem(updatedWork));

    if (finalMessage && status === 'worked') {
      const promoted = {
        ...finalMessage,
        streaming: false,
        thinking: false,
        placement: 'final' as const,
      };
      transcriptMessages = upsertTranscriptMessage(transcriptMessages, promoted);
      timeline = upsertTimelineItem(timeline, createMessageTimelineItem(promoted));
    }

    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      workGroups: upsertWorkGroup(this.snapshot.workGroups, updatedWork),
      activeTools: unfinished.length === 0
        ? this.snapshot.activeTools
        : this.snapshot.activeTools.filter((tool) => !unfinished.includes(tool.callId)),
      transcriptMessages,
      timeline,
      contextUsage: usage
        ? {
            usage,
            turnId: work.turnId,
            executionId: work.executionId,
            updatedAt: completedAt,
          }
        : this.snapshot.contextUsage,
    });
  }

  private recordAgentTurnUsage(
    usage?: ThreadContextUsage['usage'] | null,
    updatedAt?: string,
  ): void {
    if (!usage) return;

    const work = findCurrentWorkGroup(this.snapshot, this.snapshot.currentTurnId);
    if (!work) return;

    const accumulated = addUsageDetails(work.usage, usage);
    const updatedWork: ThreadWorkGroup = {
      ...work,
      usage: accumulated,
    };

    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      workGroups: upsertWorkGroup(this.snapshot.workGroups, updatedWork),
      timeline: upsertTimelineItem(this.snapshot.timeline, createWorkTimelineItem(updatedWork)),
      contextUsage: {
        usage: accumulated,
        turnId: work.turnId,
        executionId: work.executionId,
        updatedAt,
      },
    });
    this.emit();
  }

  private onTextMessageStart(event: AgentEvent, messageId: string, role: string): void {
    const context = this.createContext(event);
    const policy = readMessagePolicy(event);
    if (policy.visibility === 'Hidden' || !policy.visibility) return;

    if (messageExists(this.snapshot, messageId)) {
      // Started again (read again from its start after a reconnect): its text comes again, and its tool calls stay.
      this.uncommittedText.delete(messageId);
      this.snapshot = refreshSnapshot({
        ...updateMessageEverywhere(this.snapshot, messageId, (message) => ({
          ...message,
          content: '',
          contents: [],
          reasoning: undefined,
          streaming: true,
          thinking: false,
        })),
        error: null,
      });
      this.emit();
      return;
    }

    const clientInputId = readStringProperty(event, 'clientInputId') ?? null;
    const placement = readBooleanProperty(event, 'optimistic')
      ? 'optimistic'
      : resolveMessagePlacement(context, policy);
    const message = {
      ...createMessage(messageId, role, context, placement, clientInputId, readEventTimestamp(event), policy),
      additionalProperties: readRecordProperty(event, 'additionalProperties') ?? undefined,
      authorName: readStringProperty(event, 'authorName') ?? undefined,
    };
    const streamingMessage = {
      ...message,
      streaming: true,
      thinking: false,
    };

    if (placement === 'transcript' || placement === 'optimistic') {
      const { transcriptMessages, timeline } = upsertTranscriptMessageAndTimeline(
        this.snapshot.transcriptMessages,
        this.snapshot.timeline,
        streamingMessage,
      );
      this.snapshot = refreshSnapshot({
        ...this.snapshot,
        transcriptMessages,
        timeline,
        error: null,
      });
    } else {
      this.putWorkPart(context, {
        type: 'assistant-draft',
        id: `draft:${messageId}`,
        message: streamingMessage,
      });
      this.snapshot = refreshSnapshot({ ...this.snapshot, error: null });
    }
    this.emit();
  }

  private startMessageFromEvent(event: AgentEvent, messageId: string, role: string, authorName?: string): void {
    if (messageExists(this.snapshot, messageId)) return;

    const context = this.createContext(event);
    const policy = readMessagePolicy(event);
    if (policy.visibility === 'Hidden' || !policy.visibility) return;

    const clientInputId = readStringProperty(event, 'clientInputId') ?? null;
    const placement = readBooleanProperty(event, 'optimistic')
      ? 'optimistic'
      : resolveMessagePlacement(context, policy);
    const message = {
      ...createMessage(messageId, role, context, placement, clientInputId, readEventTimestamp(event), policy),
      additionalProperties: readRecordProperty(event, 'additionalProperties') ?? undefined,
      authorName,
    };

    if (placement === 'transcript' || placement === 'optimistic') {
      const { transcriptMessages, timeline } = upsertTranscriptMessageAndTimeline(
        this.snapshot.transcriptMessages,
        this.snapshot.timeline,
        message,
      );
      this.snapshot = refreshSnapshot({
        ...this.snapshot,
        transcriptMessages,
        timeline,
        error: null,
      });
    } else {
      this.putWorkPart(context, {
        type: 'assistant-draft',
        id: `draft:${messageId}`,
        message,
      });
      this.snapshot = refreshSnapshot({ ...this.snapshot, error: null });
    }
    this.emit();
  }

  private onUserMessage(event: AgentEvent, messageId: string, text: string): void {
    const optimistic = this.snapshot.transcriptMessages.find(message =>
      message.placement === 'optimistic'
      && message.role === 'user'
      && message.content === text);
    const durableEvent = {
      ...event,
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      persistence: 'ThreadHistory',
      clientInputId: optimistic?.clientInputId ?? null,
    };
    this.startMessageFromEvent(durableEvent, messageId, 'user');
    this.appendMessageText(messageId, text);
    this.onTextMessageEnd(messageId);
  }

  private onContentAdded(event: AgentEvent, messageId: string, content: unknown): void {
    if (!messageExists(this.snapshot, messageId)) {
      this.startMessageFromEvent(
        event,
        messageId,
        readStringProperty(event, 'role') ?? 'assistant',
        readStringProperty(event, 'authorName') ?? undefined);
    }

    const contentType = readContentType(content);
    if (contentType === 'text') {
      const text = readStringProperty(content, 'text');
      if (text) this.appendMessageText(messageId, text);
      return;
    }

    if (contentType === 'reasoning') {
      const text = readStringProperty(content, 'text');
      if (text) this.appendMessageReasoning(messageId, text);
      return;
    }

    if (isAIContent(content)) {
      this.appendMessageContent(messageId, content);
    }
  }

  private appendMessageText(messageId: string, text: string): void {
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
      ...message,
      content: appendUniqueText(message.content, text),
      contents: [...message.contents, { $type: 'text', text }],
    })));
    this.emit();
  }

  private onThreadMessageReplaced(
    messageId: string,
    replacement: { messageId: string; role: string; contents: AIContent[]; authorName?: string | null; createdAt?: string | null; additionalProperties?: Record<string, unknown> | null },
  ): void {
    if (!replacement || replacement.messageId !== messageId || !messageExists(this.snapshot, messageId)) return;
    const content = replacement.contents
      .filter((item) => item.$type === 'text')
      .map((item) => readStringProperty(item, 'text') ?? '')
      .join('');
    const reasoning = replacement.contents
      .filter((item) => item.$type === 'reasoning')
      .map((item) => readStringProperty(item, 'text') ?? '')
      .join('');
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
      ...message,
      role: replacement.role as MessageRole,
      content,
      reasoning: reasoning || undefined,
      contents: [...replacement.contents],
      additionalProperties: replacement.additionalProperties ?? undefined,
      authorName: replacement.authorName ?? undefined,
      timestamp: replacement.createdAt ? new Date(replacement.createdAt) : message.timestamp,
      streaming: false,
      thinking: false,
    })));
    this.emit();
  }

  private appendMessageContent(messageId: string, content: AIContent): void {
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
      ...message,
      contents: [...message.contents, content],
    })));
    this.emit();
  }

  private appendMessageReasoning(messageId: string, text: string): void {
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
      ...message,
      reasoning: appendUniqueText(message.reasoning ?? '', text),
      thinking: false,
    })));
    this.emit();
  }

  private onTextDelta(messageId: string, text: string, committed: boolean): void {
    if (committed && text && this.uncommittedText.delete(messageId)) {
      // The stored text after live text read before a reconnect: it is the message whole, so it replaces what was shown.
      this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
        ...message,
        content: text,
        contents: [...message.contents.filter((content) => content.$type !== 'text'), { $type: 'text', text }],
      })));
      this.emit();
      return;
    }
    if (!committed && text) this.uncommittedText.add(messageId);
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
      ...message,
      content: message.content + text,
      contents: [...message.contents, { $type: 'text', text }],
    })));
    this.emit();
  }

  private onTextMessageEnd(messageId: string): void {
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, messageId, (message) => ({
      ...message,
      streaming: false,
    })));
    this.emit();
  }

  private onReasoningMessageStart(event: AgentEvent, messageId: string): void {
    const context = this.createContext(event);
    this.putWorkPart(context, {
      type: 'reasoning',
      id: `reasoning:${messageId}`,
      messageId,
      text: '',
      status: 'streaming',
      messageTurnId: context.turnId ?? undefined,
      sequenceNumber: context.sequenceNumber,
    });
    this.snapshot = refreshSnapshot({ ...this.snapshot, error: null });
    this.emit();
  }

  private onReasoningDelta(event: AgentEvent, messageId: string, text: string): void {
    const context = this.createContext(event);
    this.putWorkPart(context, {
      type: 'reasoning',
      id: `reasoning:${messageId}`,
      messageId,
      text,
      status: 'streaming',
      messageTurnId: context.turnId ?? undefined,
      sequenceNumber: context.sequenceNumber,
    }, appendReasoningPart);
    this.emit();
  }

  private onReasoningMessageEnd(messageId: string): void {
    this.snapshot = refreshSnapshot(updateWorkPart(this.snapshot, `reasoning:${messageId}`, (part) =>
      part.type === 'reasoning' ? { ...part, status: 'complete' } : part));
    this.emit();
  }

  private onToolCallStart(event: AgentEvent, input: {
    callId: string;
    name: string;
    messageId: string;
    toolharnessName?: string;
    callType?: ToolCall['callType'];
  }): void {
    const context = this.createContext(event);
    const toolCall: ToolCall = {
      callId: input.callId,
      name: input.name,
      messageId: input.messageId,
      status: 'pending',
      startTime: readEventTimestamp(event),
      toolharnessName: input.toolharnessName,
      callType: input.callType,
      turnId: context.turnId,
      executionId: context.executionId,
      sequenceNumber: context.sequenceNumber,
      groupKey: input.toolharnessName ?? input.callType ?? input.name,
      claimedBy: this.claims.get(input.callId),
    };

    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      activeTools: [
        ...this.snapshot.activeTools.filter((tool) => tool.callId !== input.callId),
        toolCall,
      ],
    });
    this.putWorkPart(context, {
      type: 'tool',
      id: `tool:${input.callId}`,
      tool: toolCall,
    });
    this.snapshot = refreshSnapshot(updateMessageEverywhere(this.snapshot, input.messageId, (message) => ({
      ...message,
      toolCalls: [
        ...message.toolCalls.filter((tool) => tool.callId !== input.callId),
        toolCall,
      ],
    })));
    this.emit();
  }

  private onToolCallArgs(callId: string, argsJson: string): void {
    let args: unknown;
    let status: ToolCall['status'] = 'executing';
    let error: string | undefined;

    try {
      args = JSON.parse(argsJson);
    } catch {
      status = 'error';
      error = 'Invalid arguments';
    }

    this.replaceToolCall(callId, (tool) => ({
      ...tool,
      args,
      status,
      error,
    }));
  }

  private onToolCallResult(event: Extract<KnownAgentEvent, { type: typeof EventTypes.TOOL_CALL_RESULT }>): void {
    const resultText = formatToolResultPayload(event.result);
    // The disposition says how the call ended; the result text is only what the model was given.
    const failed = isFailedToolDisposition(event.disposition);
    this.replaceToolCall(event.callId, (tool) => ({
      ...tool,
      name: event.name ?? tool.name,
      result: event.result,
      resultText,
      status: failed ? 'error' : 'complete',
      error: failed ? resultText || 'The tool failed.' : tool.error,
      endTime: readEventTimestamp(event),
      toolharnessName: event.toolHarnessName ?? tool.toolharnessName,
      callType: event.callType ?? tool.callType,
    }));
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      activeTools: this.snapshot.activeTools.filter((tool) => tool.callId !== event.callId),
    });
    this.emit();
  }

  private onToolCallEnd(event: Extract<KnownAgentEvent, { type: typeof EventTypes.TOOL_CALL_END }>): void {
    this.replaceToolCall(event.callId, (tool) => ({
      ...tool,
      status: tool.status === 'complete' || tool.status === 'error' ? tool.status : 'complete',
      endTime: tool.endTime ?? readEventTimestamp(event),
    }));
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      activeTools: this.snapshot.activeTools.filter((tool) => tool.callId !== event.callId),
    });
    this.emit();
  }

  private replaceToolCall(callId: string, updater: (tool: ToolCall) => ToolCall): void {
    const activeTools = this.snapshot.activeTools.map((tool) =>
      tool.callId === callId ? updater(tool) : tool);

    const withMessages = updateAllMessages(this.snapshot, (message) => ({
      ...message,
      toolCalls: message.toolCalls.map((tool) =>
        tool.callId === callId ? updater(tool) : tool),
    }));

    const workGroups = withMessages.workGroups.map((work) => ({
      ...work,
      parts: work.parts.map((part) =>
        part.type === 'tool' && part.tool.callId === callId
          ? { ...part, tool: updater(part.tool) }
          : part),
    }));

    this.snapshot = refreshSnapshot({
      ...withMessages,
      activeTools,
      workGroups,
      timeline: syncWorkTimeline(withMessages.timeline, workGroups),
    });
    this.emit();
  }

  private addPermission(request: PermissionRequest, event?: AgentEvent): void {
    const base = this.createRequestBase({
      id: request.requestId,
      sourceName: request.sourceName,
      requestEventType: event?.type ?? EventTypes.PERMISSION_REQUEST,
    });
    this.addRuntimeRequest({
      ...base,
      kind: 'permission',
      request,
      event,
    }, event);
  }

  private addQuestion(request: QuestionRequest, event?: AgentEvent): void {
    const base = this.createRequestBase({
      id: request.requestId,
      sourceName: request.sourceName,
      requestEventType: event?.type ?? EventTypes.USER_QUESTION_REQUEST,
    });
    this.addRuntimeRequest({
      ...base,
      kind: 'question',
      request,
      event,
    }, event);
  }

  private removeQuestion(requestId: string): void {
    this.removePendingRequest(requestId);
  }

  private addClientToolRequest(request: ClientToolRequest, event?: AgentEvent): void {
    const base = this.createRequestBase({
      id: request.requestId,
      sourceName: request.sourceName ?? 'HPD.Agent.ClientTools',
      requestEventType: event?.type ?? EventTypes.CLIENT_TOOL_INVOKE_REQUEST,
      responsePolicy: request.responsePolicy,
      target: request.target,
      visibility: request.visibility,
    });
    this.addRuntimeRequest({
      ...base,
      kind: 'client-tool',
      request,
      event,
    }, event);
  }

  private removeClientToolRequest(requestId: string): void {
    this.removePendingRequest(requestId);
  }

  private addRuntimeRequest(request: RuntimeRequest, event?: ProjectionEventContext): void {
    const context = this.createContext(event);
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      pendingRuntimeRequests: upsertRuntimeRequest(this.snapshot.pendingRuntimeRequests, request),
      timeline: upsertTimelineItem(this.snapshot.timeline, {
        type: 'runtime-request',
        id: `request:${request.id}`,
        request,
        turnId: context.turnId,
        executionId: context.executionId,
      }),
    });
    this.emit();
  }

  private removePendingRequest(requestId: string): void {
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      pendingRuntimeRequests: this.snapshot.pendingRuntimeRequests.filter((item) => item.id !== requestId),
      timeline: this.snapshot.timeline.filter((item) =>
        item.type !== 'runtime-request' || item.request.id !== requestId),
    });
    this.emit();
  }

  private addCustomRequest(event: AgentRequestEvent): void {
    const base = this.createRequestBase({
      id: event.requestId,
      sourceName: event.sourceName,
      requestEventType: event.type,
      responsePolicy: event.responsePolicy,
      target: event.target,
      visibility: event.visibility,
    });

    this.addRuntimeRequest({
      ...base,
      kind: 'custom',
      event,
    }, event);
  }

  private createRequestBase(input: {
    id: string;
    sourceName: string;
    requestEventType: string;
    expectedResponseEventType?: string;
    responsePolicy?: RuntimeRequestBase['responsePolicy'];
    target?: RuntimeRequestBase['target'];
    visibility?: RuntimeRequestBase['visibility'];
    startedAt?: string;
  }): RuntimeRequestBase {
    const existing = this.snapshot.pendingRuntimeRequests.find((item) => item.id === input.id);
    return {
      id: input.id,
      kind: existing?.kind ?? 'custom',
      sourceName: input.sourceName,
      requestEventType: input.requestEventType,
      expectedResponseEventType: input.expectedResponseEventType ?? existing?.expectedResponseEventType,
      responsePolicy: input.responsePolicy ?? existing?.responsePolicy,
      target: input.target ?? existing?.target,
      visibility: input.visibility ?? existing?.visibility,
      startedAt: input.startedAt ?? existing?.startedAt,
    };
  }

  private createContext(event?: ProjectionEventContext): ProjectionContext {
    return {
      turnId: event?.messageTurnId ?? this.snapshot.currentTurnId ?? null,
      executionId: event?.threadExecutionId ??
        this.snapshot.currentExecutionId ??
        this.snapshot.threadExecution?.threadExecutionId ??
        null,
      sequenceNumber: event?.sequenceNumber,
      timestamp: event?.timestamp ?? undefined,
    };
  }

  private putWorkPart(
    context: ProjectionContext,
    part: ThreadWorkPart,
    merge: (existing: ThreadWorkPart, next: ThreadWorkPart) => ThreadWorkPart = (_existing, next) => next,
  ): void {
    const work = findCurrentWorkGroup(this.snapshot, context.turnId) ??
      createWorkGroup(context, undefined, context.timestamp ?? missingEventTimestamp.toISOString());
    const parts = upsertWorkPart(work.parts, part, merge);
    const updatedWork: ThreadWorkGroup = {
      ...work,
      parts,
      status: work.status === 'worked' ? 'working' : work.status,
      openByDefault: work.status === 'working' ? work.openByDefault : true,
    };
    const workGroups = upsertWorkGroup(this.snapshot.workGroups, updatedWork);
    this.snapshot = refreshSnapshot({
      ...this.snapshot,
      workGroups,
      timeline: upsertTimelineItem(this.snapshot.timeline, createWorkTimelineItem(updatedWork)),
      currentTurnId: context.turnId ?? this.snapshot.currentTurnId,
      currentExecutionId: context.executionId ?? this.snapshot.currentExecutionId,
    });
  }

  private updateSubAgentInvocation(invocation: SubAgentInvocation): void {
    const existingIndex = this.snapshot.subAgentInvocations.findIndex(
      (candidate) => candidate.invocationId === invocation.invocationId,
    );
    const subAgentInvocations = [...this.snapshot.subAgentInvocations];
    if (existingIndex >= 0) {
      subAgentInvocations[existingIndex] = { ...subAgentInvocations[existingIndex], ...invocation };
    } else {
      subAgentInvocations.push(invocation);
    }
    this.snapshot = refreshSnapshot({ ...this.snapshot, subAgentInvocations });
    this.emit();
  }

  private completeSubAgentInvocation(
    invocationId: string,
    completion: Pick<SubAgentInvocation, 'status' | 'completedAt' | 'summary' | 'errorType' | 'errorMessage'>,
  ): void {
    const existing = this.snapshot.subAgentInvocations.find(
      (candidate) => candidate.invocationId === invocationId,
    );
    this.updateSubAgentInvocation({
      ...(existing ?? { invocationId }),
      ...completion,
    });
  }

  private emit(): void {
    if (this.muted) return;
    this.emitRevision += 1;
    const snapshot = this.getSnapshot();
    for (const listener of this.listeners) {
      listener(snapshot);
    }
  }
}

function createInitialSnapshot(
  extensions: ThreadExtensionState = {},
): ThreadProjectionSnapshot {
  return refreshSnapshot({
    thread: null,
    timeline: [],
    workGroups: [],
    transcriptMessages: [],
    activeTools: [],
    pendingRuntimeRequests: [],
    extensions: cloneExtensionState(extensions),
    contextUsage: null,
    threadExecution: null,
    subAgentInvocations: [],
    activity: createActivity({
      workGroups: [],
      activeTools: [],
      pendingRuntimeRequests: [],
      threadExecution: null,
      error: null,
    }),
    currentTurnId: null,
    currentExecutionId: null,
    error: null,
    canSend: true,
  });
}

function refreshSnapshot(snapshot: ThreadProjectionSnapshot): ThreadProjectionSnapshot {
  const activity = createActivity(snapshot);
  return {
    ...snapshot,
    activity,
    // A message can be sent while the agent runs (it joins the running turn), but not while a
    // request waits for an answer or the thread is in error.
    canSend: activity.status !== 'requesting' && snapshot.error === null,
  };
}

function createActivity(snapshot: Pick<
  ThreadProjectionSnapshot,
  'workGroups' | 'activeTools' | 'pendingRuntimeRequests' | 'threadExecution' | 'error'
>): ThreadActivity {
  const working = snapshot.workGroups.some((work) => work.status === 'working') ||
    snapshot.threadExecution?.status === 'active' ||
    snapshot.activeTools.length > 0;
  const reasoning = snapshot.workGroups.some((work) =>
    work.parts.some((part) => part.type === 'reasoning' && part.status === 'streaming'));
  const failed = snapshot.error !== null || snapshot.threadExecution?.status === 'failed';
  const cancelled = snapshot.threadExecution?.status === 'cancelled';

  return {
    status: failed
      ? 'failed'
      : cancelled
        ? 'cancelled'
        : snapshot.pendingRuntimeRequests.length > 0
          ? 'requesting'
          : working
            ? 'working'
            : 'idle',
    streaming: working,
    reasoning,
    activeToolCount: snapshot.activeTools.length,
    pendingRequestCount: snapshot.pendingRuntimeRequests.length,
  };
}

function cloneSnapshot(snapshot: ThreadProjectionSnapshot): ThreadProjectionSnapshot {
  const cloned = {
    ...snapshot,
    timeline: snapshot.timeline.map(cloneTimelineItem),
    workGroups: snapshot.workGroups.map(cloneWorkGroup),
    transcriptMessages: snapshot.transcriptMessages.map(cloneMessage),
    activeTools: snapshot.activeTools.map(cloneToolCall),
    pendingRuntimeRequests: snapshot.pendingRuntimeRequests.map(cloneRuntimeRequest),
    extensions: cloneExtensionState(snapshot.extensions),
    subAgentInvocations: snapshot.subAgentInvocations.map((invocation) => ({ ...invocation })),
    contextUsage: cloneContextUsage(snapshot.contextUsage),
    activity: { ...snapshot.activity },
  };
  return refreshSnapshot(cloned);
}

interface ExtensionRowWrite {
  kind: 'upsert' | 'remove';
  key: string;
  id: string;
  payload?: unknown;
}

interface ExtensionWrites {
  changed: boolean;
  rows: ExtensionRowWrite[];
}

type ExtensionRowPlacement = { where: 'work'; workId: string } | { where: 'timeline' };

/** `extension:{key length}:{key}:{id}`, so no two extensions' ids meet. */
function extensionItemId(key: string, id: string): string {
  return `extension:${key.length}:${key}:${id}`;
}

function requireRowId(id: string): void {
  if (!id.trim()) throw new Error('An extension row needs a non-empty id.');
}

function cloneExtensionState(
  extensions: ThreadExtensionState,
): ThreadExtensionState {
  return Object.fromEntries(
    Object.entries(extensions).map(([key, value]) => [key, cloneExtensionValue(value)]),
  );
}

function cloneExtensionValue<T>(value: T): T {
  if (value === undefined) return value;
  if (typeof structuredClone === 'function') return structuredClone(value);
  return JSON.parse(JSON.stringify(value)) as T;
}

function cloneTimelineItem(item: ThreadTimelineItem): ThreadTimelineItem {
  if (item.type === 'message') {
    return { ...item, message: cloneMessage(item.message) };
  }
  if (item.type === 'work') {
    return { ...item, work: cloneWorkGroup(item.work) };
  }
  if (item.type === 'runtime-request') {
    return { ...item, request: cloneRuntimeRequest(item.request) };
  }
  if (item.type === 'extension') {
    return { ...item, payload: cloneExtensionValue(item.payload) };
  }
  return { ...item };
}

function cloneWorkGroup(work: ThreadWorkGroup): ThreadWorkGroup {
  return {
    ...work,
    usage: work.usage ? cloneUsageDetails(work.usage) : work.usage,
    parts: work.parts.map(cloneWorkPart),
  };
}

function cloneContextUsage(contextUsage: ThreadContextUsage | null): ThreadContextUsage | null {
  if (!contextUsage) return null;
  return {
    ...contextUsage,
    usage: cloneUsageDetails(contextUsage.usage),
  };
}

function cloneUsageDetails<T extends ThreadContextUsage['usage']>(usage: T): T {
  return {
    ...usage,
    additionalCounts: usage.additionalCounts
      ? { ...usage.additionalCounts }
      : usage.additionalCounts,
  };
}

function addUsageDetails(
  current: ThreadContextUsage['usage'] | null | undefined,
  next: ThreadContextUsage['usage'],
): ThreadContextUsage['usage'] {
  const add = (left: number | null | undefined, right: number | null | undefined) =>
    left === null || left === undefined
      ? right
      : right === null || right === undefined
        ? left
        : left + right;

  const additionalCounts = { ...(current?.additionalCounts ?? {}) };
  for (const [key, value] of Object.entries(next.additionalCounts ?? {})) {
    additionalCounts[key] = (additionalCounts[key] ?? 0) + value;
  }

  return {
    inputTokenCount: add(current?.inputTokenCount, next.inputTokenCount),
    outputTokenCount: add(current?.outputTokenCount, next.outputTokenCount),
    totalTokenCount: add(current?.totalTokenCount, next.totalTokenCount),
    cachedInputTokenCount: add(current?.cachedInputTokenCount, next.cachedInputTokenCount),
    reasoningTokenCount: add(current?.reasoningTokenCount, next.reasoningTokenCount),

    additionalCounts: Object.keys(additionalCounts).length > 0 ? additionalCounts : undefined,
  };
}

function aggregateMessageTurnUsage(
  summary?: MessageTurnUsageSummary | null,
): ThreadContextUsage['usage'] | undefined {
  return (summary?.operations ?? [])
    .map(operation => operation.usage)
    .filter((usage): usage is NonNullable<typeof usage> => usage != null)
    .reduce<ThreadContextUsage['usage'] | undefined>(
      (current, usage) => addUsageDetails(current, usage),
      undefined,
    );
}

function cloneWorkPart(part: ThreadWorkPart): ThreadWorkPart {
  if (part.type === 'assistant-draft') {
    return { ...part, message: cloneMessage(part.message) };
  }
  if (part.type === 'tool') {
    return { ...part, tool: cloneToolCall(part.tool) };
  }
  if (part.type === 'tool-group') {
    return {
      ...part,
      group: {
        ...part.group,
        tools: part.group.tools.map(cloneToolCall),
      },
    };
  }
  if (part.type === 'extension') {
    return { ...part, payload: cloneExtensionValue(part.payload) };
  }
  return { ...part };
}

function cloneMessage(message: Message): Message {
  return {
    ...message,
    additionalProperties: message.additionalProperties
      ? { ...message.additionalProperties }
      : undefined,
    contents: message.contents.map(cloneAIContent),
    toolCalls: message.toolCalls.map(cloneToolCall),
  };
}

function cloneToolCall(tool: ToolCall): ToolCall {
  return { ...tool };
}

function cloneAIContent(content: AIContent): AIContent {
  if (typeof structuredClone === 'function') {
    return structuredClone(content);
  }
  return JSON.parse(JSON.stringify(content)) as AIContent;
}

function createWorkGroup(context: ProjectionContext, agentName?: string, startedAt?: string): ThreadWorkGroup {
  const id = workGroupId(context.turnId, context.executionId);
  return {
    id,
    turnId: context.turnId,
    executionId: context.executionId,
    status: 'working',
    label: agentName ?? 'Work',
    openByDefault: true,
    parts: [],
    startedAt,
    completedAt: null,
  };
}

function workGroupId(turnId: string | null, executionId: string | null): string {
  if (turnId) return `turn:${turnId}`;
  if (executionId) return `execution:${executionId}`;
  return 'work:current';
}

function findCurrentWorkGroup(snapshot: ThreadProjectionSnapshot, turnId: string | null): ThreadWorkGroup | null {
  if (turnId) {
    return snapshot.workGroups.find((work) => work.turnId === turnId) ?? null;
  }
  return snapshot.workGroups.find((work) => work.status === 'working') ?? null;
}

function findFinalAssistantDraft(work: ThreadWorkGroup): Message | null {
  for (let index = work.parts.length - 1; index >= 0; index -= 1) {
    const part = work.parts[index];
    if (part.type === 'assistant-draft' && part.message.role === 'assistant') {
      return part.message;
    }
  }
  return null;
}

function resolveMessagePlacement(context: ProjectionContext, policy: MessagePolicy): MessagePlacement {
  if (policy.source === 'AssistantOutput' && context.turnId) return 'work';
  return 'transcript';
}

function upsertWorkGroup(workGroups: ThreadWorkGroup[], work: ThreadWorkGroup): ThreadWorkGroup[] {
  if (workGroups.some((item) => item.id === work.id)) {
    return workGroups.map((item) => item.id === work.id ? work : item);
  }
  return [...workGroups, work];
}

function upsertWorkPart(
  parts: ThreadWorkPart[],
  part: ThreadWorkPart,
  merge: (existing: ThreadWorkPart, next: ThreadWorkPart) => ThreadWorkPart,
): ThreadWorkPart[] {
  const existing = parts.find((item) => item.id === part.id);
  if (existing) {
    return parts.map((item) => item.id === part.id ? merge(item, part) : item);
  }
  return [...parts, part];
}

function appendReasoningPart(existing: ThreadWorkPart, next: ThreadWorkPart): ThreadWorkPart {
  if (existing.type !== 'reasoning' || next.type !== 'reasoning') return next;
  return {
    ...existing,
    text: existing.text + next.text,
    messageTurnId: next.messageTurnId ?? existing.messageTurnId,
    sequenceNumber: next.sequenceNumber ?? existing.sequenceNumber,
    status: next.status,
  };
}

function upsertTimelineItem(items: ThreadTimelineItem[], item: ThreadTimelineItem): ThreadTimelineItem[] {
  if (items.some((candidate) => candidate.id === item.id)) {
    return items.map((candidate) => candidate.id === item.id ? item : candidate);
  }
  // The journal starts a turn before recording the user message it answers, so a user message
  // that arrives while its turn has no work yet goes ahead of that work. Input sent after the
  // turn has worked, such as steering, stays after it.
  if (item.type === 'message' && item.message.role === 'user' && item.turnId) {
    const work = items.findIndex((candidate) =>
      candidate.type === 'work' && candidate.turnId === item.turnId && candidate.work.parts.length === 0);
    if (work >= 0) return [...items.slice(0, work), item, ...items.slice(work)];
  }
  return [...items, item];
}

function createWorkTimelineItem(work: ThreadWorkGroup): ThreadTimelineItem {
  return {
    type: 'work',
    id: `timeline:${work.id}`,
    work,
    turnId: work.turnId,
    executionId: work.executionId,
  };
}

function createMessageTimelineItem(message: Message): ThreadTimelineItem {
  return {
    type: 'message',
    id: `message:${message.id}`,
    message,
    turnId: message.turnId,
    executionId: message.executionId,
    sequenceNumber: message.sequenceNumber,
  };
}

function syncWorkTimeline(timeline: ThreadTimelineItem[], workGroups: ThreadWorkGroup[]): ThreadTimelineItem[] {
  return timeline.map((item) => {
    if (item.type !== 'work') return item;
    const work = workGroups.find((candidate) => `timeline:${candidate.id}` === item.id);
    return work ? createWorkTimelineItem(work) : item;
  });
}

function createMessage(
  messageId: string,
  role: string,
  context: ProjectionContext,
  placement: MessagePlacement,
  clientInputId: string | null = null,
  timestamp = new Date(),
  policy: MessagePolicy = {},
): Message {
  return {
    id: messageId,
    role: role as MessageRole,
    content: '',
    contents: [],
    streaming: false,
    thinking: false,
    timestamp,
    toolCalls: [],
    turnId: context.turnId,
    executionId: context.executionId,
    sequenceNumber: context.sequenceNumber,
    placement,
    clientInputId,
    source: policy.source,
    visibility: policy.visibility,
    persistence: policy.persistence,
  };
}

function readMessagePolicy(event: AgentEvent): MessagePolicy {
  const additionalProperties = readRecordProperty(event, 'additionalProperties');
  const source = toAgentMessageSource(
    readPolicyField(event, 'source', ['Unspecified', 'UserInput', 'AssistantOutput', 'SystemInstruction', 'RuntimeContext', 'BackgroundNotification', 'ToolResult', 'PermissionResponse', 'Steering', 'Internal']) ??
    readStringFromRecord(additionalProperties, 'hpd.message.source'),
  );
  const visibility = toAgentMessageVisibility(
    readPolicyField(event, 'visibility', ['Transcript', 'Hidden', 'Diagnostic']) ??
    readStringFromRecord(additionalProperties, 'hpd.message.visibility'),
  );
  const persistence = toAgentMessagePersistence(
    readPolicyField(event, 'persistence', ['ThreadHistory', 'ModelContextOnly', 'None']) ??
    readStringFromRecord(additionalProperties, 'hpd.message.persistence'),
  );

  return { source, visibility, persistence };
}

function readStringFromRecord(record: Record<string, unknown> | undefined, key: string): string | undefined {
  const value = record?.[key];
  return typeof value === 'string' ? value : undefined;
}

function toAgentMessageSource(value: string | undefined): AgentMessageSource | undefined {
  return value === 'Unspecified' ||
    value === 'UserInput' ||
    value === 'AssistantOutput' ||
    value === 'SystemInstruction' ||
    value === 'RuntimeContext' ||
    value === 'BackgroundNotification' ||
    value === 'ToolResult' ||
    value === 'PermissionResponse' ||
    value === 'Steering' ||
    value === 'Internal'
    ? value
    : undefined;
}

function toAgentMessageVisibility(value: string | undefined): AgentMessageVisibility | undefined {
  return value === 'Transcript' ||
    value === 'Hidden' ||
    value === 'Diagnostic'
    ? value
    : undefined;
}

function toAgentMessagePersistence(value: string | undefined): AgentMessagePersistence | undefined {
  return value === 'ThreadHistory' ||
    value === 'ModelContextOnly' ||
    value === 'None'
    ? value
    : undefined;
}

function readEventTimestamp(event: AgentEvent): Date {
  return event.timestamp ? new Date(event.timestamp) : new Date(missingEventTimestamp);
}

function upsertTranscriptMessage(messages: Message[], message: Message): Message[] {
  if (messages.some((item) => item.id === message.id)) {
    return messages.map((item) => item.id === message.id ? message : item);
  }
  return [...messages, message];
}

function upsertTranscriptMessageAndTimeline(
  messages: Message[],
  timeline: ThreadTimelineItem[],
  message: Message,
): { transcriptMessages: Message[]; timeline: ThreadTimelineItem[] } {
  const optimistic = message.clientInputId
    ? messages.find((item) =>
        item.clientInputId === message.clientInputId &&
        item.placement === 'optimistic' &&
        item.id !== message.id)
    : undefined;

  if (optimistic) {
    const reconciled: Message = {
      ...message,
      placement: message.placement === 'optimistic' ? 'optimistic' : 'transcript',
    };
    return {
      transcriptMessages: messages.map((item) => item.id === optimistic.id ? reconciled : item),
      timeline: timeline.map((item) =>
        item.type === 'message' && item.message.id === optimistic.id
          ? createMessageTimelineItem(reconciled)
          : item),
    };
  }

  return {
    transcriptMessages: upsertTranscriptMessage(messages, message),
    timeline: upsertTimelineItem(timeline, createMessageTimelineItem(message)),
  };
}

function updateMessageEverywhere(
  snapshot: ThreadProjectionSnapshot,
  messageId: string,
  updater: (message: Message) => Message,
): ThreadProjectionSnapshot {
  return updateAllMessages(snapshot, (message) => message.id === messageId ? updater(message) : message);
}

function messageExists(snapshot: ThreadProjectionSnapshot, messageId: string): boolean {
  return snapshot.transcriptMessages.some((message) => message.id === messageId) ||
    snapshot.workGroups.some((work) =>
      work.parts.some((part) => part.type === 'assistant-draft' && part.message.id === messageId));
}

function updateAllMessages(
  snapshot: ThreadProjectionSnapshot,
  updater: (message: Message) => Message,
): ThreadProjectionSnapshot {
  const transcriptMessages = snapshot.transcriptMessages.map(updater);
  const workGroups = snapshot.workGroups.map((work) => ({
    ...work,
    parts: work.parts.map((part) =>
      part.type === 'assistant-draft'
        ? { ...part, message: updater(part.message) }
        : part),
  }));
  const timeline = snapshot.timeline.map((item) => {
    if (item.type === 'message') {
      return createMessageTimelineItem(updater(item.message));
    }
    if (item.type === 'work') {
      const work = workGroups.find((candidate) => candidate.id === item.work.id);
      return work ? createWorkTimelineItem(work) : item;
    }
    return item;
  });
  return {
    ...snapshot,
    transcriptMessages,
    workGroups,
    timeline,
  };
}

function updateWorkPart(
  snapshot: ThreadProjectionSnapshot,
  partId: string,
  updater: (part: ThreadWorkPart) => ThreadWorkPart,
): ThreadProjectionSnapshot {
  const workGroups = snapshot.workGroups.map((work) => ({
    ...work,
    parts: work.parts.map((part) => part.id === partId ? updater(part) : part),
  }));
  return {
    ...snapshot,
    workGroups,
    timeline: syncWorkTimeline(snapshot.timeline, workGroups),
  };
}

function upsertRuntimeRequest(requests: RuntimeRequest[], request: RuntimeRequest): RuntimeRequest[] {
  return [
    ...requests.filter((item) => item.id !== request.id),
    request,
  ];
}

function readContentType(content: unknown): string | undefined {
  if (typeof content !== 'object' || content === null) return undefined;
  const contentType = (content as { $type?: unknown }).$type;
  return typeof contentType === 'string' ? contentType : undefined;
}

function isAIContent(content: unknown): content is AIContent {
  return readContentType(content) !== undefined;
}

function readStringProperty(content: unknown, key: string): string | undefined {
  if (typeof content !== 'object' || content === null) return undefined;
  const value = (content as Record<string, unknown>)[key];
  return typeof value === 'string' ? value : undefined;
}

function readRecordProperty(content: unknown, key: string): Record<string, unknown> | undefined {
  if (typeof content !== 'object' || content === null) return undefined;
  const value = (content as Record<string, unknown>)[key];
  return typeof value === 'object' && value !== null && !Array.isArray(value)
    ? value as Record<string, unknown>
    : undefined;
}

function readBooleanProperty(content: unknown, key: string): boolean {
  if (typeof content !== 'object' || content === null) return false;
  return (content as Record<string, unknown>)[key] === true;
}

function appendUniqueText(existing: string, next: string): string {
  if (!next) return existing;
  if (!existing) return next;
  if (existing === next || existing.endsWith(next)) return existing;
  return existing + next;
}

function cloneRuntimeRequest(request: RuntimeRequest): RuntimeRequest {
  if (request.kind === 'permission') {
    return { ...request, request: { ...request.request } };
  }
  if (request.kind === 'question') {
    return { ...request, request: { ...request.request, questions: request.request.questions.map(cloneQuestion) } };
  }
  if (request.kind === 'client-tool') {
    return { ...request, request: { ...request.request } };
  }
  return { ...request };
}

function cloneQuestion(question: AgentQuestion): AgentQuestion {
  return {
    ...question,
    options: question.options ? question.options.map((option) => ({ ...option })) : question.options,
  };
}

function selectThreadExecution(activeExecution?: ThreadExecutionDto | null, executions?: ThreadExecutionDto[]): ThreadExecutionView | null {
  if (activeExecution) return mapThreadExecution(activeExecution);
  if (!executions || executions.length === 0) return null;
  return mapThreadExecution(executions[executions.length - 1]);
}

function mapThreadExecution(execution: ThreadExecutionDto): ThreadExecutionView {
  return {
    threadExecutionId: execution.threadExecutionId,
    agentId: execution.agentId,
    status: executionStatus(execution.status),
    startedAt: execution.startedAt,
    finishedAt: execution.finishedAt,
    errorType: readStringProperty(execution.error, 'type'),
    errorMessage: readStringProperty(execution.error, 'message'),
    operations: execution.operations,
  };
}

function executionStatus(status: string): ThreadExecutionView['status'] {
  switch (status) {
    case 'active':
    case 'succeeded':
    case 'failed':
    case 'interrupted':
    case 'cancelled': return status;
    default: return 'idle';
  }
}

function readPolicyField(event: AgentEvent, name: string, values: readonly string[]): string | undefined {
  const value = (event as unknown as Record<string, unknown>)[name];
  return typeof value === 'number' ? values[value] : typeof value === 'string' ? value : undefined;
}

/** Dispositions that count as errors: invalid input, unknown target, a failed body, a timeout or an unknown effect. Denial, short-circuit, interruption and cancellation are decisions. */
function isFailedToolDisposition(disposition: string | undefined): boolean {
  return disposition === 'InvalidInput'
    || disposition === 'UnknownTarget'
    || disposition === 'Failed'
    || disposition === 'TimedOut'
    || disposition === 'EffectUnknown';
}

function isErrorEvent(event: AgentEvent): event is AgentEvent & { errorMessage: string } {
  return readBooleanProperty(event, 'isError') && readStringProperty(event, 'errorMessage') !== undefined;
}

function isAgentRequestEvent(event: AgentEvent): event is AgentRequestEvent {
  return event.type.endsWith('_REQUEST') && readStringProperty(event, 'requestId') !== undefined
    && readStringProperty(event, 'sourceName') !== undefined;
}

function isAgentResponseEvent(event: AgentEvent): event is AgentEvent & { requestId: string } {
  return event.type.endsWith('_RESPONSE') && readStringProperty(event, 'requestId') !== undefined;
}

function formatToolResultPayload(result: import('./types.js').ToolResultPayload): string {
  if (result.text) return result.text;
  if (result.json != null) return JSON.stringify(result.json);
  return result.content?.length ? JSON.stringify(result.content) : '';
}

function isContent(value: unknown): value is AIContent {
  return typeof value === 'object' && value !== null && '$type' in value && typeof value.$type === 'string';
}

function readContents(values: readonly unknown[] | null | undefined): AIContent[] {
  const contents: AIContent[] = [];
  for (const value of values ?? []) {
    if (isContent(value)) contents.push(value);
  }
  return contents;
}
