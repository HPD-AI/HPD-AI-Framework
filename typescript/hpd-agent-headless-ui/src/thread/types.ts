import type {
  AgentClient, AgentRunConfig, EventRoute, ForkThreadRequest, HpdAgentEvent, HpdAgentInputEvent, HpdAgentResponseInput,
  HPDAgentClientToolsClientToolInvokeOutcomeEvent, HPDAgentClientToolsClientToolInvokeRequestEvent,
  HPDAgentPermissionRequestEvent, HPDAgentQuestionResponseEvent, HPDAgentSubAgentInvocationStartedEvent,
  HPDAgentToolCallResultEvent, HPDAgentUserQuestionRequestEvent,
  ThreadDto, ThreadForkGroupDto, ThreadForkGroupMemberDto, ThreadGraphDto,
  ThreadExecutionDto, UsageDetails,
} from '@hpd-research/hpd-agent-client';

export type AgentEvent = HpdAgentEvent | {
  type: string;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  threadSequenceNumber?: number | null;
  messageTurnId?: string | null;
  timestamp?: string | null;
  [key: string]: unknown;
};
export type AgentMessageSource = 'Unspecified' | 'UserInput' | 'AssistantOutput' | 'SystemInstruction'
  | 'RuntimeContext' | 'BackgroundNotification' | 'ToolResult' | 'PermissionResponse' | 'Steering' | 'Internal';
export type AgentMessageVisibility = 'Transcript' | 'Hidden' | 'Diagnostic';
export type AgentMessagePersistence = 'ThreadHistory' | 'ModelContextOnly' | 'None';
export type AgentResponseInput = HpdAgentResponseInput;
export type AgentRunInputEvent = HpdAgentInputEvent;
export type AIContent = { $type: string; [key: string]: unknown };
export type UserMessageContent = NonNullable<
  NonNullable<
    NonNullable<
      Extract<HpdAgentInputEvent, { type: 'USER_MESSAGES_INPUT' }>['messages']
    >[number]['contents']
  >[number]
>;
export type ClientToolAugmentation = NonNullable<HPDAgentClientToolsClientToolInvokeOutcomeEvent['augmentation']>;
export type ClientToolInvokeOutcome = Omit<HPDAgentClientToolsClientToolInvokeOutcomeEvent, 'type'>;
export type ToolResultContent = Record<string, unknown>;
export type ToolResultPayload = HPDAgentToolCallResultEvent['result'];
export type ToolCallType = string;
export type ThreadJournalCursor = { sequenceNumber: number };
export type ResponderTarget = NonNullable<HPDAgentClientToolsClientToolInvokeRequestEvent['target']>;
export type ResponsePolicy = number;
export type RequestVisibility = number;
export type ResponseMetadata = Pick<ClientToolInvokeOutcome, 'responderId' | 'responderGroup' | 'capabilities'>;
export type InputSubmissionResult = Awaited<ReturnType<AgentClient['api']['agentRuntime']['submitAgentInput']>>;
export type RespondResult = Awaited<ReturnType<AgentClient['api']['agentInteractions']['respondToAgentRequest']>>;
export type PendingAgentRequest = { request: AgentEvent; createdAt: string };
export type AgentRequestEvent = AgentEvent & {
  requestId: string; sourceName: string; responsePolicy?: ResponsePolicy;
  visibility?: RequestVisibility; target?: ResponderTarget | null;
};
export type ThreadMessageReadModel = Pick<Message, 'id' | 'role' | 'contents' | 'toolCalls'> & {
  text: string;
  placement?: MessagePlacement;
};

/** A thread on the runtime. A thread has no agent of its own; each execution records the agent that ran it. */
export interface ThreadScope {
  sessionId: string;
  threadId: string;
}

export interface ThreadSnapshot {
  thread?: ThreadDto | null;
  events: AgentEvent[];
  observedCursor: ThreadJournalCursor;
  executions?: ThreadExecutionDto[];
  activeExecution?: ThreadExecutionDto | null;
  pendingRequests?: PendingAgentRequest[];
}

export type MessageRole = 'system' | 'user' | 'assistant' | 'tool' | string;
export type MessagePlacement = 'transcript' | 'work' | 'final' | 'optimistic';

export interface Message {
  id: string;
  role: MessageRole;
  content: string;
  contents: AIContent[];
  additionalProperties?: Record<string, unknown>;
  source?: AgentMessageSource;
  visibility?: AgentMessageVisibility;
  persistence?: AgentMessagePersistence;
  streaming: boolean;
  thinking: boolean;
  timestamp: Date;
  toolCalls: ToolCall[];
  reasoning?: string;
  authorName?: string;
  clientInputId?: string | null;
  turnId: string | null;
  executionId: string | null;
  sequenceNumber?: number;
  placement: MessagePlacement;
}

/** `cancelled`: the run ended (stopped, or failed elsewhere) before this call finished. */
export type ToolCallStatus = 'pending' | 'executing' | 'complete' | 'error' | 'cancelled';

export interface ToolCall {
  callId: string;
  name: string;
  messageId: string;
  status: ToolCallStatus;
  startTime: Date;
  endTime?: Date;
  args?: unknown;
  result?: ToolResultPayload;
  resultText?: string;
  error?: string;
  toolharnessName?: string;
  callType?: ToolCallType;
  turnId: string | null;
  executionId: string | null;
  sequenceNumber?: number;
  groupKey?: string;
  /**
   * The key of the extension that claimed the call (`context.claim`) and shows it with its own rows; absent when no
   * extension did. A claimed call stays in the projection, but `groupToolParts` leaves it out.
   */
  claimedBy?: string;
}

export type ThreadWorkStatus = 'working' | 'worked' | 'failed' | 'cancelled';

export type ThreadWorkPart =
  | ThreadWorkReasoningPart
  | ThreadWorkAssistantDraftPart
  | ThreadWorkToolPart
  | ThreadWorkToolGroupPart
  | ThreadWorkProgressPart
  | ThreadWorkHookPart
  | ThreadWorkWarningPart
  | ThreadWorkExtensionPart;

export interface ThreadWorkReasoningPart {
  type: 'reasoning';
  id: string;
  messageId: string;
  text: string;
  status: 'streaming' | 'complete';
  messageTurnId?: string;
  sequenceNumber?: number;
}

export interface ThreadWorkAssistantDraftPart {
  type: 'assistant-draft';
  id: string;
  message: Message;
}

export interface ThreadWorkToolPart {
  type: 'tool';
  id: string;
  tool: ToolCall;
}

export interface ThreadWorkToolGroupPart {
  type: 'tool-group';
  id: string;
  group: ThreadToolGroup;
}

export interface ThreadWorkProgressPart {
  type: 'progress';
  id: string;
  label: string;
  event?: AgentEvent;
}

export interface ThreadWorkHookPart {
  type: 'hook';
  id: string;
  label: string;
  event?: AgentEvent;
}

export interface ThreadWorkWarningPart {
  type: 'warning';
  id: string;
  message: string;
  event?: AgentEvent;
}

/** A row an extension wrote during a turn (`context.items`). */
export interface ThreadWorkExtensionPart {
  type: 'extension';
  /** `extension:{key length}:{key}:{rowId}`, so no two extensions' ids meet. */
  id: string;
  extensionKey: string;
  /** The id the extension gave the row; unique for the extension. */
  rowId: string;
  /** What the row shows; a view picks how to draw it from the extension key and the payload's shape. */
  payload: unknown;
}

export interface ThreadToolGroup {
  id: string;
  label: string;
  summary: string;
  status: 'active' | 'complete' | 'error' | 'cancelled';
  tools: ToolCall[];
  openByDefault: boolean;
}

export interface ThreadWorkGroup {
  id: string;
  turnId: string | null;
  executionId: string | null;
  status: ThreadWorkStatus;
  label: string;
  openByDefault: boolean;
  parts: ThreadWorkPart[];
  finalMessageId?: string;
  startedAt?: string;
  completedAt?: string | null;
  error?: string | null;
  usage?: UsageDetails | null;
}

export interface ThreadContextUsage {
  usage: UsageDetails;
  turnId: string | null;
  executionId: string | null;
  updatedAt?: string;
}

export type ThreadTimelineItem =
  | ThreadTimelineMessageItem
  | ThreadTimelineWorkItem
  | ThreadTimelineRuntimeRequestItem
  | ThreadTimelineProgressItem
  | ThreadTimelineWarningItem
  | ThreadTimelineExtensionItem;

export interface ThreadTimelineMessageItem {
  type: 'message';
  id: string;
  message: Message;
  turnId: string | null;
  executionId: string | null;
  sequenceNumber?: number;
}

export interface ThreadTimelineWorkItem {
  type: 'work';
  id: string;
  work: ThreadWorkGroup;
  turnId: string | null;
  executionId: string | null;
}

export interface ThreadTimelineRuntimeRequestItem {
  type: 'runtime-request';
  id: string;
  request: RuntimeRequest;
  turnId: string | null;
  executionId: string | null;
}

export interface ThreadTimelineProgressItem {
  type: 'progress';
  id: string;
  label: string;
  event?: AgentEvent;
}

export interface ThreadTimelineWarningItem {
  type: 'warning';
  id: string;
  message: string;
  event?: AgentEvent;
}

/** A row an extension wrote outside a turn (`context.items`). */
export interface ThreadTimelineExtensionItem {
  type: 'extension';
  id: string;
  extensionKey: string;
  rowId: string;
  payload: unknown;
  turnId: string | null;
  executionId: string | null;
}

export type PermissionRequest = Omit<HPDAgentPermissionRequestEvent, 'type'>;

/** One question of a question request: its id, text, and the options it offers (none for a free-text question). */
export type AgentQuestion = HPDAgentUserQuestionRequestEvent['questions'][number];
/** One option a question offers. */
export type QuestionOption = NonNullable<AgentQuestion['options']>[number];
/** The answer to one question: the options picked, or custom text, or both. */
export type QuestionAnswer = HPDAgentQuestionResponseEvent['answers'][number];
/** Whether the questions were answered or turned away. */
export type QuestionOutcome = HPDAgentQuestionResponseEvent['outcome'];

/** A `USER_QUESTION_REQUEST`: every question it asks, answered together by one `QUESTION_RESPONSE`. */
export interface QuestionRequest {
  requestId: string;
  sourceName: string;
  questions: AgentQuestion[];
  agentName?: string;
}

export interface ClientToolRequest {
  requestId: string;
  sourceName?: string;
  toolName: string;
  callId: string;
  arguments: Record<string, unknown>;
  description?: string;
  responsePolicy?: ResponsePolicy;
  target?: ResponderTarget | null;
  visibility?: RequestVisibility;
}

export type ClientToolOutcomeInput =
  | ClientToolInvokeOutcome
  | ToolResultContent[]
  | string;

export interface AnswerClientToolRequestOptions extends ResponseMetadata {
  augmentation?: ClientToolAugmentation;
}

export type RuntimeRequestKind = 'permission' | 'question' | 'client-tool' | 'custom';

export interface RuntimeRequestBase {
  id: string;
  kind: RuntimeRequestKind;
  sourceName: string;
  requestEventType: string;
  expectedResponseEventType?: string;
  responsePolicy?: ResponsePolicy;
  target?: ResponderTarget | null;
  visibility?: RequestVisibility;
  startedAt?: string;
}

export interface PermissionRuntimeRequest extends RuntimeRequestBase {
  kind: 'permission';
  request: PermissionRequest;
  event?: AgentEvent;
}

export interface QuestionRuntimeRequest extends RuntimeRequestBase {
  kind: 'question';
  request: QuestionRequest;
  event?: AgentEvent;
}

export interface ClientToolRuntimeRequest extends RuntimeRequestBase {
  kind: 'client-tool';
  request: ClientToolRequest;
  event?: AgentEvent;
}

export interface CustomRuntimeRequest extends RuntimeRequestBase {
  kind: 'custom';
  event?: AgentRequestEvent | AgentEvent;
}

export type RuntimeRequest =
  | PermissionRuntimeRequest
  | QuestionRuntimeRequest
  | ClientToolRuntimeRequest
  | CustomRuntimeRequest;

export type ThreadExecutionViewStatus = 'idle' | 'active' | 'succeeded' | 'cancelled' | 'failed' | 'interrupted';

export interface ThreadExecutionView {
  threadExecutionId: string;
  agentId: string;
  status: ThreadExecutionViewStatus;
  startedAt?: string;
  finishedAt?: string | null;
  errorType?: string | null;
  errorMessage?: string | null;
  operations?: ThreadExecutionDto['operations'];
}

export interface ThreadActivity {
  status: 'idle' | 'working' | 'requesting' | 'failed' | 'cancelled';
  streaming: boolean;
  reasoning: boolean;
  activeToolCount: number;
  pendingRequestCount: number;
}

export type SubAgentInvocationStatus = 'active' | 'completed' | 'failed' | 'cancelled';

/** Parent-side durable projection of one delegation to a child-agent thread. */
export interface SubAgentInvocation {
  invocationId: string;
  parentToolCallId?: string;
  childAgentId?: string;
  childSessionId?: string;
  childThreadId?: string;
  roleName?: string;
  taskName?: string;
  mode?: HPDAgentSubAgentInvocationStartedEvent['mode'];
  status: SubAgentInvocationStatus;
  summary?: string | null;
  errorType?: string | null;
  errorMessage?: string | null;
  startedAt?: string;
  completedAt?: string;
}

export type ThreadErrorKind = 'controller' | 'execution' | 'work' | 'tool' | 'thread';

export interface ThreadErrorInfo {
  id: string;
  kind: ThreadErrorKind;
  message: string;
  type?: string | null;
  source?: string | null;
  executionId?: string | null;
  turnId?: string | null;
  toolCallId?: string | null;
  recoverable: boolean;
}

export interface ThreadProjectionSnapshot {
  thread: ThreadDto | null;
  timeline: ThreadTimelineItem[];
  workGroups: ThreadWorkGroup[];
  transcriptMessages: Message[];
  activeTools: ToolCall[];
  pendingRuntimeRequests: RuntimeRequest[];
  extensions: ThreadExtensionState;
  contextUsage: ThreadContextUsage | null;
  threadExecution: ThreadExecutionView | null;
  subAgentInvocations: SubAgentInvocation[];
  activity: ThreadActivity;
  currentTurnId: string | null;
  currentExecutionId: string | null;
  error: string | null;
  canSend: boolean;
}

export type ThreadProjectionListener = (snapshot: ThreadProjectionSnapshot) => void;
export type Unsubscribe = () => void;

export type ThreadExtensionState = Readonly<Record<string, unknown>>;

export interface ThreadExtensionEventContext {
  phase: 'live' | 'replay' | 'rehydrate';
  route?: EventRoute;
  cursor?: Readonly<ThreadJournalCursor>;
}

/**
 * An extension's own rows, written from `reduce` through `context.items`. A new row goes where its event arrives: into
 * the running turn's work, as a `ThreadWorkExtensionPart`, when a turn is working, and otherwise onto the timeline, as a
 * `ThreadTimelineExtensionItem`. Writing an id again (an event read again after a reconnect, or on rehydration) updates
 * the row in place. Writes take effect when `reduce` returns; a reducer that throws writes nothing.
 */
export interface ThreadExtensionItems {
  /** Adds the row `id`, or replaces the payload of the row with that id, keeping its place. */
  upsert(id: string, payload: unknown): void;
  /** Removes the row `id`, if there is one. */
  remove(id: string): void;
}

/** What `reduce` receives: the event's context plus the extension's rows and claims. Both throw once `reduce` has returned. */
export interface ThreadExtensionReduceContext extends ThreadExtensionEventContext {
  readonly items: ThreadExtensionItems;
  /**
   * Claims a tool call, which the extension then shows with its own rows: the call stays in the projection
   * (`ToolCall.claimedBy` names the extension) but `groupToolParts` leaves it out. A claim can come before the call
   * starts; it applies when the call appears. The first extension to claim a call keeps it.
   */
  claim(callId: string): void;
}

export interface ThreadEventExtension<TState = unknown> {
  readonly key: string;
  readonly initialState: TState;
  matches(event: AgentEvent): boolean;
  reduce(
    state: TState,
    event: AgentEvent,
    context: ThreadExtensionReduceContext,
  ): TState;
}

export interface ThreadProjection {
  getSnapshot(): ThreadProjectionSnapshot;
  subscribe(listener: ThreadProjectionListener): Unsubscribe;
  rehydrate(snapshot: ThreadSnapshot): void;
  project(event: AgentEvent, context?: ThreadExtensionEventContext): void;
  clearError(): void;
  reset(): void;
  /** Removes an optimistic user message whose input was not accepted. Returns whether it was still shown. */
  removeOptimisticUserMessage(clientInputId: string): boolean;
}

export interface ThreadProjectionOptions {
  extensions?: readonly ThreadEventExtension[];
}

export interface RehydrateOptions {
  includeExecutions?: boolean;
}

export interface ConnectOptions {
  signal?: AbortSignal;
}

export interface SendMessageInput {
  contents: AIContent[];
  additionalProperties?: Record<string, unknown>;
}

export interface SendMessageOptions {
  runConfig?: AgentRunConfig;
  signal?: AbortSignal;
}

export interface InterruptOptions {
  reason?: string;
  signal?: AbortSignal;
}

export interface ThreadControllerOptions extends ThreadScope {
  client: AgentClient;
  /** The agent that runs new input. Omitted, the runtime's default agent runs it. */
  runAgentId?: string;
  projection?: ThreadProjection;
  extensions?: readonly ThreadEventExtension[];
  autoConnectOnSend?: boolean;
  allowScopeLessEvents?: boolean;
}

export interface ThreadController {
  readonly scope: ThreadScope;
  readonly projection: ThreadProjection;
  readonly connected: boolean;
  readonly loading: boolean;
  readonly error: string | null;
  clearError(): void;

  start(options?: RehydrateOptions & ConnectOptions): Promise<void>;
  rehydrate(options?: RehydrateOptions): Promise<void>;
  connect(options?: ConnectOptions): Promise<void>;
  disconnect(): Promise<void>;
  dispose(): Promise<void>;

  sendMessage(input: SendMessageInput, options?: SendMessageOptions): Promise<void>;
  run(input: AgentRunInputEvent): Promise<InputSubmissionResult>;
  respond(input: AgentResponseInput): Promise<RespondResult>;
  interrupt(options?: InterruptOptions): Promise<InputSubmissionResult>;

  approve(requestId: string, choiceId?: string): Promise<RespondResult>;
  deny(requestId: string, reason?: string): Promise<RespondResult>;
  /** Answers a pending question request's first question with text. */
  answerQuestion(requestId: string, answer: string): Promise<RespondResult>;
  /** Answers a pending question request: one answer per question, or none when `outcome` turns the questions away. */
  answerQuestions(requestId: string, answers: readonly QuestionAnswer[], outcome?: QuestionOutcome): Promise<RespondResult>;
  answerClientToolRequest(
    requestId: string,
    outcome: ClientToolOutcomeInput,
    options?: AnswerClientToolRequestOptions,
  ): Promise<RespondResult>;
}

export interface LoadThreadSnapshotOptions extends ThreadScope {
  client: AgentClient;
}

export interface ThreadBranchNavigatorOptions {
  client: AgentClient;
  sessionId: string;
  threadId: string;
}

export type BranchChoiceRelationship = 'exact-member' | 'descendant-of-member';

export interface ActivePathChoice {
  group: ThreadForkGroupDto;
  selectedMember: ThreadForkGroupMemberDto;
  selectedThreadId: string;
  relationship: BranchChoiceRelationship;
  previous: ThreadForkGroupMemberDto | null;
  next: ThreadForkGroupMemberDto | null;
  position: {
    current: number;
    total: number;
  };
}

export type ThreadBranchChoiceControlPlacement =
  | 'choice-message'
  | 'root'
  | 'unplaced';

export interface ThreadBranchChoiceControl {
  groupId: string;
  sourceThreadId: string;
  boundaryMessageId: string | null;
  boundaryMessageIndex: number | null;
  choiceMessageIndex: number;
  renderTimelineItemId: string;
  renderTimelineIndex: number;
  renderPlacement: ThreadBranchChoiceControlPlacement;
  selectedMember: ThreadForkGroupMemberDto;
  selectedThreadId: string;
  relationship: BranchChoiceRelationship;
  members: ThreadForkGroupMemberDto[];
  position: {
    current: number;
    total: number;
  };
  previous: ThreadForkGroupMemberDto | null;
  next: ThreadForkGroupMemberDto | null;
}

export interface ThreadBranchNavigationSnapshot {
  sessionId: string;
  threadId: string;
  graph: ThreadGraphDto;
  current: ThreadDto | null;
  threads: ThreadDto[];
  forkGroups: ThreadForkGroupDto[];
  activePathChoices: ActivePathChoice[];
  /** Threads the current thread created. */
  children: ThreadDto[];
}

export interface ThreadBranchNavigator {
  readonly sessionId: string;
  readonly threadId: string;

  getSnapshot(): ThreadBranchNavigationSnapshot;
  load(threadId?: string): Promise<ThreadBranchNavigationSnapshot>;
  selectThread(threadId: string): Promise<ThreadBranchNavigationSnapshot>;
  selectForkGroupMember(groupId: string, threadId: string): Promise<ThreadBranchNavigationSnapshot>;
  previousInGroup(groupId: string): Promise<ThreadBranchNavigationSnapshot>;
  nextInGroup(groupId: string): Promise<ThreadBranchNavigationSnapshot>;
}

export type ThreadRevisionKind = 'retry' | 'edit';

export type ThreadRevisionErrorCode =
  | 'message-not-found'
  | 'no-user-message'
  | 'empty-message'
  | 'unsupported-message-role';

export interface ThreadRevisionForkOptions
  extends Partial<Omit<ForkThreadRequest, 'fromMessageId'>> {}

export interface ThreadRevisionForkDetails {
  kind: ThreadRevisionKind;
  clickedMessageId: string;
  inputMessageId: string;
  forkBoundaryMessageId: string | null;
  sentText: string;
}

export interface ThreadRevisionOptions {
  runConfig?: AgentRunConfig;
  fork?: ThreadRevisionForkOptions | ((details: ThreadRevisionForkDetails) => ThreadRevisionForkOptions | undefined);
}

export interface ThreadRevisionResult {
  kind: ThreadRevisionKind;
  thread: ThreadDto;
  threadId: string;
  clickedMessageId: string;
  inputMessageId: string;
  forkBoundaryMessageId: string | null;
  sentText: string;
}

export interface ThreadRevisionControllerOptions extends ThreadScope {
  client: AgentClient;
  /** The agent that runs the resent message. Omitted, the runtime's default agent runs it. */
  runAgentId?: string;
  loadMessages: () => readonly ThreadMessageReadModel[] | Promise<readonly ThreadMessageReadModel[]>;
}

export interface ThreadRevisionController {
  readonly scope: ThreadScope;

  forkAndRetryMessage(messageId: string, options?: ThreadRevisionOptions): Promise<ThreadRevisionResult>;
  forkAndEditMessage(messageId: string, text: string, options?: ThreadRevisionOptions): Promise<ThreadRevisionResult>;
}
