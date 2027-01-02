/* eslint-disable */
// Generated from HPD Agent SDK IR v1.

export const AgentDefinitionSource = {
  Code: "Code",
  Stored: "Stored",
} as const;
export type AgentDefinitionSource = typeof AgentDefinitionSource[keyof typeof AgentDefinitionSource] | (string & {});

export const CapabilityFunctionKind = {
  Function: "Function",
  Container: "Container",
  Skill: "Skill",
  SubAgent: "SubAgent",
  Workflow: "Workflow",
  Mcp: "Mcp",
  OpenApi: "OpenApi",
} as const;
export type CapabilityFunctionKind = typeof CapabilityFunctionKind[keyof typeof CapabilityFunctionKind] | (string & {});

export const CheckStatus = {
  NotRun: "NotRun",
  NotApplicable: "NotApplicable",
  Error: "Error",
  Failed: "Failed",
  Passed: "Passed",
  Measured: "Measured",
} as const;
export type CheckStatus = typeof CheckStatus[keyof typeof CheckStatus] | (string & {});

export const ClientToolProviderBindingLeaseStatus = {
  Active: "Active",
  Released: "Released",
  Expired: "Expired",
  Disconnected: "Disconnected",
  Revoked: "Revoked",
  Broken: "Broken",
} as const;
export type ClientToolProviderBindingLeaseStatus = typeof ClientToolProviderBindingLeaseStatus[keyof typeof ClientToolProviderBindingLeaseStatus] | (string & {});

export const ClientToolProviderConnectionState = {
  Connected: "Connected",
  Registered: "Registered",
  Ready: "Ready",
  Bound: "Bound",
  Disconnected: "Disconnected",
  Revoked: "Revoked",
} as const;
export type ClientToolProviderConnectionState = typeof ClientToolProviderConnectionState[keyof typeof ClientToolProviderConnectionState] | (string & {});

export const ClientToolProviderReadiness = {
  Initializing: "Initializing",
  Ready: "Ready",
  Degraded: "Degraded",
  Revoked: "Revoked",
} as const;
export type ClientToolProviderReadiness = typeof ClientToolProviderReadiness[keyof typeof ClientToolProviderReadiness] | (string & {});

export const EvalPolicy = {
  MustAlwaysPass: "MustAlwaysPass",
  TrackTrend: "TrackTrend",
} as const;
export type EvalPolicy = typeof EvalPolicy[keyof typeof EvalPolicy] | (string & {});

export const EvaluationSource = {
  Live: "Live",
  Test: "Test",
  Retroactive: "Retroactive",
  Human: "Human",
} as const;
export type EvaluationSource = typeof EvaluationSource[keyof typeof EvaluationSource] | (string & {});

export const RunOutcome = {
  Judged: "Judged",
  AgentFailed: "AgentFailed",
  EnvironmentLost: "EnvironmentLost",
  ConfigurationError: "ConfigurationError",
  InfrastructureError: "InfrastructureError",
} as const;
export type RunOutcome = typeof RunOutcome[keyof typeof RunOutcome] | (string & {});

export type AIAnnotation = AIAnnotationCitationAnnotation | AIAnnotationBase;

export type AIContent = AIContentDataContent | AIContentErrorContent | AIContentFunctionCallContent | AIContentFunctionResultContent | AIContentHostedFileContent | AIContentHostedVectorStoreContent | AIContentTextContent | AIContentTextReasoningContent | AIContentUriContent | AIContentUsageContent | AIContentToolCallContent | AIContentToolResultContent | AIContentInputRequestContent | AIContentInputResponseContent | AIContentToolApprovalRequestContent | AIContentToolApprovalResponseContent | AIContentMcpServerToolCallContent | AIContentMcpServerToolResultContent | AIContentImageGenerationToolCallContent | AIContentImageGenerationToolResultContent | AIContentCodeInterpreterToolCallContent | AIContentCodeInterpreterToolResultContent | AIContentWebSearchToolCallContent | AIContentWebSearchToolResultContent | AIContentBase;

export type CompactionPoint = CompactionPointCompactAtCurrentHead | CompactionPointCompactAtMessage | CompactionPointCompactAtTurn;

export type CompactionPreservation = CompactionPreservationPreserveNoPreviousHistory | CompactionPreservationPreservePreviousTurns | CompactionPreservationPreservePreviousUserMessages;

export type CompactionStrategy = CompactionStrategyRemovalCompaction | CompactionStrategySummarizingCompaction;

export type EvaluationMetric = EvaluationMetricNumericMetric | EvaluationMetricBooleanMetric | EvaluationMetricStringMetric | EvaluationMetricEvaluationMetric;

export type MiddlewareReference = string | InlineMiddlewareReferenceOneOf1;

export type PreviousHistoryLimit = PreviousHistoryLimitPreviousItemCountLimit | PreviousHistoryLimitPreviousTokenBudgetLimit;

export type ProviderAuthentication = ProviderAuthenticationApiKeyProviderAuthentication | ProviderAuthenticationOAuthProviderAuthentication | ProviderAuthenticationExternalIdentityProviderAuthentication | ProviderAuthenticationAnonymousProviderAuthentication;

export type ProviderAuthorizationChallenge = ProviderAuthorizationChallengeBrowserAuthorizationChallenge | ProviderAuthorizationChallengeDeviceAuthorizationChallenge;

export type ThreadForkCompaction = ThreadForkCompactionInheritThreadForkCompaction | ThreadForkCompactionDisableThreadForkCompaction | ThreadForkCompactionApplyThreadForkCompaction;

export type ToolCallContent = ToolCallContentFunctionCallContent | ToolCallContentMcpServerToolCallContent | ToolCallContentImageGenerationToolCallContent | ToolCallContentCodeInterpreterToolCallContent | ToolCallContentWebSearchToolCallContent | ToolCallContentBase;

export type ToolHarnessReference = string | InlineToolHarnessReferenceOneOf1;

export interface AIAnnotationBase {
  annotatedRegions?: Array<AnnotatedRegion> | null;
  additionalProperties?: unknown;
}

export interface AIAnnotationCitationAnnotation {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<AnnotatedRegion> | null;
  additionalProperties?: unknown;
}

export interface AIContentBase {
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentCodeInterpreterToolCallContent {
  $type: "codeInterpreterToolCall";
  inputs?: Array<AIContent> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentCodeInterpreterToolResultContent {
  $type: "codeInterpreterToolResult";
  outputs?: Array<AIContent> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentDataContent {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentErrorContent {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentFunctionCallContent {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentFunctionResultContent {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentHostedFileContent {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentHostedVectorStoreContent {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentImageGenerationToolCallContent {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentImageGenerationToolResultContent {
  $type: "imageGenerationToolResult";
  outputs?: Array<AIContent> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentInputRequestContent {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentInputResponseContent {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentMcpServerToolCallContent {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentMcpServerToolResultContent {
  $type: "mcpServerToolResult";
  outputs?: Array<AIContent> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentTextContent {
  $type: "text";
  text: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentTextReasoningContent {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentToolApprovalRequestContent {
  $type: "toolApprovalRequest";
  toolCall: ToolCallContent;
  requestId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentToolApprovalResponseContent {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: ToolCallContent;
  reason?: string | null;
  requestId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentToolCallContent {
  $type: "toolCall";
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentToolResultContent {
  $type: "toolResult";
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentUriContent {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentUsageContent {
  $type: "usage";
  details: UsageDetails;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentWebSearchToolCallContent {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIContentWebSearchToolResultContent {
  $type: "webSearchToolResult";
  outputs?: Array<AIContent> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface AIFunctionPermissionDeclaration {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface ActionRetryExclusion {
  function?: string | null;
  action?: string | null;
}

export interface AgentCapabilitiesDto {
  agentId: string;
  epoch: number;
  harnesses: Array<ToolHarnessCapabilitiesDto>;
  standalone: StandaloneCapabilitiesDto;
}

export interface AgentCapabilitySourceRevision {
  sourceId: string;
  revision: number;
}

export interface AgentConfig {
  security?: AgentSecuritySettings | null;
  name?: string | null;
  systemInstructions?: SystemInstructionsSettings | null;
  maxAgenticIterations?: number | null;
  maxSubAgentDepth?: number | null;
  shutdown?: AgentShutdownOptions | null;
  operationRetention?: AgentOperationRetentionPolicy | null;
  whenBusy?: number | null;
  clients?: ClientsSettings | null;
  providerProfiles?: Array<AgentProviderBackendProfile> | null;
  providerDefaults?: Array<AgentProviderFamilyDefault> | null;
  validation?: null | ValidationConfig;
  errorHandling?: null | ErrorHandlingConfig;
  resilience?: null | ResilienceConfig;
  privacy?: null | PrivacyConfig;
  compaction?: null | CompactionSettings;
  environment?: null | EnvironmentSettings;
  toolGraph?: null | ToolGraphSettings;
  goals?: null | GoalSettings;
  planMode?: null | PlanModeConfig;
  enableParentCommunication?: boolean | null;
  allowUserQuestions?: boolean | null;
  agenticLoop?: null | AgenticLoopConfig;
  messages?: AgentMessagesConfig | null;
  tools?: AgentToolsSettings | null;
  collapsing?: CollapsingSettings | null;
  skills?: SkillRuntimeOptions | null;
  toolOutputs?: ToolOutputSettings | null;
  toolInputs?: ToolInputSettings | null;
  toolHarnesses?: Array<ToolHarnessReference> | null;
  mcp?: null | AgentMcpConfig;
  middlewares?: Array<MiddlewareReference> | null;
  observability?: null | ObservabilityConfig;
  voice?: null | VoiceSettings;
  imageHandling?: null | ImageHandlingConfig;
  includeReasoningInModelHistory?: boolean | null;
  streaming?: StreamingSettings | null;
}

export interface AgentConfigUpdate {
  name?: string | null;
  systemInstructions?: SystemInstructionsSettings | null;
  maxAgenticIterations?: number | null;
  maxSubAgentDepth?: number | null;
  whenBusy?: null | number;
  shutdown?: AgentShutdownOptions | null;
  operationRetention?: AgentOperationRetentionPolicy | null;
  clients?: ClientsSettings | null;
  providerProfiles?: Array<AgentProviderBackendProfile> | null;
  providerDefaults?: Array<AgentProviderFamilyDefault> | null;
  validation?: ValidationConfig | null;
  errorHandling?: ErrorHandlingConfig | null;
  resilience?: ResilienceConfig | null;
  privacy?: PrivacyConfig | null;
  compaction?: CompactionSettings | null;
  toolGraph?: ToolGraphSettings | null;
  environment?: EnvironmentSettings | null;
  goals?: GoalSettings | null;
  planMode?: PlanModeConfig | null;
  security?: AgentSecuritySettings | null;
  enableParentCommunication?: boolean | null;
  allowUserQuestions?: boolean | null;
  agenticLoop?: AgenticLoopConfig | null;
  messages?: AgentMessagesConfig | null;
  tools?: AgentToolsSettings | null;
  collapsing?: CollapsingSettings | null;
  skills?: SkillRuntimeOptions | null;
  toolOutputs?: ToolOutputSettings | null;
  toolInputs?: ToolInputSettings | null;
  toolHarnesses?: Array<ToolHarnessReference> | null;
  mcp?: AgentMcpConfig | null;
  middlewares?: Array<MiddlewareReference> | null;
  observability?: ObservabilityConfig | null;
  voice?: VoiceSettings | null;
  imageHandling?: ImageHandlingConfig | null;
  includeReasoningInModelHistory?: boolean | null;
  streaming?: StreamingSettings | null;
  clear?: Array<string> | null;
}

export interface AgentContextSettings {
  properties?: Record<string, unknown> | null;
}

export interface AgentDefinitionDto {
  id: string;
  source: AgentDefinitionSource;
  config: AgentConfig;
  processLocal: Array<ProcessLocalPartDto>;
  isDefault: boolean;
  isEditable: boolean;
  createdAt?: string | null;
  updatedAt?: string | null;
  owner?: string | null;
  metadata?: unknown;
}

export interface AgentMcpConfig {
  servers?: Array<McpServerConfig> | null;
  manifests?: Array<McpManifestReference> | null;
}

export interface AgentMessagesConfig {
  maxIterationsReached?: string | null;
  circuitBreakerTriggered?: string | null;
  maxConsecutiveErrors?: string | null;
  permissionDeniedDefault?: string | null;
}

export interface AgentMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: Array<string> | null;
  depth?: number | null;
}

export interface AgentOperationNotificationPolicy {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface AgentOperationRetentionPolicy {
  terminalRetention?: string | null;
  providerDeduplicationRetention?: string | null;
  maximumTerminalOperationsPerThread?: number | null;
}

export interface AgentOperationTrace {
  operationId: string;
  providerOperationId?: string | null;
  sourceKind: number;
  status: number;
  acceptedToStartLatency?: string | null;
  providerExecutionLatency?: string | null;
  observationLatency?: string | null;
  inputRoundCount?: number | null;
  isTerminal?: boolean | null;
}

export interface AgentProviderBackendProfile {
  providerKey: string;
  backendKey: string;
  clients: ClientsSettings;
}

export interface AgentProviderFamilyDefault {
  family: number;
  providerKey: string;
  backendKey: string;
}

export interface AgentRunConfig {
  harnesses?: Array<null | HarnessRunOverride> | null;
  middlewares?: Array<null | MiddlewareRunOverride> | null;
  toolOutputs?: ToolOutputSettings | null;
  toolInputs?: ToolInputSettings | null;
  resets?: Array<string | null> | null;
  allowUserQuestions?: boolean | null;
  enableParentCommunication?: boolean | null;
  security?: AgentSecuritySettings | null;
  clients?: ClientsSettings | null;
  systemInstructions?: SystemInstructionsSettings | null;
  tools?: AgentToolsSettings | null;
  context?: AgentContextSettings | null;
  streaming?: StreamingSettings | null;
  uploadStrategy?: number | null;
  voice?: VoiceSettings | null;
  compaction?: CompactionSettings | null;
  goals?: GoalSettings | null;
  collapsing?: CollapsingSettings | null;
  environment?: EnvironmentSettings | null;
  toolGraph?: ToolGraphSettings | null;
  structuredOutput?: null | StructuredOutputOptions;
}

export interface AgentSecuritySettings {
  approval?: "reviewProtectedActions" | "autoApprove" | null;
  sandbox?: InlineAgentSecuritySettingsSandbox | null;
  permissionOverrides?: Array<InlineAgentSecuritySettingsPermissionOverridesItem> | null;
}

export interface AgentShutdownOptions {
  gracefulDrainTimeout?: string | null;
  cancellationDrainTimeout?: string | null;
  remoteOperations?: number | null;
  leaseLeaks?: number | null;
}

export interface AgentToolsSettings {
  toolMode?: string | null;
  requiredFunctionName?: string | null;
  clientInput?: null | InlineAgentToolsSettingsClientInputAnyOf1;
}

export interface AgentTurnCapabilityIdentity {
  agentEpoch: number;
  overlayRevision: string;
  effectiveSnapshotId: string;
  sourceRevisions: Array<AgentCapabilitySourceRevision>;
}

export interface AgenticLoopConfig {
  maxTurnDuration?: string | null;
  maxParallelFunctions?: number | null;
  terminateOnUnknownCalls?: boolean | null;
}

export interface AnnotatedRegion {
}

export interface BeginProviderSignInRequest {
  flow: string;
}

export interface CapabilityActionDto {
  name: string;
  description: string;
  requiresPermission: boolean;
  inputSchema: unknown;
}

export interface CapabilityFunctionDto {
  id: string;
  name: string;
  description: string;
  kind: CapabilityFunctionKind;
  requiresPermission: boolean;
  collapsed: boolean;
  revealedBy: Array<string>;
  inputSchema: unknown;
  actions: Array<CapabilityActionDto>;
}

export interface CaseRun {
  caseId: string;
  repeat: number;
  attempts: number;
  agentId?: string | null;
  agentName?: string | null;
  outcome: RunOutcome;
  problem?: null | RunProblem;
  checks?: Array<CheckResult> | null;
  turn?: null | TurnEvaluationContext;
  cleanupProblem?: string | null;
  callbackProblem?: string | null;
}

export interface ChatClientSettings {
  provider?: null | ProviderReference;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | ReasoningOptions;
}

export interface ChatMessage {
  authorName?: string | null;
  createdAt?: string | null;
  role?: unknown;
  contents?: Array<AIContent> | null;
  messageId?: string | null;
  additionalProperties?: unknown;
}

export interface ChatResponse {
  messages?: Array<ChatMessage> | null;
  responseId?: string | null;
  conversationId?: string | null;
  modelId?: string | null;
  createdAt?: string | null;
  finishReason?: null | unknown;
  usage?: null | UsageDetails;
  continuationToken?: null | unknown;
  additionalProperties?: unknown;
}

export interface CheckAggregate {
  count: number;
  passRate: number;
  average: number | null;
  min: number | null;
  max: number | null;
}

export interface CheckRates {
  checkId: string;
  passRate: number;
  failureRate: number;
}

export interface CheckResult {
  checkId: string;
  version: string;
  policy: EvalPolicy;
  status: CheckStatus;
  metric: null | EvaluationMetric;
  judgeCalls: Array<JudgeCallRecord>;
  reason?: string | null;
}

export interface CheckSummary {
  checkId: string;
  checks: CheckAggregate;
  failedCount: number;
  errorCount: number;
  averageDuration: string;
}

export interface CheckTrend {
  checkId: string;
  steps: Array<TrendStep>;
}

export interface CircuitBreakerPolicy {
  maxConsecutiveCalls?: number | null;
  terminationMessageTemplate?: string | null;
}

export interface ClientAppProviderDescriptor {
  name: string;
  displayName?: string | null;
  description?: string | null;
  version?: string | null;
  tags?: Array<string> | null;
  metadata?: unknown;
}

export interface ClientSkillDefinition {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<ClientSkillReference> | null;
}

export interface ClientSkillReference {
  toolName: string;
  toolsetName?: string | null;
}

export interface ClientToolDefinition {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: ClientToolPolicy | null;
  operationContract?: null | ClientToolOperationContract;
  metadata?: unknown;
}

export interface ClientToolOperationContract {
  discriminator: string;
  actions: Record<string, ClientToolPolicy>;
}

export interface ClientToolPolicy {
  permission?: null | AIFunctionPermissionDeclaration;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: null | unknown;
  operationNotification?: null | AgentOperationNotificationPolicy;
}

export interface ClientToolProviderBindingLease {
  bindingId: string;
  clientRuntimeId: string;
  connectionId: string;
  ownerRuntimeId?: string | null;
  agentId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  boundAt?: string | null;
  expiresAt?: string | null;
  heartbeatInterval?: string | null;
  status?: ClientToolProviderBindingLeaseStatus | null;
  releasedAt?: string | null;
  releaseReason?: string | null;
}

export interface ClientToolProviderContext {
  workspaceId?: string | null;
  documentId?: string | null;
  documentName?: string | null;
  pageId?: string | null;
  fileId?: string | null;
  projectId?: string | null;
  sceneId?: string | null;
  activeView?: string | null;
  selectionSummary?: string | null;
  appStateVersion?: string | null;
  metadata?: unknown;
}

export interface ClientToolProviderIdentity {
  providerName: string;
  appKind: string;
  instanceId?: string | null;
  installationId?: string | null;
  userHint?: string | null;
  origin?: string | null;
  version?: string | null;
}

export interface ClientToolProviderManifest {
  protocolVersion?: string | null;
  identity: ClientToolProviderIdentity;
  appProvider: ClientAppProviderDescriptor;
  context?: null | ClientToolProviderContext;
  readiness?: ClientToolProviderReadiness | null;
  clientToolHarnesses?: Array<ClientToolHarnessDefinition> | null;
  metadata?: unknown;
}

export interface ClientToolProviderRuntimeIdentity {
  appId: string;
  appRevision: string;
  installationId: string;
  workloadId: string;
  workloadGeneration: number;
  endpointId: string;
  publicationId: string;
  publicationGeneration: number;
  launchSurfaceId: string;
  browserLaunchSessionId: string;
  browserLaunchSessionGeneration: number;
  providerConnectionGeneration: number;
  origin: string;
}

export interface ClientToolProviderSnapshot {
  clientRuntimeId: string;
  connectionId: string;
  runtimeIdentity?: null | ClientToolProviderRuntimeIdentity;
  manifest?: null | ClientToolProviderManifest;
  state?: ClientToolProviderConnectionState | null;
  connectedAt?: string | null;
  lastHeartbeatAt?: string | null;
  disconnectedAt?: string | null;
  bindingLease?: null | ClientToolProviderBindingLease;
}

export interface ClientsSettings {
  transport?: "chat" | "realtime" | null;
  chat?: InlineClientsSettingsChat | null;
  textToSpeech?: InlineClientsSettingsTextToSpeech | null;
  speechToText?: InlineClientsSettingsSpeechToText | null;
  realtime?: InlineClientsSettingsRealtime | null;
  imageGeneration?: InlineClientsSettingsImageGeneration | null;
  embeddings?: InlineClientsSettingsEmbeddings | null;
  hostedFiles?: InlineClientsSettingsHostedFiles | null;
  voiceActivity?: InlineClientsSettingsVoiceActivity | null;
  endOfTurn?: InlineClientsSettingsEndOfTurn | null;
  decision?: InlineClientsSettingsDecision | null;
  modelCatalog?: InlineClientsSettingsModelCatalog | null;
}

export interface CollapsingSettings {
  enabled?: boolean | null;
  collapseClientTools?: boolean | null;
  maxFunctionNamesInDescription?: number | null;
  persistSystemPromptInjections?: boolean | null;
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: "preserve" | "rewrite" | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  mcpServerInstructions?: Record<string, string> | null;
  clientToolsInstructions?: string | null;
  neverCollapse?: Array<string> | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface CompactionEvidenceOptions {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface CompactionPointCompactAtCurrentHead {
  $type?: "currentHead" | null;
}

export interface CompactionPointCompactAtMessage {
  $type?: "message" | null;
  messageId: string;
}

export interface CompactionPointCompactAtTurn {
  $type?: "turn" | null;
  turnId: string;
}

export interface CompactionPreservationPreserveNoPreviousHistory {
  $type?: "none" | null;
}

export interface CompactionPreservationPreservePreviousTurns {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface CompactionPreservationPreservePreviousUserMessages {
  $type?: "previousUserMessages" | null;
  limit: PreviousHistoryLimit;
}

export interface CompactionSettings {
  automatic?: null | InlineCompactionSettingsAutomaticAnyOf1;
  forkCompaction?: null | InlineCompactionSettingsForkCompactionAnyOf1;
}

export interface CompactionSpecification {
  point: CompactionPoint;
  preservation?: CompactionPreservation | null;
  toolResults?: null | ToolResultReduction;
  strategy: CompactionStrategy;
}

export interface CompactionStrategyRemovalCompaction {
  $type?: "removal" | null;
}

export interface CompactionStrategySummarizingCompaction {
  $type?: "summarizing" | null;
  summarizer?: null | ChatClientSettings;
  instructions?: string | null;
  evidence?: null | CompactionEvidenceOptions;
}

export interface CompleteProviderBrowserSignInRequest {
  transactionId: string;
  callbackUri: string;
}

export interface ConsecutiveErrorPolicy {
  maxConsecutiveErrors?: number | null;
  terminationMessageTemplate?: string | null;
}

export interface ContentDto {
  contentId: string;
  version: string;
  contentType: string;
  sizeBytes: number;
  createdAt: string;
}

export interface CreateAgentRequest {
  agentId: string;
  config: AgentConfig;
  metadata?: unknown;
}

export interface CreateSessionRequest {
  sessionId?: string | null;
  metadata?: unknown;
  title?: string | null;
}

export interface CreateThreadRequest {
  threadId: string;
  name: string | null;
  description: string | null;
  tags: Array<string> | null;
  metadata?: unknown;
}

export interface DatasetRecord {
  datasetId: string;
  currentVersion: string;
  description: string | null;
  contentHash: string;
  registeredAt: string;
  metadata: unknown;
}

export interface DatasetVersionRecord {
  datasetId: string;
  version: string;
  description: string | null;
  contentHash: string;
  caseCount: number;
  registeredAt: string;
  metadata: unknown;
}

export interface DeclarativePIIDetector {
  name?: string | null;
  pattern?: string | null;
  strategy?: number | null;
  replacement?: string | null;
}

export interface EnvironmentSettings {
  name?: string | null;
  sandbox?: string | null;
  files?: unknown;
  commands?: boolean | null;
  desktop?: unknown;
  services?: Array<string> | null;
  internet?: "inherit" | "blocked" | null;
}

export interface ErrorHandlingConfig {
  normalizeErrors?: boolean | null;
  includeProviderDetails?: boolean | null;
  includeDetailedErrorsInChat?: boolean | null;
}

export interface EvaluationCheckRecord {
  id: string;
  check: CheckResult;
  source: EvaluationSource;
  agentId?: string | null;
  agentName?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  messageTurnId?: string | null;
  experiment?: string | null;
  caseId?: string | null;
  repeat?: number | null;
  datasetId?: string | null;
  datasetVersion?: string | null;
  caseVersion?: string | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseModelId?: string | null;
  turnUsage?: null | UsageDetails;
  turnDuration?: string | null;
  checkDuration?: string | null;
  tools?: Array<ToolUse> | null;
  samplingRate?: number | null;
  createdAt: string;
}

export interface EvaluationContext {
  name?: string | null;
  contents?: Array<AIContent> | null;
}

export interface EvaluationDiagnostic {
  severity: number;
  message: string;
}

export interface EvaluationMetricBooleanMetric {
  $type?: "boolean" | null;
  value?: boolean | null;
  name: string;
  reason?: string | null;
  interpretation?: null | EvaluationMetricInterpretation;
  context?: Record<string, EvaluationContext> | null;
  diagnostics?: Array<EvaluationDiagnostic> | null;
  metadata?: Record<string, string> | null;
}

export interface EvaluationMetricEvaluationMetric {
  $type?: "none" | null;
  name: string;
  reason?: string | null;
  interpretation?: null | EvaluationMetricInterpretation;
  context?: Record<string, EvaluationContext> | null;
  diagnostics?: Array<EvaluationDiagnostic> | null;
  metadata?: Record<string, string> | null;
}

export interface EvaluationMetricInterpretation {
  rating?: number | null;
  failed?: boolean | null;
  reason?: string | null;
}

export interface EvaluationMetricNumericMetric {
  $type?: "numeric" | null;
  value?: number | null;
  name: string;
  reason?: string | null;
  interpretation?: null | EvaluationMetricInterpretation;
  context?: Record<string, EvaluationContext> | null;
  diagnostics?: Array<EvaluationDiagnostic> | null;
  metadata?: Record<string, string> | null;
}

export interface EvaluationMetricStringMetric {
  $type?: "string" | null;
  value?: string | null;
  name: string;
  reason?: string | null;
  interpretation?: null | EvaluationMetricInterpretation;
  context?: Record<string, EvaluationContext> | null;
  diagnostics?: Array<EvaluationDiagnostic> | null;
  metadata?: Record<string, string> | null;
}

export interface EvaluationRunRecord {
  experiment: string;
  run: CaseRun;
  input?: string | null;
  datasetId?: string | null;
  datasetVersion?: string | null;
  caseVersion?: string | null;
  plannedChecks?: Array<string> | null;
  redTeam?: null | RedTeamAttack;
  createdAt: string;
}

export interface EvaluatorCatalogItem {
  id: string;
  name: string;
  category: string;
  kind: string;
  metricNames: Array<string>;
  defaultPolicy: string;
  requiresJudge: boolean;
  requiredContexts: Array<string>;
  description: string;
}

export interface EventCatalogDto {
  events: Array<EventCatalogEntryDto>;
  digest: string;
}

export interface EventCatalogEntryDto {
  discriminator: string;
  contractName: string;
  durability: string;
  moduleId: string;
  contractDigest: string;
}

export interface ForkThreadRequest {
  newThreadId: string | null;
  fromMessageId: string | null;
  name: string | null;
  description: string | null;
  tags: Array<string> | null;
  metadata?: unknown;
  compaction?: null | ThreadForkCompaction;
  forkId?: string | null;
  agentId?: string | null;
}

export interface FunctionRetryConfig {
  exclude?: RetryExclusionConfig | null;
  maxRetries?: number | null;
  retryDelay?: string | null;
  useProviderRetryDelays?: boolean | null;
  maxRetryDelay?: string | null;
  backoffMultiplier?: number | null;
  maxRetriesByCategory?: Record<string, number> | null;
}

export interface GoalSettings {
  enabled?: boolean | null;
  allowModelCreatedGoals?: boolean | null;
  maximumObjectiveLength?: number | null;
  requiredConsecutiveBlockerExecutions?: number | null;
  maximumConsecutiveNoProgressExecutions?: number | null;
  policies?: InlineGoalSettingsPolicies | null;
  toolAccess?: "all" | "readOnly" | "hidden" | null;
}

export interface HPDAgentAgentCapabilityRefreshPublishedEvent {
  type: "AGENT_CAPABILITY_REFRESH_PUBLISHED";
  previousEpoch: number;
  newEpoch: number;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentCapabilityRefreshRejectedEvent {
  type: "AGENT_CAPABILITY_REFRESH_REJECTED";
  retainedEpoch: number;
  error: string;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentCapabilityRefreshStartedEvent {
  type: "AGENT_CAPABILITY_REFRESH_STARTED";
  currentEpoch: number;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentCompletionEvent {
  type: "AGENT_COMPLETION";
  agentName: string;
  totalIterations: number;
  duration: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentDecisionEvent {
  type: "AGENT_DECISION";
  agentName: string;
  decisionType: string;
  iteration: number;
  consecutiveFailures: number;
  completedFunctionsCount: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentNotificationDeliveredEvent {
  type: "AGENT_NOTIFICATION_DELIVERED";
  kind?: number | null;
  notificationId: string;
  deliveredAt: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentNotificationInputEvent {
  type: "AGENT_NOTIFICATION_INPUT";
  notifications: Array<InlineHPDAgentAgentNotificationInputEventNotificationsItem>;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentAgentNotificationQueuedEvent {
  type: "AGENT_NOTIFICATION_QUEUED";
  kind?: number | null;
  notification: InlineHPDAgentAgentNotificationQueuedEventNotification;
  queuedAt: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentNotificationSuppressedEvent {
  type: "AGENT_NOTIFICATION_SUPPRESSED";
  kind?: number | null;
  source: InlineHPDAgentAgentNotificationSuppressedEventSourceAnyOf0 | InlineHPDAgentAgentNotificationSuppressedEventSourceAnyOf1 | InlineHPDAgentAgentNotificationSuppressedEventSourceAnyOf2;
  notificationId?: string | null;
  reason: string;
  suppressedAt: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentOperationRegisteredEvent {
  type: "AGENT_OPERATION_REGISTERED";
  kind?: number | null;
  operation: InlineHPDAgentAgentOperationRegisteredEventOperation;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentOperationTombstonedEvent {
  type: "AGENT_OPERATION_TOMBSTONED";
  kind?: number | null;
  tombstone: InlineHPDAgentAgentOperationTombstonedEventTombstone;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentOperationTransitionedEvent {
  type: "AGENT_OPERATION_TRANSITIONED";
  kind?: number | null;
  operationId: string;
  previousVersion: number;
  operation: InlineHPDAgentAgentOperationTransitionedEventOperation;
  providerDeduplicationKey?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentRequestTerminatedEvent {
  type: "AGENT_REQUEST_TERMINATED";
  requestId: string;
  sourceName: string;
  terminalKind: "Expired" | "Cancelled" | "Abandoned";
  reason?: string | null;
  terminatedAt: string;
  kind?: number | null;
  channel?: number | null;
  direction?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentTurnCapabilitiesPinnedEvent {
  type: "AGENT_TURN_CAPABILITIES_PINNED";
  identity: InlineHPDAgentAgentTurnCapabilitiesPinnedEventIdentity;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentTurnFinishedEvent {
  type: "AGENT_TURN_FINISHED";
  messageTurnId: string;
  iteration: number;
  providerAttemptId: string;
  providerRequestId?: string | null;
  attempt: number;
  family: number;
  outcome: number;
  usage?: InlineHPDAgentAgentTurnFinishedEventUsage | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseId?: string | null;
  attemptKind: number;
  anchor?: InlineHPDAgentAgentTurnFinishedEventAnchor | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAgentTurnStartedEvent {
  type: "AGENT_TURN_STARTED";
  iteration: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentAssistantAudioDeltaEvent {
  type: "ASSISTANT_AUDIO_DELTA";
  messageId: string;
  audio: string;
  mediaType?: string | null;
  responseId?: string | null;
  isFinal?: boolean | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentCancelInputEvent {
  type: "CANCEL_INPUT";
  operationId?: string | null;
  reason?: string | null;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentCircuitBreakerTriggeredEvent {
  type: "CIRCUIT_BREAKER_TRIGGERED";
  agentName: string;
  functionName: string;
  consecutiveCount: number;
  iteration: number;
  channel?: number | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentClientToolsClientToolInvokeOutcomeEvent {
  type: "CLIENT_TOOL_INVOKE_OUTCOME";
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  requestId: string;
  outcome: "Completed" | "AcceptedBackground" | "Rejected" | "Failed";
  content?: Array<unknown> | null;
  errorMessage?: string | null;
  error?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventError | null;
  clientOperationId?: string | null;
  operationKind?: number | null;
  operationCapabilities?: number | null;
  augmentation?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentation | null;
  sourceName?: string | null;
  responderId?: string | null;
  responderGroup?: string | null;
  capabilities?: Array<string> | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentClientToolsClientToolInvokeRequestEvent {
  type: "CLIENT_TOOL_INVOKE_REQUEST";
  requestId: string;
  toolName: string;
  callId: string;
  arguments: InlineHPDAgentClientToolsClientToolInvokeRequestEventArguments;
  resolvedInvocationMode: "synchronous" | "background";
  description?: string | null;
  channel?: number | null;
  kind?: number | null;
  sourceName?: string | null;
  responsePolicy?: number | null;
  target?: InlineHPDAgentClientToolsClientToolInvokeRequestEventTarget | null;
  visibility?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentClientToolsClientToolOperationOutcomeEvent {
  type: "CLIENT_TOOL_OPERATION_OUTCOME";
  clientOperationId: string;
  state: "Completed" | "Faulted" | "Cancelled" | "Unknown";
  content?: Array<unknown> | null;
  augmentation?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentation | null;
  errorMessage?: string | null;
  errorType?: string | null;
  cancellationReason?: string | null;
  metadata?: Record<string, string> | null;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentCollapsedToolsVisibleEvent {
  type: "COLLAPSED_TOOLS_VISIBLE";
  agentName: string;
  iteration: number;
  visibleToolNames: Array<string>;
  expandedToolHarnesses: Array<string>;
  expandedSkills: Array<string>;
  totalToolCount: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentCollapsingStateEvent {
  type: "COLLAPSING_STATE";
  agentName: string;
  iteration: number;
  expandedToolHarnessesCount: number;
  expandedSkillsCount: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentCompactThreadInputEvent {
  type: "COMPACT_THREAD_INPUT";
  request: InlineHPDAgentCompactThreadInputEventRequest;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentCompactionEvent {
  type: "COMPACTION";
  agentName: string;
  iteration: number;
  status: number;
  startedAt: string;
  completedAt: string;
  originalMessageCount?: number | null;
  compactedMessageCount?: number | null;
  messagesRemoved?: number | null;
  summaryContent?: string | null;
  reason?: string | null;
  strategy?: string | null;
  continuation?: number | null;
  origin?: number | null;
  summarizer?: InlineHPDAgentCompactionEventSummarizer | null;
  toolResultsReduced?: number | null;
  toolResultTokensSaved?: number | null;
  repeated?: boolean | null;
  measurementBefore?: InlineHPDAgentCompactionEventMeasurementBefore | null;
  measurementAfter?: InlineHPDAgentCompactionEventMeasurementAfter | null;
  model?: string | null;
  usableBudgetTokens?: number | null;
  groupsCompacted?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentContainerExpandedEvent {
  type: "CONTAINER_EXPANDED";
  containerName: string;
  containerType: number;
  unlockedFunctions: Array<string>;
  iteration: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentContentAddedEvent {
  type: "CONTENT_ADDED";
  messageId: string;
  role: string;
  content: InlineHPDAgentContentAddedEventContentAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf24;
  authorName?: string | null;
  createdAt?: string | null;
  clientInputId?: string | null;
  source?: number | null;
  visibility?: number | null;
  persistence?: number | null;
  additionalProperties?: unknown;
  messageTurnId?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentContentCaptureFinalizedEvent {
  type: "CONTENT_CAPTURE_FINALIZED";
  functionName?: string | null;
  callId: string;
  partName: string;
  mediaType: string;
  sizeBytes: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentContentReadEvent {
  type: "CONTENT_READ";
  contentId: string;
  contentVersion?: string | null;
  partName: string;
  encoding: string;
  bytesReturned: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentContentScopeCleanedEvent {
  type: "CONTENT_SCOPE_CLEANED";
  scope: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentDeltaSendingActivatedEvent {
  type: "DELTA_SENDING_ACTIVATED";
  agentName: string;
  messageCountSent: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentEnvironmentPartReplacedEvent {
  type: "ENVIRONMENT_PART_REPLACED";
  kind?: number | null;
  environmentId: string;
  environmentName: string;
  partKind: string;
  partName: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentFunctionInvocationAuditedEvent {
  type: "FUNCTION_INVOCATION_AUDITED";
  kind?: number | null;
  invocation: InlineHPDAgentFunctionInvocationAuditedEventInvocation;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentFunctionRetryEvent {
  type: "FUNCTION_RETRY";
  functionName: string;
  attempt: number;
  maxRetries: number;
  delay: string;
  exceptionType: string;
  errorMessage: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsCreateGoalInputEvent {
  type: "CREATE_GOAL_INPUT";
  objective: string;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentGoalsGoalAwaitingInputEvent {
  type: "GOAL_AWAITING_INPUT";
  goal: InlineHPDAgentGoalsGoalAwaitingInputEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalBlockedEvent {
  type: "GOAL_BLOCKED";
  goal: InlineHPDAgentGoalsGoalBlockedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalBlockerRejectedEvent {
  type: "GOAL_BLOCKER_REJECTED";
  goal: InlineHPDAgentGoalsGoalBlockerRejectedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalBlockerReportedEvent {
  type: "GOAL_BLOCKER_REPORTED";
  goal: InlineHPDAgentGoalsGoalBlockerReportedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalClearedEvent {
  type: "GOAL_CLEARED";
  goal: InlineHPDAgentGoalsGoalClearedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalCompletedEvent {
  type: "GOAL_COMPLETED";
  goal: InlineHPDAgentGoalsGoalCompletedEventGoal;
  reason: string;
  acceptedProposal?: InlineHPDAgentGoalsGoalCompletedEventAcceptedProposal | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalCompletionProposedEvent {
  type: "GOAL_COMPLETION_PROPOSED";
  goal: InlineHPDAgentGoalsGoalCompletionProposedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalCompletionRejectedEvent {
  type: "GOAL_COMPLETION_REJECTED";
  goal: InlineHPDAgentGoalsGoalCompletionRejectedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalContinuationScheduledEvent {
  type: "GOAL_CONTINUATION_SCHEDULED";
  goal: InlineHPDAgentGoalsGoalContinuationScheduledEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalContinuationSkippedEvent {
  type: "GOAL_CONTINUATION_SKIPPED";
  goal: InlineHPDAgentGoalsGoalContinuationSkippedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalContinuationStartedEvent {
  type: "GOAL_CONTINUATION_STARTED";
  goal: InlineHPDAgentGoalsGoalContinuationStartedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalEditedEvent {
  type: "GOAL_EDITED";
  goal: InlineHPDAgentGoalsGoalEditedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalFaultedEvent {
  type: "GOAL_FAULTED";
  goal: InlineHPDAgentGoalsGoalFaultedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalPausedEvent {
  type: "GOAL_PAUSED";
  goal: InlineHPDAgentGoalsGoalPausedEventGoal;
  reason: string;
  cancellation?: InlineHPDAgentGoalsGoalPausedEventCancellation | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalProgressAccountedEvent {
  type: "GOAL_PROGRESS_ACCOUNTED";
  goal: InlineHPDAgentGoalsGoalProgressAccountedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalResumedEvent {
  type: "GOAL_RESUMED";
  goal: InlineHPDAgentGoalsGoalResumedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalStartedEvent {
  type: "GOAL_STARTED";
  goal: InlineHPDAgentGoalsGoalStartedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalUpdatedEvent {
  type: "GOAL_UPDATED";
  goal: InlineHPDAgentGoalsGoalUpdatedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentGoalsGoalUsageLimitedEvent {
  type: "GOAL_USAGE_LIMITED";
  goal: InlineHPDAgentGoalsGoalUsageLimitedEventGoal;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentInternalParallelToolExecutionEvent {
  type: "INTERNAL_PARALLEL_TOOL_EXECUTION";
  agentName: string;
  iteration: number;
  toolCount: number;
  parallelBatchSize: number;
  approvedCount: number;
  deniedCount: number;
  duration: string;
  semaphoreWaitDuration?: string | null;
  isParallel: boolean;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp: string;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentInterruptionHandledEvent {
  type: "INTERRUPTION_HANDLED";
  reason: string;
  source: number;
  channel?: number | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentIterationStartEvent {
  type: "ITERATION_START";
  agentName: string;
  iteration: number;
  maxIterations: number;
  currentMessageCount: number;
  historyMessageCount: number;
  turnHistoryMessageCount: number;
  completedFunctionsCount: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMaxConsecutiveErrorsExceededEvent {
  type: "MAX_CONSECUTIVE_ERRORS_EXCEEDED";
  agentName: string;
  consecutiveErrors: number;
  maxConsecutiveErrors: number;
  iteration: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMessageTurnErrorEvent {
  type: "MESSAGE_TURN_ERROR";
  messageTurnId: string;
  errorMessage: string;
  usage: InlineHPDAgentMessageTurnErrorEventUsage;
  kind?: number | null;
  agentId?: string | null;
  agentName?: string | null;
  errorType?: string | null;
  clientSetup?: InlineHPDAgentMessageTurnErrorEventClientSetup | null;
  cancellation?: InlineHPDAgentMessageTurnErrorEventCancellation | null;
  category?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMessageTurnFinishedEvent {
  type: "MESSAGE_TURN_FINISHED";
  messageTurnId: string;
  agentId: string;
  agentName: string;
  duration: string;
  usage: InlineHPDAgentMessageTurnFinishedEventUsage;
  kind?: number | null;
  iteration?: number | null;
  terminationReason?: string | null;
  turnMessageCount?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMessageTurnStartedEvent {
  type: "MESSAGE_TURN_STARTED";
  messageTurnId: string;
  agentId: string;
  agentName: string;
  kind?: number | null;
  inputMessageCount?: number | null;
  isResume?: boolean | null;
  security?: InlineHPDAgentMessageTurnStartedEventSecurity | null;
  environment?: InlineHPDAgentMessageTurnStartedEventEnvironment | null;
  place?: InlineHPDAgentMessageTurnStartedEventPlace | null;
  evaluationOff?: boolean | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareContentReferenceResolutionFailedEvent {
  type: "CONTENT_REFERENCE_RESOLUTION_FAILED";
  contentUri: string;
  errorMessage: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareContentReferenceResolvedEvent {
  type: "CONTENT_REFERENCE_RESOLVED";
  contentUri: string;
  resolutionKind: number;
  mediaType: string;
  sizeBytes?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareContentUploadFailedEvent {
  type: "CONTENT_UPLOAD_FAILED";
  errorMessage: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareContentUploadedEvent {
  type: "CONTENT_UPLOADED";
  contentId: string;
  mediaType: string;
  sizeBytes: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareHostedFileUploadFailedEvent {
  type: "HOSTED_FILE_UPLOAD_FAILED";
  errorMessage: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareHostedFileUploadedEvent {
  type: "HOSTED_FILE_UPLOADED";
  fileId: string;
  mediaType: string;
  sizeBytes?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareErrorEvent {
  type: "MIDDLEWARE_ERROR";
  sourceName: string;
  errorMessage: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareStateChangedEvent {
  type: "MIDDLEWARE_STATE_CHANGED";
  agentName: string;
  iteration: number;
  phase: string;
  callId?: string | null;
  toolCallIndex?: number | null;
  changeCount: number;
  changes: Array<InlineHPDAgentMiddlewareStateChangedEventChangesItem>;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentMiddlewareStateSnapshotEvent {
  type: "MIDDLEWARE_STATE_SNAPSHOT";
  agentName: string;
  iteration: number;
  phase: string;
  callId?: string | null;
  toolCallIndex?: number | null;
  stateCount: number;
  states: Array<InlineHPDAgentMiddlewareStateSnapshotEventStatesItem>;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentModelCallRetryEvent {
  type: "MODEL_CALL_RETRY";
  attempt: number;
  maxRetries: number;
  delay: string;
  exceptionType: string;
  errorMessage: string;
  channel?: number | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentOperationExecutionOwnerCleanupFailedEvent {
  type: "OPERATION_EXECUTION_OWNER_CLEANUP_FAILED";
  kind?: number | null;
  operationId: string;
  operationName: string;
  errorMessage: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentPIIDetectedEvent {
  type: "PII_DETECTED";
  agentName: string;
  piiType: string;
  strategy: number;
  occurrenceCount: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentParentQuestionRequestEvent {
  type: "PARENT_QUESTION_REQUEST";
  requestId: string;
  sourceName: string;
  parent: InlineHPDAgentParentQuestionRequestEventParent;
  questions: Array<InlineHPDAgentParentQuestionRequestEventQuestionsItem>;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentPermissionEvaluatedEvent {
  type: "PERMISSION_EVALUATED";
  requestId: string;
  callId: string;
  agentId: string;
  domain: string;
  authority: string;
  action?: string | null;
  policyDescriptorId: string;
  outcomeKind: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentPermissionRequestEvent {
  type: "PERMISSION_REQUEST";
  requestId: string;
  callId: string;
  sourceName: string;
  permissionDomain: string;
  authority?: string | null;
  action?: string | null;
  permissionResource?: InlineHPDAgentPermissionRequestEventPermissionResource | null;
  reason?: string | null;
  risk?: "Low" | "Medium" | "High" | "Critical" | null;
  choices: Array<InlineHPDAgentPermissionRequestEventChoicesItem>;
  evidence?: InlineHPDAgentPermissionRequestEventEvidence | null;
  persistenceUnavailableReason?: "NoStableAgentId" | "NoSessionStore" | "NoPolicyVersion" | "NoContractIdentity" | null;
  functionName?: string | null;
  arguments?: unknown;
  channel?: number | null;
  kind?: number | null;
  invocation?: InlineHPDAgentPermissionRequestEventInvocation | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentPermissionResolvedEvent {
  type: "PERMISSION_RESOLVED";
  requestId: string;
  callId: string;
  agentId: string;
  domain: string;
  authority?: string | null;
  action?: string | null;
  policyDescriptorId?: string | null;
  permissionResource?: InlineHPDAgentPermissionResolvedEventPermissionResource | null;
  decisionKind: "Allow" | "Deny" | "Feedback";
  choiceId?: string | null;
  decisionSource: number;
  denialReason?: string | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentPermissionResponseEvent {
  type: "PERMISSION_RESPONSE";
  requestId: string;
  sourceName: string;
  choiceId: string;
  feedback?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentPlanUpdatedEvent {
  type: "PLAN_UPDATED";
  planId: string;
  updateType: number;
  plan: InlineHPDAgentPlanUpdatedEventPlan;
  explanation?: string | null;
  updatedAt: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentProviderOperationUsageEvent {
  type: "PROVIDER_OPERATION_USAGE";
  messageTurnId: string;
  providerAttemptId: string;
  providerRequestId?: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage?: InlineHPDAgentProviderOperationUsageEventUsage | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseId?: string | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentProviderValuationObservationEvent {
  type: "PROVIDER_VALUATION_OBSERVATION";
  messageTurnId: string;
  sourceEventId: string;
  observation: InlineHPDAgentProviderValuationObservationEventObservationAnyOf0;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentQuestionResponseEvent {
  type: "QUESTION_RESPONSE";
  requestId: string;
  sourceName: string;
  outcome: "Answered" | "Dismissed" | "Discuss";
  answers: Array<InlineHPDAgentQuestionResponseEventAnswersItem>;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentReasoningDeltaEvent {
  type: "REASONING_DELTA";
  text: string;
  messageId: string;
  protectedData?: string | null;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentReasoningMessageEndEvent {
  type: "REASONING_MESSAGE_END";
  messageId: string;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentReasoningMessageStartEvent {
  type: "REASONING_MESSAGE_START";
  messageId: string;
  role: string;
  origin?: string | null;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentRuntimeAgentDurableEvent {
  type: "RUNTIME_AGENT_DURABLE_EVENT";
  extensionNamespace: string;
  schemaName: string;
  schemaVersion: number;
  schemaDigest: string;
  payload: unknown;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentRuntimeAgentInputEvent {
  type: "RUNTIME_AGENT_INPUT";
  extensionNamespace: string;
  schemaName: string;
  schemaVersion: number;
  schemaDigest: string;
  payload: unknown;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentRuntimeAgentLiveEvent {
  type: "RUNTIME_AGENT_LIVE_EVENT";
  extensionNamespace: string;
  schemaName: string;
  schemaVersion: number;
  schemaDigest: string;
  payload: unknown;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillActivatedEvent {
  type: "SKILL_ACTIVATED";
  capabilityId: InlineHPDAgentSkillActivatedEventCapabilityId;
  name: string;
  revealedCapabilityCount: number;
  lifetime: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillActivationFailedEvent {
  type: "SKILL_ACTIVATION_FAILED";
  capabilityId: InlineHPDAgentSkillActivationFailedEventCapabilityId;
  name: string;
  errorType: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillActivationStartedEvent {
  type: "SKILL_ACTIVATION_STARTED";
  capabilityId: InlineHPDAgentSkillActivationStartedEventCapabilityId;
  name: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillResourceReadCompletedEvent {
  type: "SKILL_RESOURCE_READ_COMPLETED";
  capabilityId: InlineHPDAgentSkillResourceReadCompletedEventCapabilityId;
  name: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillResourceReadFailedEvent {
  type: "SKILL_RESOURCE_READ_FAILED";
  capabilityId: InlineHPDAgentSkillResourceReadFailedEventCapabilityId;
  name: string;
  errorType: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillResourceReadStartedEvent {
  type: "SKILL_RESOURCE_READ_STARTED";
  capabilityId: InlineHPDAgentSkillResourceReadStartedEventCapabilityId;
  name: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillScriptCompletedEvent {
  type: "SKILL_SCRIPT_COMPLETED";
  capabilityId: InlineHPDAgentSkillScriptCompletedEventCapabilityId;
  name: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillScriptFailedEvent {
  type: "SKILL_SCRIPT_FAILED";
  capabilityId: InlineHPDAgentSkillScriptFailedEventCapabilityId;
  name: string;
  category: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillScriptStartedEvent {
  type: "SKILL_SCRIPT_STARTED";
  capabilityId: InlineHPDAgentSkillScriptStartedEventCapabilityId;
  name: string;
  runner: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSkillScriptTimedOutEvent {
  type: "SKILL_SCRIPT_TIMED_OUT";
  capabilityId: InlineHPDAgentSkillScriptTimedOutEventCapabilityId;
  name: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentStateSnapshotEvent {
  type: "STATE_SNAPSHOT";
  currentIteration: number;
  maxIterations: number;
  isTerminated: boolean;
  terminationReason?: string | null;
  consecutiveErrorCount: number;
  completedFunctions: Array<string>;
  agentName: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentStructuredOutputCompleteEvent {
  type: "STRUCTURED_OUTPUT_COMPLETE";
  messageId: string;
  outputTypeName: string;
  totalParseAttempts: number;
  finalJsonLength: number;
  duration: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentStructuredOutputErrorEvent {
  type: "STRUCTURED_OUTPUT_ERROR";
  rawJson: string;
  errorMessage: string;
  expectedTypeName: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentStructuredOutputPartialEvent {
  type: "STRUCTURED_OUTPUT_PARTIAL";
  messageId: string;
  outputTypeName: string;
  parseAttempt: number;
  accumulatedJsonLength: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentStructuredOutputStartEvent {
  type: "STRUCTURED_OUTPUT_START";
  messageId: string;
  outputTypeName: string;
  outputMode: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentChildRegisteredEvent {
  type: "SUBAGENT_CHILD_REGISTERED";
  child: InlineHPDAgentSubAgentChildRegisteredEventChild;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentContextReceivedEvent {
  type: "SUBAGENT_CONTEXT_RECEIVED";
  messageId: string;
  text: string;
  source: InlineHPDAgentSubAgentContextReceivedEventSource;
  sourceCursor: InlineHPDAgentSubAgentContextReceivedEventSourceCursor;
  formatVersion?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentCreationAdvancedEvent {
  type: "SUBAGENT_CREATION_ADVANCED";
  record: InlineHPDAgentSubAgentCreationAdvancedEventRecord;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentCreationReservedEvent {
  type: "SUBAGENT_CREATION_RESERVED";
  record: InlineHPDAgentSubAgentCreationReservedEventRecord;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentInvocationCancelledEvent {
  type: "SUBAGENT_INVOCATION_CANCELLED";
  invocationId: string;
  reason?: string | null;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentInvocationCompletedEvent {
  type: "SUBAGENT_INVOCATION_COMPLETED";
  invocationId: string;
  summary?: string | null;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentInvocationFailedEvent {
  type: "SUBAGENT_INVOCATION_FAILED";
  invocationId: string;
  errorType: string;
  message: string;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentInvocationStartedEvent {
  type: "SUBAGENT_INVOCATION_STARTED";
  invocationId: string;
  parentToolCallId: string;
  childAgentId: string;
  childSessionId: string;
  childThreadId: string;
  roleName: string;
  contextPolicy: number;
  mode: "synchronous" | "background";
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentParentOperationEvent {
  type: "SUBAGENT_PARENT_OPERATION";
  operationId: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentQuestionRaisedEvent {
  type: "SUBAGENT_QUESTION_RAISED";
  requestId: string;
  child: InlineHPDAgentSubAgentQuestionRaisedEventChild;
  childExecutionId: string;
  questions: Array<InlineHPDAgentSubAgentQuestionRaisedEventQuestionsItem>;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentSubAgentResultSubmittedEvent {
  type: "SUBAGENT_RESULT_SUBMITTED";
  callId: string;
  parent: InlineHPDAgentSubAgentResultSubmittedEventParent;
  report: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentTextDeltaEvent {
  type: "TEXT_DELTA";
  text: string;
  messageId: string;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentTextMessageEndEvent {
  type: "TEXT_MESSAGE_END";
  messageId: string;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentTextMessageStartEvent {
  type: "TEXT_MESSAGE_START";
  messageId: string;
  role: string;
  source?: number | null;
  visibility?: number | null;
  persistence?: number | null;
  authorName?: string | null;
  createdAt?: string | null;
  clientInputId?: string | null;
  additionalProperties?: unknown;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadCreatedEvent {
  type: "THREAD_CREATED";
  name?: string | null;
  description?: string | null;
  tags?: Array<string> | null;
  threadMetadata?: unknown;
  createdAt: string;
  parentThread?: InlineHPDAgentThreadCreatedEventParentThread | null;
  forkedFrom?: string | null;
  forkedAtMessageId?: string | null;
  forkedAtMessageIndex?: number | null;
  childThreads?: Array<string> | null;
  ancestors?: Record<string, string> | null;
  preparation?: InlineHPDAgentThreadCreatedEventPreparation | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadExecutionFinishedEvent {
  type: "THREAD_EXECUTION_FINISHED";
  threadExecutionId: string;
  agentId: string;
  outcome: "Succeeded" | "Failed" | "Cancelled";
  finishedAt: string;
  error?: InlineHPDAgentThreadExecutionFinishedEventError | null;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadExecutionStartedEvent {
  type: "THREAD_EXECUTION_STARTED";
  threadExecutionId: string;
  agentId: string;
  startedAt: string;
  inputs?: Array<InlineHPDAgentThreadExecutionStartedEventInputsItem> | null;
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadForkOperationChangedEvent {
  type: "THREAD_FORK_OPERATION_CHANGED";
  operation: InlineHPDAgentThreadForkOperationChangedEventOperation;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadHistoryCompactionCheckpointEvent {
  type: "THREAD_HISTORY_COMPACTION_CHECKPOINT";
  compactionId: string;
  point: InlineHPDAgentThreadHistoryCompactionCheckpointEventPoint;
  preservation: InlineHPDAgentThreadHistoryCompactionCheckpointEventPreservation;
  compactedMessageIds: Array<string>;
  preservedMessageIds: Array<string>;
  carriedUserMessageSourceIds: Array<string>;
  afterPointMessageIds: Array<string>;
  replacementMessages: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItem>;
  strategy: InlineHPDAgentThreadHistoryCompactionCheckpointEventStrategy;
  compactedAt: string;
  summarizer?: InlineHPDAgentThreadHistoryCompactionCheckpointEventSummarizer | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadMessageReplacedEvent {
  type: "THREAD_MESSAGE_REPLACED";
  messageId: string;
  replacement: InlineHPDAgentThreadMessageReplacedEventReplacement;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadMiddlewareStateCommittedEvent {
  type: "THREAD_MIDDLEWARE_STATE_COMMITTED";
  state: Record<string, string>;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentThreadUpdatedEvent {
  type: "THREAD_UPDATED";
  name?: string | null;
  description?: string | null;
  tags?: Array<string> | null;
  threadMetadata?: unknown;
  parentThread?: InlineHPDAgentThreadUpdatedEventParentThread | null;
  forkedFrom?: string | null;
  forkedAtMessageId?: string | null;
  forkedAtMessageIndex?: number | null;
  childThreads?: Array<string> | null;
  ancestors?: Record<string, string> | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolBodyOperationCommittedFailureEvent {
  type: "TOOL_BODY_OPERATION_COMMITTED_FAILURE";
  kind?: number | null;
  invocation: InlineHPDAgentToolBodyOperationCommittedFailureEventInvocation;
  committedOperation: InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperation;
  errorMessage: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolCallArgsEvent {
  type: "TOOL_CALL_ARGS";
  callId: string;
  argsJson: string;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolCallEndEvent {
  type: "TOOL_CALL_END";
  callId: string;
  messageId: string;
  name: string;
  argsJson: string;
  messageTurnId?: string | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolCallResultEvent {
  type: "TOOL_CALL_RESULT";
  callId: string;
  result: InlineHPDAgentToolCallResultEventResult;
  toolHarnessName?: string | null;
  callType?: "Function" | "Skill" | "SubAgent" | "Workflow" | "McpServer" | "OpenApi" | null;
  name?: string | null;
  messageTurnId?: string | null;
  kind?: number | null;
  messageId?: string | null;
  disposition: "Success" | "InvalidInput" | "UnknownTarget" | "Denied" | "ShortCircuited" | "Failed" | "Interrupted" | "Cancelled" | "TimedOut" | "BackgroundAccepted" | "OutputToolTerminated" | "EffectUnknown";
  dispositionReasonCode?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolCallStartEvent {
  type: "TOOL_CALL_START";
  callId: string;
  name: string;
  messageId: string;
  toolHarnessName?: string | null;
  callType?: "Function" | "Skill" | "SubAgent" | "Workflow" | "McpServer" | "OpenApi" | null;
  messageTurnId?: string | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolOutputProjectedEvent {
  type: "TOOL_OUTPUT_PROJECTED";
  functionName?: string | null;
  callId: string;
  contentId: string;
  contentKind: string;
  partCount: number;
  bytesRetained: number;
  storageCapability: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentToolOutputProjectionFailedEvent {
  type: "TOOL_OUTPUT_PROJECTION_FAILED";
  functionName?: string | null;
  callId: string;
  partName?: string | null;
  code: string;
  errorMessage: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentTotalErrorThresholdExceededEvent {
  type: "TOTAL_ERROR_THRESHOLD_EXCEEDED";
  agentName: string;
  totalErrorCount: number;
  maxTotalErrors: number;
  iteration: number;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentUserAudioTranscriptCompletedEvent {
  type: "USER_AUDIO_TRANSCRIPT_COMPLETED";
  text: string;
  messageId: string;
  providerItemId?: string | null;
  contentIndex?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentUserAudioTranscriptDeltaEvent {
  type: "USER_AUDIO_TRANSCRIPT_DELTA";
  text: string;
  messageId: string;
  providerItemId?: string | null;
  contentIndex?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentUserAudioTranscriptFailedEvent {
  type: "USER_AUDIO_TRANSCRIPT_FAILED";
  messageId: string;
  errorMessage: string;
  providerItemId?: string | null;
  contentIndex?: number | null;
  error?: InlineHPDAgentUserAudioTranscriptFailedEventError | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentUserMessageEvent {
  type: "USER_MESSAGE";
  text: string;
  messageId: string;
  authorName?: string | null;
  authorId?: string | null;
  messageTurnId?: string | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentUserMessagesInputEvent {
  type: "USER_MESSAGES_INPUT";
  messages?: Array<InlineHPDAgentUserMessagesInputEventMessagesItem> | null;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentUserQuestionRequestEvent {
  type: "USER_QUESTION_REQUEST";
  requestId: string;
  sourceName: string;
  questions: Array<InlineHPDAgentUserQuestionRequestEventQuestionsItem>;
  channel?: number | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HarnessRunOverride {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface HttpValidationProblemDetails {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface ImageHandlingConfig {
  options?: ImageMiddlewareOptions | null;
}

export interface ImageMiddlewareOptions {
  processingStrategy?: string | null;
}

export interface InlineAgentSecuritySettingsPermissionOverridesItem {
  selector: InlineAgentSecuritySettingsPermissionOverridesItemSelector;
  requiresPermission: boolean;
}

export interface InlineAgentSecuritySettingsPermissionOverridesItemSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlineAgentSecuritySettingsSandbox {
  escape?: "ask" | "deny" | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1 {
  clientToolHarnesses?: Array<InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItem> | null;
  expandedContainers?: Array<string> | null;
  hiddenTools?: Array<string> | null;
  context?: Array<InlineAgentToolsSettingsClientInputAnyOf1ContextItem> | null;
  state?: unknown;
  metadata?: unknown;
  resetClientState?: boolean | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItem>;
  skills?: Array<InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineAgentToolsSettingsClientInputAnyOf1ContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineClientsSettingsChat {
  provider?: null | InlineClientsSettingsChatProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineClientsSettingsChatReasoningAnyOf1;
}

export interface InlineClientsSettingsChatProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsChatProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsChatReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineClientsSettingsDecision {
  provider?: null | InlineClientsSettingsDecisionProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineClientsSettingsDecisionProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsDecisionProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsEmbeddings {
  provider?: null | InlineClientsSettingsEmbeddingsProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  dimensions?: number | null;
}

export interface InlineClientsSettingsEmbeddingsProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsEmbeddingsProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsEndOfTurn {
  provider?: null | InlineClientsSettingsEndOfTurnProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineClientsSettingsEndOfTurnProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsEndOfTurnProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsHostedFiles {
  provider?: null | InlineClientsSettingsHostedFilesProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  scope?: string | null;
  purpose?: string | null;
  limit?: number | null;
}

export interface InlineClientsSettingsHostedFilesProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsHostedFilesProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsImageGeneration {
  provider?: null | InlineClientsSettingsImageGenerationProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  count?: number | null;
  imageSize?: null | InlineClientsSettingsImageGenerationImageSizeAnyOf1;
  mediaType?: string | null;
  streamingCount?: number | null;
}

export interface InlineClientsSettingsImageGenerationImageSizeAnyOf1 {
  width?: number | null;
  height?: number | null;
}

export interface InlineClientsSettingsImageGenerationProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsImageGenerationProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsModelCatalog {
  provider?: null | InlineClientsSettingsModelCatalogProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineClientsSettingsModelCatalogProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsModelCatalogProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsRealtime {
  provider?: null | InlineClientsSettingsRealtimeProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  outputAudioFormat?: null | InlineClientsSettingsRealtimeOutputAudioFormatAnyOf1;
  voice?: string | null;
  maxOutputTokens?: number | null;
  outputModalities?: Array<string> | null;
  transcription?: null | InlineClientsSettingsRealtimeTranscriptionAnyOf1;
}

export interface InlineClientsSettingsRealtimeOutputAudioFormatAnyOf1 {
  mediaType?: string | null;
  sampleRate?: number | null;
}

export interface InlineClientsSettingsRealtimeProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsRealtimeProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsRealtimeTranscriptionAnyOf1 {
  modelName?: string | null;
  speechLanguage?: string | null;
  prompt?: string | null;
}

export interface InlineClientsSettingsSpeechToText {
  provider?: null | InlineClientsSettingsSpeechToTextProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  speechLanguage?: string | null;
  speechSampleRate?: number | null;
  textLanguage?: string | null;
}

export interface InlineClientsSettingsSpeechToTextProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsSpeechToTextProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsTextToSpeech {
  provider?: null | InlineClientsSettingsTextToSpeechProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  voiceId?: string | null;
  language?: string | null;
  audioFormat?: string | null;
  speed?: number | null;
  pitch?: number | null;
  volume?: number | null;
}

export interface InlineClientsSettingsTextToSpeechProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsTextToSpeechProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineClientsSettingsVoiceActivity {
  provider?: null | InlineClientsSettingsVoiceActivityProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineClientsSettingsVoiceActivityProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf0 | InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf1 | InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf2 | InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineClientsSettingsVoiceActivityProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineCompactionSettingsAutomaticAnyOf1 {
  trigger: InlineCompactionSettingsAutomaticAnyOf1TriggerAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1TriggerAnyOf1 | InlineCompactionSettingsAutomaticAnyOf1TriggerAnyOf2;
  whenLimitsUnknown?: InlineCompactionSettingsAutomaticAnyOf1WhenLimitsUnknownAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1WhenLimitsUnknownAnyOf1 | InlineCompactionSettingsAutomaticAnyOf1WhenLimitsUnknownAnyOf2 | null;
  target?: InlineCompactionSettingsAutomaticAnyOf1TargetAnyOf0 | null;
  compaction: InlineCompactionSettingsAutomaticAnyOf1Compaction;
  continuation?: number | null;
  onFailure?: number | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1Compaction {
  point: InlineCompactionSettingsAutomaticAnyOf1CompactionPointAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1CompactionPointAnyOf1 | InlineCompactionSettingsAutomaticAnyOf1CompactionPointAnyOf2;
  preservation?: InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf1 | InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf2 | null;
  toolResults?: InlineCompactionSettingsAutomaticAnyOf1CompactionToolResults | null;
  strategy: InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1Evidence | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1CompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineCompactionSettingsAutomaticAnyOf1TargetAnyOf0 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1TriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1TriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1TriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1WhenLimitsUnknownAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1WhenLimitsUnknownAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineCompactionSettingsAutomaticAnyOf1WhenLimitsUnknownAnyOf2 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1 {
  point: InlineCompactionSettingsForkCompactionAnyOf1PointAnyOf0 | InlineCompactionSettingsForkCompactionAnyOf1PointAnyOf1 | InlineCompactionSettingsForkCompactionAnyOf1PointAnyOf2;
  preservation?: InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf0 | InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf1 | InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf2 | null;
  toolResults?: InlineCompactionSettingsForkCompactionAnyOf1ToolResults | null;
  strategy: InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf0 | InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf0 | InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf1;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1Evidence | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1Summarizer {
  provider?: null | InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineCompactionSettingsForkCompactionAnyOf1StrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineCompactionSettingsForkCompactionAnyOf1ToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineGoalSettingsPolicies {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
  fork?: string | null;
}

export interface InlineHPDAgentAgentNotificationInputEventNotificationsItem {
  notificationId: string;
  source: InlineHPDAgentAgentNotificationInputEventNotificationsItemSourceAnyOf0 | InlineHPDAgentAgentNotificationInputEventNotificationsItemSourceAnyOf1 | InlineHPDAgentAgentNotificationInputEventNotificationsItemSourceAnyOf2;
  summary?: string | null;
  result?: InlineHPDAgentAgentNotificationInputEventNotificationsItemResult | null;
  delivery?: InlineHPDAgentAgentNotificationInputEventNotificationsItemDelivery | null;
}

export interface InlineHPDAgentAgentNotificationInputEventNotificationsItemDelivery {
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
  coalesce?: boolean | null;
  final?: boolean | null;
  whenIdle?: number | null;
}

export interface InlineHPDAgentAgentNotificationInputEventNotificationsItemResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineHPDAgentAgentNotificationInputEventNotificationsItemSourceAnyOf0 {
  source?: "operation" | null;
  operationId: string;
  name: string;
  status: string;
}

export interface InlineHPDAgentAgentNotificationInputEventNotificationsItemSourceAnyOf1 {
  source?: "harness" | null;
  harness: string;
  topic: string;
}

export interface InlineHPDAgentAgentNotificationInputEventNotificationsItemSourceAnyOf2 {
  source?: "environment" | null;
  partKind: string;
  partName: string;
}

export interface InlineHPDAgentAgentNotificationQueuedEventNotification {
  notificationId: string;
  source: InlineHPDAgentAgentNotificationQueuedEventNotificationSourceAnyOf0 | InlineHPDAgentAgentNotificationQueuedEventNotificationSourceAnyOf1 | InlineHPDAgentAgentNotificationQueuedEventNotificationSourceAnyOf2;
  summary?: string | null;
  result?: InlineHPDAgentAgentNotificationQueuedEventNotificationResult | null;
  delivery?: InlineHPDAgentAgentNotificationQueuedEventNotificationDelivery | null;
}

export interface InlineHPDAgentAgentNotificationQueuedEventNotificationDelivery {
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
  coalesce?: boolean | null;
  final?: boolean | null;
  whenIdle?: number | null;
}

export interface InlineHPDAgentAgentNotificationQueuedEventNotificationResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineHPDAgentAgentNotificationQueuedEventNotificationSourceAnyOf0 {
  source?: "operation" | null;
  operationId: string;
  name: string;
  status: string;
}

export interface InlineHPDAgentAgentNotificationQueuedEventNotificationSourceAnyOf1 {
  source?: "harness" | null;
  harness: string;
  topic: string;
}

export interface InlineHPDAgentAgentNotificationQueuedEventNotificationSourceAnyOf2 {
  source?: "environment" | null;
  partKind: string;
  partName: string;
}

export interface InlineHPDAgentAgentNotificationSuppressedEventSourceAnyOf0 {
  source?: "operation" | null;
  operationId: string;
  name: string;
  status: string;
}

export interface InlineHPDAgentAgentNotificationSuppressedEventSourceAnyOf1 {
  source?: "harness" | null;
  harness: string;
  topic: string;
}

export interface InlineHPDAgentAgentNotificationSuppressedEventSourceAnyOf2 {
  source?: "environment" | null;
  partKind: string;
  partName: string;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperation {
  operationId: string;
  providerOperationId?: string | null;
  sourceKind: number;
  name: string;
  address: InlineHPDAgentAgentOperationRegisteredEventOperationAddress;
  originatingThreadExecutionId?: string | null;
  invocation?: InlineHPDAgentAgentOperationRegisteredEventOperationInvocation | null;
  providerStatus: number;
  observationStatus: number;
  control: InlineHPDAgentAgentOperationRegisteredEventOperationControl;
  notification: InlineHPDAgentAgentOperationRegisteredEventOperationNotification;
  registeredAt: string;
  startedAt?: string | null;
  updatedAt: string;
  finishedAt?: string | null;
  completion?: InlineHPDAgentAgentOperationRegisteredEventOperationCompletion | null;
  failure?: InlineHPDAgentAgentOperationRegisteredEventOperationFailure | null;
  recovery?: InlineHPDAgentAgentOperationRegisteredEventOperationRecovery | null;
  version: number;
  metadata?: Record<string, string> | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationAddress {
  agentId: string;
  thread: InlineHPDAgentAgentOperationRegisteredEventOperationAddressThread;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationAddressThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationCompletion {
  summary?: string | null;
  artifactReferences?: Array<string> | null;
  resultPayload?: InlineHPDAgentAgentOperationRegisteredEventOperationCompletionResultPayload | null;
  alreadyAnswered?: boolean | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationCompletionResultPayload {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationControl {
  handleId?: string | null;
  kind: number;
  capabilities: number;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationFailure {
  code: string;
  message: string;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationInvocation {
  agentName: string;
  callId: string;
  functionName: string;
  agentId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  traceId?: string | null;
  threadExecutionId?: string | null;
  invocation?: InlineHPDAgentAgentOperationRegisteredEventOperationInvocationInvocation | null;
  toolCallIndex?: number | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationInvocationInvocation {
  callId: string;
  functionName?: string | null;
  toolCallIndex: number;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationRecovery {
  kind: string;
  protectedReference: string;
}

export interface InlineHPDAgentAgentOperationTombstonedEventTombstone {
  operationId: string;
  address: InlineHPDAgentAgentOperationTombstonedEventTombstoneAddress;
  providerDeduplicationKeys: Array<string>;
  providerStatus: number;
  finishedAt: string;
  finalVersion: number;
}

export interface InlineHPDAgentAgentOperationTombstonedEventTombstoneAddress {
  agentId: string;
  thread: InlineHPDAgentAgentOperationTombstonedEventTombstoneAddressThread;
}

export interface InlineHPDAgentAgentOperationTombstonedEventTombstoneAddressThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperation {
  operationId: string;
  providerOperationId?: string | null;
  sourceKind: number;
  name: string;
  address: InlineHPDAgentAgentOperationTransitionedEventOperationAddress;
  originatingThreadExecutionId?: string | null;
  invocation?: InlineHPDAgentAgentOperationTransitionedEventOperationInvocation | null;
  providerStatus: number;
  observationStatus: number;
  control: InlineHPDAgentAgentOperationTransitionedEventOperationControl;
  notification: InlineHPDAgentAgentOperationTransitionedEventOperationNotification;
  registeredAt: string;
  startedAt?: string | null;
  updatedAt: string;
  finishedAt?: string | null;
  completion?: InlineHPDAgentAgentOperationTransitionedEventOperationCompletion | null;
  failure?: InlineHPDAgentAgentOperationTransitionedEventOperationFailure | null;
  recovery?: InlineHPDAgentAgentOperationTransitionedEventOperationRecovery | null;
  version: number;
  metadata?: Record<string, string> | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationAddress {
  agentId: string;
  thread: InlineHPDAgentAgentOperationTransitionedEventOperationAddressThread;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationAddressThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationCompletion {
  summary?: string | null;
  artifactReferences?: Array<string> | null;
  resultPayload?: InlineHPDAgentAgentOperationTransitionedEventOperationCompletionResultPayload | null;
  alreadyAnswered?: boolean | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationCompletionResultPayload {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationControl {
  handleId?: string | null;
  kind: number;
  capabilities: number;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationFailure {
  code: string;
  message: string;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationInvocation {
  agentName: string;
  callId: string;
  functionName: string;
  agentId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  traceId?: string | null;
  threadExecutionId?: string | null;
  invocation?: InlineHPDAgentAgentOperationTransitionedEventOperationInvocationInvocation | null;
  toolCallIndex?: number | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationInvocationInvocation {
  callId: string;
  functionName?: string | null;
  toolCallIndex: number;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationRecovery {
  kind: string;
  protectedReference: string;
}

export interface InlineHPDAgentAgentTurnCapabilitiesPinnedEventIdentity {
  agentEpoch: number;
  overlayRevision: string;
  effectiveSnapshotId: string;
  sourceRevisions: Array<InlineHPDAgentAgentTurnCapabilitiesPinnedEventIdentitySourceRevisionsItem>;
}

export interface InlineHPDAgentAgentTurnCapabilitiesPinnedEventIdentitySourceRevisionsItem {
  sourceId: string;
  revision: number;
}

export interface InlineHPDAgentAgentTurnFinishedEventAnchor {
  messageCount: number;
  messagePrefixFingerprint: string;
  instructionsFingerprint: string;
  instructionsEstimate: number;
  toolSetFingerprint: string;
  toolSchemaEstimate: number;
  estimatorVersion: string;
  providerKey: string;
  modelId: string;
}

export interface InlineHPDAgentAgentTurnFinishedEventUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentation {
  injectToolHarnesses?: Array<InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItem> | null;
  removeToolHarnesses?: Array<string> | null;
  expandToolHarnesses?: Array<string> | null;
  collapseToolHarnesses?: Array<string> | null;
  hideTools?: Array<string> | null;
  showTools?: Array<string> | null;
  addContext?: Array<InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationAddContextItem> | null;
  removeContext?: Array<string> | null;
  updateState?: unknown;
  patchState?: unknown;
  hasChanges?: boolean | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationAddContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItem {
  name: string;
  description?: string | null;
  tools: Array<InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItem>;
  skills?: Array<InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventError {
  kind: string;
  message: string;
  retryable?: boolean | null;
  details?: Array<unknown> | null;
  currentContext?: InlineHPDAgentClientToolsClientToolInvokeOutcomeEventErrorCurrentContext | null;
  metadata?: unknown;
}

export interface InlineHPDAgentClientToolsClientToolInvokeOutcomeEventErrorCurrentContext {
  workspaceId?: string | null;
  documentId?: string | null;
  documentName?: string | null;
  pageId?: string | null;
  fileId?: string | null;
  projectId?: string | null;
  sceneId?: string | null;
  activeView?: string | null;
  selectionSummary?: string | null;
  appStateVersion?: string | null;
  metadata?: unknown;
}

export interface InlineHPDAgentClientToolsClientToolInvokeRequestEventArguments {
}

export interface InlineHPDAgentClientToolsClientToolInvokeRequestEventTarget {
  responderId?: string | null;
  responderGroup?: string | null;
  requiredCapabilities?: Array<string> | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentation {
  injectToolHarnesses?: Array<InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItem> | null;
  removeToolHarnesses?: Array<string> | null;
  expandToolHarnesses?: Array<string> | null;
  collapseToolHarnesses?: Array<string> | null;
  hideTools?: Array<string> | null;
  showTools?: Array<string> | null;
  addContext?: Array<InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationAddContextItem> | null;
  removeContext?: Array<string> | null;
  updateState?: unknown;
  patchState?: unknown;
  hasChanges?: boolean | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationAddContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItem>;
  skills?: Array<InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineHPDAgentClientToolsClientToolOperationOutcomeEventAugmentationInjectToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineHPDAgentCompactThreadInputEventRequest {
  compaction: InlineHPDAgentCompactThreadInputEventRequestCompaction;
  continuation?: number | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompaction {
  point: InlineHPDAgentCompactThreadInputEventRequestCompactionPointAnyOf0 | InlineHPDAgentCompactThreadInputEventRequestCompactionPointAnyOf1 | InlineHPDAgentCompactThreadInputEventRequestCompactionPointAnyOf2;
  preservation?: InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf0 | InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf1 | InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf2 | null;
  toolResults?: InlineHPDAgentCompactThreadInputEventRequestCompactionToolResults | null;
  strategy: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf0 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf2LimitAnyOf0 | InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineHPDAgentCompactionEventMeasurementAfter {
  tokens: number;
  confidence: "anchored" | "counted" | "estimated" | "conservative";
}

export interface InlineHPDAgentCompactionEventMeasurementBefore {
  tokens: number;
  confidence: "anchored" | "counted" | "estimated" | "conservative";
}

export interface InlineHPDAgentCompactionEventSummarizer {
  provider?: string | null;
  backend?: string | null;
  model?: string | null;
  responseModel?: string | null;
  promptRevision: string;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf10AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf10AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf10AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf10AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf11AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf11AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf11AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf11AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf12AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf12AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf12AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf12AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf13AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf13AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf13AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf13AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17OutputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19OutputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20InputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21OutputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23OutputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20InputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf22 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf5AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf5AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf5AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf5AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf6AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf6AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf6AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf6AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf7AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf7AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf7AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf7AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf8AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf8AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf8AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf8AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentContentAddedEventContentAnyOf9Details;
  annotations?: Array<InlineHPDAgentContentAddedEventContentAnyOf9AnnotationsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf9AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf9AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentContentAddedEventContentAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentContentAddedEventContentAnyOf9AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentFunctionInvocationAuditedEventInvocation {
  functionName: string;
  callId: string;
  action?: string | null;
  requestedMode?: unknown;
  resolvedMode: "synchronous" | "background";
  policy: unknown;
  handling: number;
  ingressProvenance: number;
}

export interface InlineHPDAgentGoalsGoalAwaitingInputEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalAwaitingInputEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalAwaitingInputEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalAwaitingInputEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalAwaitingInputEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalAwaitingInputEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalAwaitingInputEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalAwaitingInputEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalAwaitingInputEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalAwaitingInputEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalAwaitingInputEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalBlockedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalBlockedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalBlockedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalBlockedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalBlockedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalBlockedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalBlockedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerRejectedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalBlockerRejectedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalBlockerRejectedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalBlockerRejectedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalBlockerRejectedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerRejectedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerRejectedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalBlockerRejectedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalBlockerRejectedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalBlockerRejectedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerRejectedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerReportedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalBlockerReportedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalBlockerReportedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalBlockerReportedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalBlockerReportedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerReportedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerReportedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalBlockerReportedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalBlockerReportedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalBlockerReportedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalBlockerReportedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalClearedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalClearedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalClearedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalClearedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalClearedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalClearedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalClearedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalClearedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalClearedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalClearedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalClearedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventAcceptedProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalCompletedEventAcceptedProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventAcceptedProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalCompletedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalCompletedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalCompletedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalCompletedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalCompletedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalCompletedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionProposedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalCompletionProposedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalCompletionProposedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalCompletionProposedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalCompletionProposedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionProposedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionProposedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalCompletionProposedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalCompletionProposedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalCompletionProposedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionProposedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionRejectedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalCompletionRejectedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalCompletionRejectedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalCompletionRejectedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalCompletionRejectedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionRejectedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionRejectedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalCompletionRejectedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalCompletionRejectedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalCompletionRejectedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalCompletionRejectedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationScheduledEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalContinuationScheduledEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalContinuationScheduledEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalContinuationScheduledEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalContinuationScheduledEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationScheduledEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationScheduledEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalContinuationScheduledEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalContinuationScheduledEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalContinuationScheduledEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationScheduledEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationSkippedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalContinuationSkippedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalContinuationSkippedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalContinuationSkippedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalContinuationSkippedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationSkippedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationSkippedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalContinuationSkippedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalContinuationSkippedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalContinuationSkippedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationSkippedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationStartedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalContinuationStartedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalContinuationStartedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalContinuationStartedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalContinuationStartedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationStartedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationStartedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalContinuationStartedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalContinuationStartedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalContinuationStartedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalContinuationStartedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalEditedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalEditedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalEditedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalEditedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalEditedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalEditedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalEditedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalEditedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalEditedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalEditedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalEditedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalFaultedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalFaultedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalFaultedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalFaultedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalFaultedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalFaultedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalFaultedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalFaultedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalFaultedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalFaultedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalFaultedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalPausedEventCancellation {
  cause: "Unknown" | "Caller" | "Explicit" | "RuntimeShutdown" | "Middleware";
  reason?: string | null;
  source: string;
}

export interface InlineHPDAgentGoalsGoalPausedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalPausedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalPausedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalPausedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalPausedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalPausedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalPausedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalPausedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalPausedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalPausedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalPausedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalProgressAccountedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalProgressAccountedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalProgressAccountedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalProgressAccountedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalProgressAccountedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalProgressAccountedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalProgressAccountedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalProgressAccountedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalProgressAccountedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalProgressAccountedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalProgressAccountedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalResumedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalResumedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalResumedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalResumedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalResumedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalResumedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalResumedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalResumedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalResumedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalResumedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalResumedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalStartedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalStartedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalStartedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalStartedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalStartedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalStartedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalStartedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalStartedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalStartedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalStartedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalStartedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalUpdatedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalUpdatedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalUpdatedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalUpdatedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalUpdatedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalUpdatedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalUpdatedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalUpdatedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalUpdatedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalUpdatedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalUpdatedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentGoalsGoalUsageLimitedEventGoal {
  goalId: string;
  objective: string;
  status: "active" | "paused" | "awaitingInput" | "completed" | "blocked" | "usageLimited" | "faulted";
  revision?: number | null;
  continuationGeneration?: number | null;
  continuation?: InlineHPDAgentGoalsGoalUsageLimitedEventGoalContinuation | null;
  accounting?: InlineHPDAgentGoalsGoalUsageLimitedEventGoalAccounting | null;
  consecutiveNoProgressExecutions?: number | null;
  completionProposal?: InlineHPDAgentGoalsGoalUsageLimitedEventGoalCompletionProposal | null;
  blocker?: InlineHPDAgentGoalsGoalUsageLimitedEventGoalBlocker | null;
  createdAt?: string | null;
  updatedAt?: string | null;
}

export interface InlineHPDAgentGoalsGoalUsageLimitedEventGoalAccounting {
  tokensUsed?: number | null;
  usageQuality?: "exact" | "partial" | "unavailable" | null;
  executionTime?: string | null;
  executionCount?: number | null;
  lastAccountedExecutionId?: string | null;
  lastAccountedMessageTurnId?: string | null;
}

export interface InlineHPDAgentGoalsGoalUsageLimitedEventGoalBlocker {
  category: "userDecision" | "authority" | "missingArtifact" | "conflictingRequirements" | "externalSystem" | "environment";
  fingerprint: string;
  description: string;
  requiredChange: string;
  evidence: Array<string>;
  consecutiveExecutions: number;
  firstObservedAt: string;
  lastObservedAt: string;
  lastExecutionId: string;
  lastExecutionOrdinal: number;
}

export interface InlineHPDAgentGoalsGoalUsageLimitedEventGoalCompletionProposal {
  summary: string;
  evidence: Array<InlineHPDAgentGoalsGoalUsageLimitedEventGoalCompletionProposalEvidenceItem>;
  proposedAt: string;
  executionId: string;
  remainingWork?: Array<string> | null;
}

export interface InlineHPDAgentGoalsGoalUsageLimitedEventGoalCompletionProposalEvidenceItem {
  kind: string;
  description: string;
  reference?: string | null;
}

export interface InlineHPDAgentGoalsGoalUsageLimitedEventGoalContinuation {
  generation: number;
  expectedRevision: number;
  reservedAt: string;
  sourceExecutionId: string;
  activationOwner?: string | null;
}

export interface InlineHPDAgentMessageTurnErrorEventCancellation {
  cause: "Unknown" | "Caller" | "Explicit" | "RuntimeShutdown" | "Middleware";
  reason?: string | null;
  source: string;
}

export interface InlineHPDAgentMessageTurnErrorEventClientSetup {
  schemaVersion?: string | null;
  code: string;
  message: string;
  family?: number | null;
  providerKey?: string | null;
  backendKey?: string | null;
  modelName?: string | null;
  path?: string | null;
  guidance?: string | null;
  expectedType?: string | null;
  actualType?: string | null;
  issues?: Array<InlineHPDAgentMessageTurnErrorEventClientSetupIssuesItem> | null;
}

export interface InlineHPDAgentMessageTurnErrorEventClientSetupIssuesItem {
  code: string;
  path: string;
  message: string;
  guidance?: string | null;
}

export interface InlineHPDAgentMessageTurnErrorEventUsage {
  operations: Array<InlineHPDAgentMessageTurnErrorEventUsageOperationsItem>;
}

export interface InlineHPDAgentMessageTurnErrorEventUsageOperationsItem {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  providerAttemptId: string;
  providerRequestId?: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage?: InlineHPDAgentMessageTurnErrorEventUsageOperationsItemUsage | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseId?: string | null;
}

export interface InlineHPDAgentMessageTurnErrorEventUsageOperationsItemUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentMessageTurnFinishedEventUsage {
  operations: Array<InlineHPDAgentMessageTurnFinishedEventUsageOperationsItem>;
}

export interface InlineHPDAgentMessageTurnFinishedEventUsageOperationsItem {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  providerAttemptId: string;
  providerRequestId?: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage?: InlineHPDAgentMessageTurnFinishedEventUsageOperationsItemUsage | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseId?: string | null;
}

export interface InlineHPDAgentMessageTurnFinishedEventUsageOperationsItemUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentMessageTurnStartedEventEnvironment {
  name?: string | null;
  sandbox?: string | null;
  files?: unknown;
  commands?: boolean | null;
  desktop?: unknown;
  services?: Array<string> | null;
  internet?: "inherit" | "blocked" | null;
}

export interface InlineHPDAgentMessageTurnStartedEventPlace {
  environment: string;
  sandbox?: string | null;
}

export interface InlineHPDAgentMessageTurnStartedEventSecurity {
  approval?: "reviewProtectedActions" | "autoApprove" | null;
  sandbox?: InlineHPDAgentMessageTurnStartedEventSecuritySandbox | null;
  permissionOverrides?: Array<InlineHPDAgentMessageTurnStartedEventSecurityPermissionOverridesItem> | null;
}

export interface InlineHPDAgentMessageTurnStartedEventSecurityPermissionOverridesItem {
  selector: InlineHPDAgentMessageTurnStartedEventSecurityPermissionOverridesItemSelector;
  requiresPermission: boolean;
}

export interface InlineHPDAgentMessageTurnStartedEventSecurityPermissionOverridesItemSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlineHPDAgentMessageTurnStartedEventSecuritySandbox {
  escape?: "ask" | "deny" | null;
}

export interface InlineHPDAgentMiddlewareStateChangedEventChangesItem {
  key: string;
  type: string;
  propertyName: string;
  scope: number;
  persistent: boolean;
  version: number;
  changeType: string;
  before?: unknown;
  after?: unknown;
  error?: string | null;
  redacted: boolean;
}

export interface InlineHPDAgentMiddlewareStateSnapshotEventStatesItem {
  key: string;
  type: string;
  propertyName: string;
  scope: number;
  persistent: boolean;
  version: number;
  json?: unknown;
  error?: string | null;
  redacted: boolean;
}

export interface InlineHPDAgentParentQuestionRequestEventParent {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentParentQuestionRequestEventQuestionsItem {
  id: string;
  text: string;
  header?: string | null;
  options?: Array<InlineHPDAgentParentQuestionRequestEventQuestionsItemOptionsItem> | null;
  multiple?: boolean | null;
  recommendedOptionId?: string | null;
}

export interface InlineHPDAgentParentQuestionRequestEventQuestionsItemOptionsItem {
  id: string;
  label: string;
  description?: string | null;
}

export interface InlineHPDAgentPermissionRequestEventChoicesItem {
  id: string;
  label: string;
  kind: "Allow" | "Deny" | "Feedback";
  deniedBehavior?: number | null;
}

export interface InlineHPDAgentPermissionRequestEventEvidence {
  kind: string;
  schemaVersion: string;
  payload: unknown;
}

export interface InlineHPDAgentPermissionRequestEventInvocation {
  mode: "synchronous" | "background";
  inputContractKind: "HpdOwned" | "ExternalOwned" | "ProjectedSpecification";
  validation: "None" | "HpdCanonical" | "StructuralOnly";
  ingressProvenance: "Original" | "Canonicalized";
}

export interface InlineHPDAgentPermissionRequestEventPermissionResource {
  value: string;
  displayName: string;
}

export interface InlineHPDAgentPermissionResolvedEventPermissionResource {
  value: string;
  displayName: string;
}

export interface InlineHPDAgentPlanUpdatedEventPlan {
  id?: string | null;
  goal?: string | null;
  steps?: Array<InlineHPDAgentPlanUpdatedEventPlanStepsItem> | null;
  createdAt?: string | null;
  contextNotes?: Array<string> | null;
  isComplete?: boolean | null;
  completedAt?: string | null;
}

export interface InlineHPDAgentPlanUpdatedEventPlanStepsItem {
  id?: string | null;
  description?: string | null;
  status?: number | null;
  notes?: string | null;
  lastUpdated?: string | null;
}

export interface InlineHPDAgentProviderOperationUsageEventUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentProviderValuationObservationEventObservationAnyOf0 {
  $type?: "provider_reported_monetary" | null;
  amount: number;
  currency: string;
  providerKey: string;
  responseId?: string | null;
  nativeField: string;
}

export interface InlineHPDAgentQuestionResponseEventAnswersItem {
  questionId: string;
  selectedOptionIds: Array<string>;
  customText?: string | null;
  notes?: string | null;
}

export interface InlineHPDAgentSkillActivatedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillActivationFailedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillActivationStartedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillResourceReadCompletedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillResourceReadFailedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillResourceReadStartedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillScriptCompletedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillScriptFailedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillScriptStartedEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSkillScriptTimedOutEventCapabilityId {
  value: string;
}

export interface InlineHPDAgentSubAgentChildRegisteredEventChild {
  localId: InlineHPDAgentSubAgentChildRegisteredEventChildLocalId;
  roleName: string;
  capabilityId: InlineHPDAgentSubAgentChildRegisteredEventChildCapabilityId;
  agentId: string;
  childThread: InlineHPDAgentSubAgentChildRegisteredEventChildChildThread;
  creationContext: number;
  invocationId: string;
  parentToolCallId: string;
  createdAt: string;
}

export interface InlineHPDAgentSubAgentChildRegisteredEventChildCapabilityId {
  value: string;
}

export interface InlineHPDAgentSubAgentChildRegisteredEventChildChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentChildRegisteredEventChildLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentContextReceivedEventSource {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentContextReceivedEventSourceCursor {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecord {
  key: InlineHPDAgentSubAgentCreationAdvancedEventRecordKey;
  request: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequest;
  localId: InlineHPDAgentSubAgentCreationAdvancedEventRecordLocalId;
  childThread: InlineHPDAgentSubAgentCreationAdvancedEventRecordChildThread;
  invocationId: string;
  threadExecutionId: string;
  phase: number;
  revision: number;
  createdAt: string;
  terminalStatus?: number | null;
  terminalOutput?: string | null;
  operationId?: string | null;
  error?: InlineHPDAgentSubAgentCreationAdvancedEventRecordError | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordError {
  code: string;
  message: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordKey {
  parent: InlineHPDAgentSubAgentCreationAdvancedEventRecordKeyParent;
  parentToolCallId: string;
  capabilityId: InlineHPDAgentSubAgentCreationAdvancedEventRecordKeyCapabilityId;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordKeyCapabilityId {
  value: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordKeyParent {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequest {
  roleName: string;
  agentId: string;
  context: number;
  contextSourceCursor?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestContextSourceCursor | null;
  inputFingerprint: string;
  handoffCompaction?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompaction | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestContextSourceCursor {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompaction {
  point: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPointAnyOf0 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPointAnyOf1 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPointAnyOf2;
  preservation?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf0 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf1 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf2 | null;
  toolResults?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionToolResults | null;
  strategy: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf0 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf0 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecord {
  key: InlineHPDAgentSubAgentCreationReservedEventRecordKey;
  request: InlineHPDAgentSubAgentCreationReservedEventRecordRequest;
  localId: InlineHPDAgentSubAgentCreationReservedEventRecordLocalId;
  childThread: InlineHPDAgentSubAgentCreationReservedEventRecordChildThread;
  invocationId: string;
  threadExecutionId: string;
  phase: number;
  revision: number;
  createdAt: string;
  terminalStatus?: number | null;
  terminalOutput?: string | null;
  operationId?: string | null;
  error?: InlineHPDAgentSubAgentCreationReservedEventRecordError | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordError {
  code: string;
  message: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordKey {
  parent: InlineHPDAgentSubAgentCreationReservedEventRecordKeyParent;
  parentToolCallId: string;
  capabilityId: InlineHPDAgentSubAgentCreationReservedEventRecordKeyCapabilityId;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordKeyCapabilityId {
  value: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordKeyParent {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequest {
  roleName: string;
  agentId: string;
  context: number;
  contextSourceCursor?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestContextSourceCursor | null;
  inputFingerprint: string;
  handoffCompaction?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompaction | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestContextSourceCursor {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompaction {
  point: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPointAnyOf0 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPointAnyOf1 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPointAnyOf2;
  preservation?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf0 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf1 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf2 | null;
  toolResults?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionToolResults | null;
  strategy: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf0 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf0 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineHPDAgentSubAgentQuestionRaisedEventChild {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentQuestionRaisedEventQuestionsItem {
  id: string;
  text: string;
  header?: string | null;
  options?: Array<InlineHPDAgentSubAgentQuestionRaisedEventQuestionsItemOptionsItem> | null;
  multiple?: boolean | null;
  recommendedOptionId?: string | null;
}

export interface InlineHPDAgentSubAgentQuestionRaisedEventQuestionsItemOptionsItem {
  id: string;
  label: string;
  description?: string | null;
}

export interface InlineHPDAgentSubAgentResultSubmittedEventParent {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadCreatedEventParentThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadCreatedEventPreparation {
  forkId: string;
  source: InlineHPDAgentThreadCreatedEventPreparationSource;
  requestFingerprint: string;
  targetSeedFingerprint?: string | null;
  sourceBoundary?: InlineHPDAgentThreadCreatedEventPreparationSourceBoundary | null;
}

export interface InlineHPDAgentThreadCreatedEventPreparationSource {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadCreatedEventPreparationSourceBoundary {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentThreadExecutionFinishedEventError {
  type: string;
  message: string;
}

export interface InlineHPDAgentThreadExecutionStartedEventInputsItem {
  clientInputId?: string | null;
  authorId?: string | null;
  authorName?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperation {
  forkId: string;
  source: InlineHPDAgentThreadForkOperationChangedEventOperationSource;
  target: InlineHPDAgentThreadForkOperationChangedEventOperationTarget;
  sourceBoundary: InlineHPDAgentThreadForkOperationChangedEventOperationSourceBoundary;
  requestFingerprint: string;
  status: number;
  revision: number;
  targetSeedFingerprint?: string | null;
  error?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationSource {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationSourceBoundary {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationTarget {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventPoint {
  kind: string;
  messageId?: string | null;
  turnId?: string | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventPreservation {
  kind: string;
  count?: number | null;
  tokenBudget?: number | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItem {
  authorName?: string | null;
  createdAt?: string | null;
  role?: unknown;
  contents?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24> | null;
  messageId?: string | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24 {
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9Details;
  annotations?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventStrategy {
  kind: string;
  instructions?: string | null;
  evidence?: InlineHPDAgentThreadHistoryCompactionCheckpointEventStrategyEvidence | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventStrategyEvidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventSummarizer {
  provider?: string | null;
  backend?: string | null;
  model?: string | null;
  responseModel?: string | null;
  promptRevision: string;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacement {
  authorName?: string | null;
  createdAt?: string | null;
  role?: unknown;
  contents?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24> | null;
  messageId?: string | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24 {
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf24AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9Details;
  annotations?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9AnnotationsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentThreadUpdatedEventParentThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperation {
  receipt: InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceipt;
  functionName: string;
  callId: string;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceipt {
  operationId: string;
  providerOperationId?: string | null;
  sourceKind: number;
  name: string;
  address: InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptAddress;
  providerStatus: number;
  observationStatus: number;
  message?: string | null;
  control: InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptControl;
  metadata?: Record<string, string> | null;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptAddress {
  agentId: string;
  thread: InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptAddressThread;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptAddressThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptControl {
  handleId?: string | null;
  kind: number;
  capabilities: number;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventInvocation {
  functionName: string;
  callId: string;
  action?: string | null;
  requestedMode?: unknown;
  resolvedMode: "synchronous" | "background";
  policy: unknown;
  handling: number;
  ingressProvenance: number;
}

export interface InlineHPDAgentToolCallResultEventResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineHPDAgentUserAudioTranscriptFailedEventError {
  code: string;
  message: string;
  category?: number | null;
  isRetryable?: boolean | null;
  statusCode?: number | null;
  errorType?: string | null;
  requestId?: string | null;
  retryAfter?: string | null;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItem {
  authorName?: string | null;
  createdAt?: string | null;
  role?: unknown;
  contents?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24> | null;
  messageId?: string | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf0AnnotationsItemAnyOf1AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24 {
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf24AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9Details;
  annotations?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf1> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0 {
  $type: "citation";
  title?: string | null;
  url?: string | null;
  fileId?: string | null;
  toolName?: string | null;
  snippet?: string | null;
  annotatedRegions?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf0AnnotatedRegionsItem {
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9AnnotationsItemAnyOf1 {
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9Details {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentUserQuestionRequestEventQuestionsItem {
  id: string;
  text: string;
  header?: string | null;
  options?: Array<InlineHPDAgentUserQuestionRequestEventQuestionsItemOptionsItem> | null;
  multiple?: boolean | null;
  recommendedOptionId?: string | null;
}

export interface InlineHPDAgentUserQuestionRequestEventQuestionsItemOptionsItem {
  id: string;
  label: string;
  description?: string | null;
}

export interface InlineMcpServerConfigToolInvocationModePolicies {
}

export interface InlineMiddlewareReferenceOneOf1 {
  name: string;
  config?: Record<string, unknown> | null;
}

export interface InlineSubAgentRunConfigCollectionItem {
  target?: InlineSubAgentRunConfigCollectionItemTargetAnyOf0 | InlineSubAgentRunConfigCollectionItemTargetAnyOf1 | InlineSubAgentRunConfigCollectionItemTargetAnyOf2 | null;
  handoffCompaction?: InlineSubAgentRunConfigCollectionItemHandoffCompaction | null;
  descendantDefaults?: InlineSubAgentRunConfigCollectionItemDescendantDefaults | null;
  clientPropagation?: InlineSubAgentRunConfigCollectionItemClientPropagationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientPropagationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientPropagationAnyOf2 | null;
  clientInheritance?: InlineSubAgentRunConfigCollectionItemClientInheritance | null;
  propagationScopes?: Array<InlineSubAgentRunConfigCollectionItemPropagationScopesItem> | null;
  harnesses?: Array<InlineSubAgentRunConfigCollectionItemHarnessesItem> | null;
  middlewares?: Array<InlineSubAgentRunConfigCollectionItemMiddlewaresItem> | null;
  toolOutputs?: InlineSubAgentRunConfigCollectionItemToolOutputs | null;
  toolInputs?: InlineSubAgentRunConfigCollectionItemToolInputs | null;
  resets?: Array<string> | null;
  allowUserQuestions?: boolean | null;
  enableParentCommunication?: boolean | null;
  security?: InlineSubAgentRunConfigCollectionItemSecurity | null;
  clients?: InlineSubAgentRunConfigCollectionItemClients | null;
  systemInstructions?: InlineSubAgentRunConfigCollectionItemSystemInstructions | null;
  tools?: InlineSubAgentRunConfigCollectionItemTools | null;
  context?: InlineSubAgentRunConfigCollectionItemContext | null;
  streaming?: InlineSubAgentRunConfigCollectionItemStreaming | null;
  uploadStrategy?: number | null;
  voice?: InlineSubAgentRunConfigCollectionItemVoice | null;
  compaction?: InlineSubAgentRunConfigCollectionItemCompaction | null;
  goals?: InlineSubAgentRunConfigCollectionItemGoals | null;
  collapsing?: InlineSubAgentRunConfigCollectionItemCollapsing | null;
  environment?: InlineSubAgentRunConfigCollectionItemEnvironment | null;
  toolGraph?: InlineSubAgentRunConfigCollectionItemToolGraph | null;
  structuredOutput?: InlineSubAgentRunConfigCollectionItemStructuredOutput | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientInheritance {
  chat?: number | null;
  realtime?: number | null;
  imageGeneration?: number | null;
  embeddings?: number | null;
  textToSpeech?: number | null;
  speechToText?: number | null;
  hostedFiles?: number | null;
  voiceActivityDetection?: number | null;
  endOfTurnDetection?: number | null;
  decision?: number | null;
  modelCatalog?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientPropagationAnyOf0 {
  kind?: "direct" | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientPropagationAnyOf1 {
  kind?: "bounded" | null;
  depth: number;
}

export interface InlineSubAgentRunConfigCollectionItemClientPropagationAnyOf2 {
  kind?: "unbounded" | null;
}

export interface InlineSubAgentRunConfigCollectionItemClients {
  transport?: "chat" | "realtime" | null;
  chat?: InlineSubAgentRunConfigCollectionItemClientsChat | null;
  textToSpeech?: InlineSubAgentRunConfigCollectionItemClientsTextToSpeech | null;
  speechToText?: InlineSubAgentRunConfigCollectionItemClientsSpeechToText | null;
  realtime?: InlineSubAgentRunConfigCollectionItemClientsRealtime | null;
  imageGeneration?: InlineSubAgentRunConfigCollectionItemClientsImageGeneration | null;
  embeddings?: InlineSubAgentRunConfigCollectionItemClientsEmbeddings | null;
  hostedFiles?: InlineSubAgentRunConfigCollectionItemClientsHostedFiles | null;
  voiceActivity?: InlineSubAgentRunConfigCollectionItemClientsVoiceActivity | null;
  endOfTurn?: InlineSubAgentRunConfigCollectionItemClientsEndOfTurn | null;
  decision?: InlineSubAgentRunConfigCollectionItemClientsDecision | null;
  modelCatalog?: InlineSubAgentRunConfigCollectionItemClientsModelCatalog | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChat {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemClientsChatReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChatProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsChatReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsDecision {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsDecisionProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddings {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  dimensions?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurn {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFiles {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  scope?: string | null;
  purpose?: string | null;
  limit?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFilesProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGeneration {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  count?: number | null;
  imageSize?: null | InlineSubAgentRunConfigCollectionItemClientsImageGenerationImageSizeAnyOf1;
  mediaType?: string | null;
  streamingCount?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationImageSizeAnyOf1 {
  width?: number | null;
  height?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsModelCatalog {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsModelCatalogProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtime {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  outputAudioFormat?: null | InlineSubAgentRunConfigCollectionItemClientsRealtimeOutputAudioFormatAnyOf1;
  voice?: string | null;
  maxOutputTokens?: number | null;
  outputModalities?: Array<string> | null;
  transcription?: null | InlineSubAgentRunConfigCollectionItemClientsRealtimeTranscriptionAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeOutputAudioFormatAnyOf1 {
  mediaType?: string | null;
  sampleRate?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeTranscriptionAnyOf1 {
  modelName?: string | null;
  speechLanguage?: string | null;
  prompt?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToText {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  speechLanguage?: string | null;
  speechSampleRate?: number | null;
  textLanguage?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeech {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  voiceId?: string | null;
  language?: string | null;
  audioFormat?: string | null;
  speed?: number | null;
  pitch?: number | null;
  volume?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivity {
  provider?: null | InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemCollapsing {
  enabled?: boolean | null;
  collapseClientTools?: boolean | null;
  maxFunctionNamesInDescription?: number | null;
  persistSystemPromptInjections?: boolean | null;
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: "preserve" | "rewrite" | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  mcpServerInstructions?: Record<string, string> | null;
  clientToolsInstructions?: string | null;
  neverCollapse?: Array<string> | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompaction {
  automatic?: null | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1;
  forkCompaction?: null | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1 {
  trigger: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TriggerAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TriggerAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TriggerAnyOf2;
  whenLimitsUnknown?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf2 | null;
  target?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TargetAnyOf0 | null;
  compaction: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1Compaction;
  continuation?: number | null;
  onFailure?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1Compaction {
  point: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf2 | null;
  toolResults?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionToolResults | null;
  strategy: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1CompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TargetAnyOf0 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1TriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf2 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1 {
  point: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PointAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PointAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf2 | null;
  toolResults?: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1ToolResults | null;
  strategy: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1Summarizer {
  provider?: null | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionForkCompactionAnyOf1ToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemContext {
  properties?: Record<string, unknown> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaults {
  allowUserQuestions?: boolean | null;
  harnesses?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsHarnessesItem> | null;
  middlewares?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsMiddlewaresItem> | null;
  toolOutputs?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputs | null;
  toolInputs?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolInputs | null;
  context?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsContext | null;
  collapsing?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCollapsing | null;
  environment?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsEnvironment | null;
  toolGraph?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolGraph | null;
  compaction?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompaction | null;
  handoffCompaction?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompaction | null;
  security?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurity | null;
  voice?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoice | null;
  systemInstructions?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSystemInstructions | null;
  tools?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsTools | null;
  streaming?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsStreaming | null;
  goals?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsGoals | null;
  resets?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCollapsing {
  enabled?: boolean | null;
  collapseClientTools?: boolean | null;
  maxFunctionNamesInDescription?: number | null;
  persistSystemPromptInjections?: boolean | null;
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: "preserve" | "rewrite" | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  mcpServerInstructions?: Record<string, string> | null;
  clientToolsInstructions?: string | null;
  neverCollapse?: Array<string> | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompaction {
  automatic?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1;
  forkCompaction?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1 {
  trigger: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TriggerAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TriggerAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TriggerAnyOf2;
  whenLimitsUnknown?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf2 | null;
  target?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TargetAnyOf0 | null;
  compaction: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1Compaction;
  continuation?: number | null;
  onFailure?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1Compaction {
  point: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf2 | null;
  toolResults?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionToolResults | null;
  strategy: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1CompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TargetAnyOf0 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1TriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticAnyOf1WhenLimitsUnknownAnyOf2 {
  $type?: "contextPercentage" | null;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1 {
  point: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PointAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PointAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf2 | null;
  toolResults?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1ToolResults | null;
  strategy: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1PreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1Summarizer {
  provider?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1StrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionForkCompactionAnyOf1ToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsContext {
  properties?: Record<string, unknown> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsEnvironment {
  name?: string | null;
  sandbox?: string | null;
  files?: unknown;
  commands?: boolean | null;
  desktop?: unknown;
  services?: Array<string> | null;
  internet?: "inherit" | "blocked" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsGoals {
  enabled?: boolean | null;
  allowModelCreatedGoals?: boolean | null;
  maximumObjectiveLength?: number | null;
  requiredConsecutiveBlockerExecutions?: number | null;
  maximumConsecutiveNoProgressExecutions?: number | null;
  policies?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsGoalsPolicies | null;
  toolAccess?: "all" | "readOnly" | "hidden" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsGoalsPolicies {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
  fork?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompaction {
  point: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2 | null;
  toolResults?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionToolResults | null;
  strategy: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHarnessesItem {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsMiddlewaresItem {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurity {
  approval?: "reviewProtectedActions" | "autoApprove" | null;
  sandbox?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandbox | null;
  permissionOverrides?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurityPermissionOverridesItem> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurityPermissionOverridesItem {
  selector: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurityPermissionOverridesItemSelector;
  requiresPermission: boolean;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurityPermissionOverridesItemSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandbox {
  escape?: "ask" | "deny" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsStreaming {
  coalesceDeltas?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSystemInstructions {
  text?: string | null;
  append?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolGraph {
  maxSteps?: number | null;
  maxConcurrency?: number | null;
  timeout?: string | null;
  countApprovalWaits?: boolean | null;
  allowBackground?: boolean | null;
  fullSchema?: boolean | null;
  includeMathOperators?: boolean | null;
  excludedTools?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolInputs {
  default?: "full" | "compact" | "hidden" | null;
  tools?: Record<string, "full" | "compact" | "hidden"> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputs {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: "failClosed" | "preserveInline" | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputsRetrievalLimits | null;
  maxModelMedia?: number | null;
  showResultShape?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputsRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsTools {
  toolMode?: string | null;
  requiredFunctionName?: string | null;
  clientInput?: null | InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1 {
  clientToolHarnesses?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItem> | null;
  expandedContainers?: Array<string> | null;
  hiddenTools?: Array<string> | null;
  context?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ContextItem> | null;
  state?: unknown;
  metadata?: unknown;
  resetClientState?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItem>;
  skills?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolsClientInputAnyOf1ContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoice {
  enabled?: boolean | null;
  greeting?: string | null;
  greetingRedialWindow?: string | null;
  approvals?: "off" | "speech" | "speechOrDtmf" | null;
  approvalTimeout?: string | null;
  readAloud?: "off" | "always" | "whenInputWasAudio" | null;
  bargeIn?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceBargeIn | null;
  turn?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceTurn | null;
  output?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceOutput | null;
  recording?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceRecording | null;
  uploads?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceUploads | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceBargeIn {
  enabled?: boolean | null;
  minSpeech?: string | null;
  minWords?: number | null;
  resumeAfterFalseInterruption?: boolean | null;
  falseInterruptionTimeout?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceOutput {
  chunking?: "sentence" | "phrase" | null;
  transcriptTiming?: "spoken" | "generated" | null;
  maxChunkCharacters?: number | null;
  stripMarkdown?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceRecording {
  callAudio?: boolean | null;
  replyAudio?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceTurn {
  completeSilence?: string | null;
  incompleteSilence?: string | null;
  completeThreshold?: number | null;
  transcriptWait?: string | null;
  commits?: "local" | "provider" | null;
  commitTimeout?: string | null;
  ignoreBackchannels?: boolean | null;
  preemptive?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceTurnPreemptive | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceTurnPreemptive {
  enabled?: boolean | null;
  maxAttempts?: number | null;
  maxSpeechDuration?: string | null;
  timeout?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsVoiceUploads {
  handling?: "transcribe" | "referenceOnly" | "reject" | "sendToModel" | null;
}

export interface InlineSubAgentRunConfigCollectionItemEnvironment {
  name?: string | null;
  sandbox?: string | null;
  files?: unknown;
  commands?: boolean | null;
  desktop?: unknown;
  services?: Array<string> | null;
  internet?: "inherit" | "blocked" | null;
}

export interface InlineSubAgentRunConfigCollectionItemGoals {
  enabled?: boolean | null;
  allowModelCreatedGoals?: boolean | null;
  maximumObjectiveLength?: number | null;
  requiredConsecutiveBlockerExecutions?: number | null;
  maximumConsecutiveNoProgressExecutions?: number | null;
  policies?: InlineSubAgentRunConfigCollectionItemGoalsPolicies | null;
  toolAccess?: "all" | "readOnly" | "hidden" | null;
}

export interface InlineSubAgentRunConfigCollectionItemGoalsPolicies {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
  fork?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompaction {
  point: InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2 | null;
  toolResults?: InlineSubAgentRunConfigCollectionItemHandoffCompactionToolResults | null;
  strategy: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
  recentToolCallGroups?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1Summarizer {
  provider?: null | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionToolResults {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemHarnessesItem {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemMiddlewaresItem {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItem {
  client: InlineSubAgentRunConfigCollectionItemPropagationScopesItemClient;
  remaining: InlineSubAgentRunConfigCollectionItemPropagationScopesItemRemainingAnyOf0 | InlineSubAgentRunConfigCollectionItemPropagationScopesItemRemainingAnyOf1 | InlineSubAgentRunConfigCollectionItemPropagationScopesItemRemainingAnyOf2;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClient {
  provider?: null | InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientReasoningAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1 {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientProviderAnyOf1AuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemClientReasoningAnyOf1 {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemRemainingAnyOf0 {
  kind?: "direct" | null;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemRemainingAnyOf1 {
  kind?: "bounded" | null;
  depth: number;
}

export interface InlineSubAgentRunConfigCollectionItemPropagationScopesItemRemainingAnyOf2 {
  kind?: "unbounded" | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecurity {
  approval?: "reviewProtectedActions" | "autoApprove" | null;
  sandbox?: InlineSubAgentRunConfigCollectionItemSecuritySandbox | null;
  permissionOverrides?: Array<InlineSubAgentRunConfigCollectionItemSecurityPermissionOverridesItem> | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecurityPermissionOverridesItem {
  selector: InlineSubAgentRunConfigCollectionItemSecurityPermissionOverridesItemSelector;
  requiresPermission: boolean;
}

export interface InlineSubAgentRunConfigCollectionItemSecurityPermissionOverridesItemSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandbox {
  escape?: "ask" | "deny" | null;
}

export interface InlineSubAgentRunConfigCollectionItemStreaming {
  coalesceDeltas?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemStructuredOutput {
  mode?: string | null;
  schema?: unknown;
  schemaName?: string | null;
  schemaDescription?: string | null;
  toolName?: string | null;
  streamPartials?: boolean | null;
  partialDebounceMs?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemSystemInstructions {
  text?: string | null;
  append?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemTargetAnyOf0 {
  kind?: "all" | null;
}

export interface InlineSubAgentRunConfigCollectionItemTargetAnyOf1 {
  kind?: "agent" | null;
  agentId: string;
}

export interface InlineSubAgentRunConfigCollectionItemTargetAnyOf2 {
  kind?: "declared" | null;
  ownerHarnessIdentity: string;
  memberName: string;
}

export interface InlineSubAgentRunConfigCollectionItemToolGraph {
  maxSteps?: number | null;
  maxConcurrency?: number | null;
  timeout?: string | null;
  countApprovalWaits?: boolean | null;
  allowBackground?: boolean | null;
  fullSchema?: boolean | null;
  includeMathOperators?: boolean | null;
  excludedTools?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolInputs {
  default?: "full" | "compact" | "hidden" | null;
  tools?: Record<string, "full" | "compact" | "hidden"> | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolOutputs {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: "failClosed" | "preserveInline" | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: InlineSubAgentRunConfigCollectionItemToolOutputsRetrievalLimits | null;
  maxModelMedia?: number | null;
  showResultShape?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolOutputsRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemTools {
  toolMode?: string | null;
  requiredFunctionName?: string | null;
  clientInput?: null | InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1 {
  clientToolHarnesses?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItem> | null;
  expandedContainers?: Array<string> | null;
  hiddenTools?: Array<string> | null;
  context?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ContextItem> | null;
  state?: unknown;
  metadata?: unknown;
  resetClientState?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItem>;
  skills?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputAnyOf1ContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoice {
  enabled?: boolean | null;
  greeting?: string | null;
  greetingRedialWindow?: string | null;
  approvals?: "off" | "speech" | "speechOrDtmf" | null;
  approvalTimeout?: string | null;
  readAloud?: "off" | "always" | "whenInputWasAudio" | null;
  bargeIn?: InlineSubAgentRunConfigCollectionItemVoiceBargeIn | null;
  turn?: InlineSubAgentRunConfigCollectionItemVoiceTurn | null;
  output?: InlineSubAgentRunConfigCollectionItemVoiceOutput | null;
  recording?: InlineSubAgentRunConfigCollectionItemVoiceRecording | null;
  uploads?: InlineSubAgentRunConfigCollectionItemVoiceUploads | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoiceBargeIn {
  enabled?: boolean | null;
  minSpeech?: string | null;
  minWords?: number | null;
  resumeAfterFalseInterruption?: boolean | null;
  falseInterruptionTimeout?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoiceOutput {
  chunking?: "sentence" | "phrase" | null;
  transcriptTiming?: "spoken" | "generated" | null;
  maxChunkCharacters?: number | null;
  stripMarkdown?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoiceRecording {
  callAudio?: boolean | null;
  replyAudio?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoiceTurn {
  completeSilence?: string | null;
  incompleteSilence?: string | null;
  completeThreshold?: number | null;
  transcriptWait?: string | null;
  commits?: "local" | "provider" | null;
  commitTimeout?: string | null;
  ignoreBackchannels?: boolean | null;
  preemptive?: InlineSubAgentRunConfigCollectionItemVoiceTurnPreemptive | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoiceTurnPreemptive {
  enabled?: boolean | null;
  maxAttempts?: number | null;
  maxSpeechDuration?: string | null;
  timeout?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemVoiceUploads {
  handling?: "transcribe" | "referenceOnly" | "reject" | "sendToModel" | null;
}

export interface InlineToolHarnessReferenceOneOf1 {
  name: string;
  functions?: Array<string> | null;
  config?: Record<string, unknown> | null;
  metadata?: Record<string, unknown> | null;
}

export interface InlineToolOutputSettingsRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface InlineTurnEvaluationContextAttributes {
}

export interface InlineUpdateAgentRequestMetadata {
}

export interface InlineVoiceSettingsBargeIn {
  enabled?: boolean | null;
  minSpeech?: string | null;
  minWords?: number | null;
  resumeAfterFalseInterruption?: boolean | null;
  falseInterruptionTimeout?: string | null;
}

export interface InlineVoiceSettingsOutput {
  chunking?: "sentence" | "phrase" | null;
  transcriptTiming?: "spoken" | "generated" | null;
  maxChunkCharacters?: number | null;
  stripMarkdown?: boolean | null;
}

export interface InlineVoiceSettingsRecording {
  callAudio?: boolean | null;
  replyAudio?: boolean | null;
}

export interface InlineVoiceSettingsTurn {
  completeSilence?: string | null;
  incompleteSilence?: string | null;
  completeThreshold?: number | null;
  transcriptWait?: string | null;
  commits?: "local" | "provider" | null;
  commitTimeout?: string | null;
  ignoreBackchannels?: boolean | null;
  preemptive?: InlineVoiceSettingsTurnPreemptive | null;
}

export interface InlineVoiceSettingsTurnPreemptive {
  enabled?: boolean | null;
  maxAttempts?: number | null;
  maxSpeechDuration?: string | null;
  timeout?: string | null;
}

export interface InlineVoiceSettingsUploads {
  handling?: "transcribe" | "referenceOnly" | "reject" | "sendToModel" | null;
}

export interface InlineRuntimeExtensionCatalogGetResponse200ApplicationJson {
  schemas: Array<InlineRuntimeExtensionCatalogGetResponse200ApplicationJsonSchemasItem>;
  digest: string;
}

export interface InlineRuntimeExtensionCatalogGetResponse200ApplicationJsonSchemasItem {
  key: string;
  namespace: string;
  name: string;
  version: number;
  usage: number;
  payloadSchemaDigest: string;
  payloadSchema: unknown;
  description: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdContentPostRequestMultipartFormData {
  file: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdContextUsagePostRequestApplicationJson {
  runConfig: unknown;
}

export interface InlineSessionsSessionIdThreadsThreadIdContextUsagePostResponse200ApplicationJson {
  sessionId?: string | null;
  threadId?: string | null;
  providerKey?: string | null;
  modelId?: string | null;
  contextWindow?: number | null;
  lastObservedInputTokens?: number | null;
  estimatedInputTokens?: number | null;
  effectiveInputTokens?: number | null;
  anchorInputTokens?: number | null;
  tailTokens?: number | null;
  confidence?: "anchored" | "counted" | "estimated" | "conservative" | null;
  usageRatio?: number | null;
  isEstimate?: boolean | null;
  source?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdContextUsagePostResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdContextUsagePostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdContextUsagePostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdContextUsagePostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStream {
  id?: string | null;
  event: "agent-event" | "live-agent-event";
  data: InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamData;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamData {
  event: HPDAgentAgentCapabilityRefreshPublishedEvent | HPDAgentAgentCapabilityRefreshRejectedEvent | HPDAgentAgentCapabilityRefreshStartedEvent | HPDAgentAgentCompletionEvent | HPDAgentAgentDecisionEvent | HPDAgentAgentNotificationDeliveredEvent | HPDAgentAgentNotificationQueuedEvent | HPDAgentAgentNotificationSuppressedEvent | HPDAgentAgentOperationRegisteredEvent | HPDAgentAgentOperationTombstonedEvent | HPDAgentAgentOperationTransitionedEvent | HPDAgentAgentRequestTerminatedEvent | HPDAgentAgentTurnCapabilitiesPinnedEvent | HPDAgentAgentTurnFinishedEvent | HPDAgentAgentTurnStartedEvent | HPDAgentAssistantAudioDeltaEvent | HPDAgentCircuitBreakerTriggeredEvent | HPDAgentClientToolsClientToolInvokeOutcomeEvent | HPDAgentClientToolsClientToolInvokeRequestEvent | HPDAgentCollapsedToolsVisibleEvent | HPDAgentCollapsingStateEvent | HPDAgentCompactionEvent | HPDAgentContainerExpandedEvent | HPDAgentContentAddedEvent | HPDAgentContentCaptureFinalizedEvent | HPDAgentContentReadEvent | HPDAgentMiddlewareContentReferenceResolutionFailedEvent | HPDAgentMiddlewareContentReferenceResolvedEvent | HPDAgentContentScopeCleanedEvent | HPDAgentMiddlewareContentUploadedEvent | HPDAgentMiddlewareContentUploadFailedEvent | HPDAgentDeltaSendingActivatedEvent | HPDAgentEnvironmentPartReplacedEvent | HPDAgentFunctionInvocationAuditedEvent | HPDAgentFunctionRetryEvent | HPDAgentGoalsGoalAwaitingInputEvent | HPDAgentGoalsGoalBlockedEvent | HPDAgentGoalsGoalBlockerRejectedEvent | HPDAgentGoalsGoalBlockerReportedEvent | HPDAgentGoalsGoalClearedEvent | HPDAgentGoalsGoalCompletedEvent | HPDAgentGoalsGoalCompletionProposedEvent | HPDAgentGoalsGoalCompletionRejectedEvent | HPDAgentGoalsGoalContinuationScheduledEvent | HPDAgentGoalsGoalContinuationSkippedEvent | HPDAgentGoalsGoalContinuationStartedEvent | HPDAgentGoalsGoalEditedEvent | HPDAgentGoalsGoalFaultedEvent | HPDAgentGoalsGoalPausedEvent | HPDAgentGoalsGoalProgressAccountedEvent | HPDAgentGoalsGoalResumedEvent | HPDAgentGoalsGoalStartedEvent | HPDAgentGoalsGoalUpdatedEvent | HPDAgentGoalsGoalUsageLimitedEvent | HPDAgentMiddlewareHostedFileUploadedEvent | HPDAgentMiddlewareHostedFileUploadFailedEvent | HPDAgentInternalParallelToolExecutionEvent | HPDAgentInterruptionHandledEvent | HPDAgentIterationStartEvent | HPDAgentMaxConsecutiveErrorsExceededEvent | HPDAgentMessageTurnErrorEvent | HPDAgentMessageTurnFinishedEvent | HPDAgentMessageTurnStartedEvent | HPDAgentMiddlewareErrorEvent | HPDAgentMiddlewareStateChangedEvent | HPDAgentMiddlewareStateSnapshotEvent | HPDAgentModelCallRetryEvent | HPDAgentOperationExecutionOwnerCleanupFailedEvent | HPDAgentParentQuestionRequestEvent | HPDAgentPermissionEvaluatedEvent | HPDAgentPermissionRequestEvent | HPDAgentPermissionResolvedEvent | HPDAgentPermissionResponseEvent | HPDAgentPIIDetectedEvent | HPDAgentPlanUpdatedEvent | HPDAgentProviderOperationUsageEvent | HPDAgentProviderValuationObservationEvent | HPDAgentQuestionResponseEvent | HPDAgentReasoningDeltaEvent | HPDAgentReasoningMessageEndEvent | HPDAgentReasoningMessageStartEvent | HPDAgentRuntimeAgentDurableEvent | HPDAgentRuntimeAgentLiveEvent | HPDAgentSkillActivatedEvent | HPDAgentSkillActivationFailedEvent | HPDAgentSkillActivationStartedEvent | HPDAgentSkillResourceReadCompletedEvent | HPDAgentSkillResourceReadFailedEvent | HPDAgentSkillResourceReadStartedEvent | HPDAgentSkillScriptCompletedEvent | HPDAgentSkillScriptFailedEvent | HPDAgentSkillScriptStartedEvent | HPDAgentSkillScriptTimedOutEvent | HPDAgentStateSnapshotEvent | HPDAgentStructuredOutputCompleteEvent | HPDAgentStructuredOutputErrorEvent | HPDAgentStructuredOutputPartialEvent | HPDAgentStructuredOutputStartEvent | HPDAgentSubAgentChildRegisteredEvent | HPDAgentSubAgentContextReceivedEvent | HPDAgentSubAgentCreationAdvancedEvent | HPDAgentSubAgentCreationReservedEvent | HPDAgentSubAgentInvocationCancelledEvent | HPDAgentSubAgentInvocationCompletedEvent | HPDAgentSubAgentInvocationFailedEvent | HPDAgentSubAgentInvocationStartedEvent | HPDAgentSubAgentParentOperationEvent | HPDAgentSubAgentQuestionRaisedEvent | HPDAgentSubAgentResultSubmittedEvent | HPDAgentTextDeltaEvent | HPDAgentTextMessageEndEvent | HPDAgentTextMessageStartEvent | HPDAgentThreadCreatedEvent | HPDAgentThreadExecutionFinishedEvent | HPDAgentThreadExecutionStartedEvent | HPDAgentThreadForkOperationChangedEvent | HPDAgentThreadHistoryCompactionCheckpointEvent | HPDAgentThreadMessageReplacedEvent | HPDAgentThreadMiddlewareStateCommittedEvent | HPDAgentThreadUpdatedEvent | HPDAgentToolBodyOperationCommittedFailureEvent | HPDAgentToolCallArgsEvent | HPDAgentToolCallEndEvent | HPDAgentToolCallResultEvent | HPDAgentToolCallStartEvent | HPDAgentToolOutputProjectedEvent | HPDAgentToolOutputProjectionFailedEvent | HPDAgentTotalErrorThresholdExceededEvent | HPDAgentUserAudioTranscriptCompletedEvent | HPDAgentUserAudioTranscriptDeltaEvent | HPDAgentUserAudioTranscriptFailedEvent | HPDAgentUserMessageEvent | HPDAgentUserQuestionRequestEvent;
  route: InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamDataRoute;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamDataRoute {
  origin: InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamDataRouteOrigin;
  path: Array<InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamDataRoutePathItem>;
  threadExecutionId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamDataRouteOrigin {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamDataRoutePathItem {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdExecutionsThreadExecutionIdCancelPostResponse200ApplicationJson {
  threadExecutionId: string;
  status: string;
  cancellationApplied: boolean;
}

export interface InlineSessionsSessionIdThreadsThreadIdExecutionsThreadExecutionIdCancelPostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdExecutionsThreadExecutionIdCancelPostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdExecutionsThreadExecutionIdCancelPostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJson {
  admission: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf0 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf1 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf2 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf3 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf4 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf5 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf6;
  result?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf2 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3 | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf0 {
  type?: "started" | null;
  threadExecutionId: string;
  startedAt: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf1 {
  type?: "joined" | null;
  threadExecutionId: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf2 {
  type?: "queued" | null;
  activeThreadExecutionId: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf3 {
  type?: "interrupted" | null;
  cancelledThreadExecutionId: string;
  threadExecutionId: string;
  startedAt: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf4 {
  type?: "rejected" | null;
  activeThreadExecutionId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf5 {
  type?: "duplicate" | null;
  clientInputId: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonAdmissionAnyOf6 {
  type?: "noExecution" | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0 {
  type?: "completed" | null;
  turnResult: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResult;
  threadExecutionId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResult {
  thread?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultThread | null;
  text?: string | null;
  events?: Array<InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItem> | null;
  toolCalls?: Array<InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItem> | null;
  started?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStarted | null;
  finished?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinished | null;
  usage?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsage | null;
  duration?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItem {
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItemMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItemMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: Array<string> | null;
  depth?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinished {
  messageTurnId: string;
  agentId: string;
  agentName: string;
  duration: string;
  usage: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsage;
  kind?: number | null;
  iteration?: number | null;
  terminationReason?: string | null;
  turnMessageCount?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: Array<string> | null;
  depth?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsage {
  operations: Array<InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItem>;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItem {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  providerAttemptId: string;
  providerRequestId: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItemUsage | null;
  providerKey: string | null;
  modelId: string | null;
  responseId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItemUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStarted {
  messageTurnId: string;
  agentId: string;
  agentName: string;
  kind?: number | null;
  inputMessageCount?: number | null;
  isResume?: boolean | null;
  security?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecurity | null;
  environment?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedEnvironment | null;
  place?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedPlace | null;
  evaluationOff?: boolean | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedMetadata | null;
  labels?: Record<string, string> | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  channel?: number | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedEnvironment {
  name?: string | null;
  sandbox?: string | null;
  files?: unknown;
  commands?: boolean | null;
  desktop?: unknown;
  services?: Array<string> | null;
  internet?: "inherit" | "blocked" | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: Array<string> | null;
  depth?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedPlace {
  environment: string;
  sandbox?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecurity {
  approval?: "reviewProtectedActions" | "autoApprove" | null;
  sandbox?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecuritySandbox | null;
  permissionOverrides?: Array<InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecurityPermissionOverridesItem> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecurityPermissionOverridesItem {
  selector: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecurityPermissionOverridesItemSelector;
  requiresPermission: boolean;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecurityPermissionOverridesItemSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedSecuritySandbox {
  escape?: "ask" | "deny" | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItem {
  callId?: string | null;
  name?: string | null;
  argumentsJson?: string | null;
  result?: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItemResult | null;
  text?: string | null;
  toolHarnessName?: string | null;
  callType?: "Function" | "Skill" | "SubAgent" | "Workflow" | "McpServer" | "OpenApi" | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItemResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsage {
  operations: Array<InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsageOperationsItem>;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsageOperationsItem {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  providerAttemptId: string;
  providerRequestId: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsageOperationsItemUsage | null;
  providerKey: string | null;
  modelId: string | null;
  responseId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsageOperationsItemUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1 {
  type?: "notRun" | null;
  admission: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf0 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf1 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf2 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf3 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf4 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf5 | InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf6;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf0 {
  type?: "started" | null;
  threadExecutionId: string;
  startedAt: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf1 {
  type?: "joined" | null;
  threadExecutionId: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf2 {
  type?: "queued" | null;
  activeThreadExecutionId: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf3 {
  type?: "interrupted" | null;
  cancelledThreadExecutionId: string;
  threadExecutionId: string;
  startedAt: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf4 {
  type?: "rejected" | null;
  activeThreadExecutionId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf5 {
  type?: "duplicate" | null;
  clientInputId: string;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1AdmissionAnyOf6 {
  type?: "noExecution" | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf2 {
  type?: "control" | null;
  disposition: "completed" | "started" | "accepted" | "no_active_execution" | "active_execution_mismatch" | "active_input_not_steerable" | "execution_finishing" | "queued";
  threadExecutionId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3 {
  type?: "responded" | null;
  result: InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3Result;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3Result {
  status: number;
  requestId: string;
  message?: string | null;
  accepted?: boolean | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdInputsPostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdResponsesPostResponse200ApplicationJson {
  status: number;
  requestId: string;
  message?: string | null;
  accepted?: boolean | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdResponsesPostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdResponsesPostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdResponsesPostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJson {
  observedCursor: InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonObservedCursor;
  activeExecution?: InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecution | null;
  pendingRequests: Array<InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonPendingRequestsItem>;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecution {
  threadExecutionId: string;
  agentId: string;
  sessionId: string;
  threadId: string;
  status: string;
  startedAt: string;
  finishedAt: string | null;
  error: InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionError | null;
  operations: Array<InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionOperationsItem>;
  models: Array<InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionModelsItem>;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionError {
  type: string | null;
  message: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionModelsItem {
  providerKey: string | null;
  modelId: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionOperationsItem {
  operationId: string;
  providerOperationId: string | null;
  name: string;
  sourceKind: string;
  providerStatus: string;
  observationStatus: string;
  controlKind: string;
  controlCapabilities: string;
  controlHandleId: string | null;
  version: number;
  registeredAt: string;
  startedAt: string | null;
  updatedAt: string;
  finishedAt: string | null;
  completionSummary: string | null;
  artifactReferences: Array<string> | null;
  failureCode: string | null;
  failureMessage: string | null;
  metadata: Record<string, string> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonObservedCursor {
  sequenceNumber?: number | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonPendingRequestsItem {
  request: HPDAgentClientToolsClientToolInvokeRequestEvent | HPDAgentParentQuestionRequestEvent | HPDAgentPermissionRequestEvent | HPDAgentUserQuestionRequestEvent;
  createdAt: string;
  thread: InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonPendingRequestsItemThread;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonPendingRequestsItemThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InputCatalogDto {
  inputs: Array<InputCatalogEntryDto>;
  digest: string;
}

export interface InputCatalogEntryDto {
  discriminator: string;
  contractName: string;
  moduleId: string;
  isPublic: boolean;
}

export interface IterationSpan {
  iterationNumber?: number | null;
  usage?: null | UsageDetails;
  toolCalls?: Array<ToolCallSpan> | null;
  assistantText?: string | null;
  reasoningText?: string | null;
  finishReason?: string | null;
  duration?: string | null;
}

export interface JudgeCallRecord {
  evaluatorName: string;
  phase: string;
  prompt: Array<ChatMessage>;
  response: null | ChatResponse;
  modelId: string | null;
  usage: null | UsageDetails;
  duration: string;
  succeeded: boolean;
  errorMessage: string | null;
}

export interface JudgeUsage {
  calls: number;
  inputTokens: number;
  outputTokens: number;
}

export interface LoggingMiddlewareOptions {
  logMessageTurn?: boolean | null;
  logIteration?: boolean | null;
  logFunction?: boolean | null;
  includeTiming?: boolean | null;
  includeArguments?: boolean | null;
  includeResults?: boolean | null;
  includeInstructions?: boolean | null;
  maxStringLength?: number | null;
  maxLoggedMessages?: number | null;
  messagePreviewLength?: number | null;
  logCompactionDetails?: boolean | null;
  logToolHarnessExpansion?: boolean | null;
  logPrefix?: string | null;
}

export interface McpManifestReference {
  path?: string | null;
  sourceName?: string | null;
}

export interface McpOAuthOptions {
  registrationMode?: number | null;
  allowDynamicRegistration?: boolean | null;
  redirectUri?: string | null;
  clientIdMetadataDocument?: string | null;
  clientId?: string | null;
  clientSecretKey?: string | null;
  scopes?: Array<string> | null;
}

export interface McpPermissionConfig {
  requiresPermission?: boolean | null;
  authority?: string | null;
  policy?: string | null;
  tools?: Record<string, McpToolPermissionOverride> | null;
}

export interface McpServerConfig {
  name?: string | null;
  transport?: string | null;
  command?: string | null;
  arguments?: Array<string> | null;
  workingDirectory?: string | null;
  environment?: Record<string, string> | null;
  environmentSecretKeys?: Record<string, string> | null;
  endpoint?: string | null;
  headers?: Record<string, string> | null;
  headerSecretKeys?: Record<string, string> | null;
  exactVersion?: string | null;
  description?: string | null;
  enabled?: boolean | null;
  enableCollapsing?: boolean | null;
  enableResources?: boolean | null;
  enablePrompts?: boolean | null;
  invocationModePolicy?: unknown;
  toolInvocationModePolicies?: InlineMcpServerConfigToolInvocationModePolicies | null;
  maxResourceListResults?: number | null;
  maxResourceContentLength?: number | null;
  maxPromptListResults?: number | null;
  maxPromptContentLength?: number | null;
  allowedTools?: Array<string> | null;
  permission?: null | McpPermissionConfig;
  oauth?: null | McpOAuthOptions;
}

export interface McpToolPermissionOverride {
  requiresPermission?: boolean | null;
  authority?: string | null;
  policy?: string | null;
}

export interface MessageTurnUsageSummary {
  operations: Array<ProviderUsageMeasurement>;
}

export interface MiddlewareDescriptorDto {
  identity: string;
  name: string;
  configType: string | null;
  keepsSessionState: boolean;
  keepsThreadState: boolean;
}

export interface MiddlewareRunOverride {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface ModelContinuationPolicy {
  enabled?: boolean | null;
  maxHops?: number | null;
}

export interface ModelRetryConfig {
  autoRefreshTokensOn401?: boolean | null;
  maxRetries?: number | null;
  retryDelay?: string | null;
  useProviderRetryDelays?: boolean | null;
  maxRetryDelay?: string | null;
  backoffMultiplier?: number | null;
  maxRetriesByCategory?: Record<string, number> | null;
}

export interface ObservabilityConfig {
  logging?: null | LoggingMiddlewareOptions;
  enableSensitiveLogging?: boolean | null;
  textDeltaSamplingRate?: number | null;
  reasoningDeltaSamplingRate?: number | null;
  enableSampling?: boolean | null;
  emitObservabilityEvents?: boolean | null;
  maxConcurrentObservers?: number | null;
  maxConsecutiveFailures?: number | null;
  successesToResetCircuitBreaker?: number | null;
}

export interface PIIProtectionPolicy {
  emailStrategy?: number | null;
  creditCardStrategy?: number | null;
  ssnStrategy?: number | null;
  phoneStrategy?: number | null;
  ipAddressStrategy?: number | null;
  applyToInput?: boolean | null;
  applyToOutput?: boolean | null;
  applyToToolResults?: boolean | null;
  customDetectors?: Array<DeclarativePIIDetector> | null;
}

export interface PlanModeConfig {
  enabled?: boolean | null;
  customInstructions?: string | null;
}

export interface PreviousHistoryLimitPreviousItemCountLimit {
  $type?: "count" | null;
  count: number;
}

export interface PreviousHistoryLimitPreviousTokenBudgetLimit {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface PrivacyConfig {
  pii?: null | PIIProtectionPolicy;
}

export interface ProblemDetails {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface ProcessLocalPartDto {
  path: string;
  kind: string;
  description: string;
  details: Record<string, string>;
}

export interface ProviderAccountDto {
  providerKey: string;
  backendKey: string;
  accountId: string;
  status: string;
  expiresAt: string | null;
}

export interface ProviderAuthenticationAnonymousProviderAuthentication {
  type: "anonymous";
}

export interface ProviderAuthenticationApiKeyProviderAuthentication {
  type: "api-key";
  secretKey: string;
}

export interface ProviderAuthenticationExternalIdentityProviderAuthentication {
  type: "external-identity";
  credentialName: string;
}

export interface ProviderAuthenticationOAuthProviderAuthentication {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface ProviderAuthorizationChallengeBrowserAuthorizationChallenge {
  type?: "browser" | null;
  authorizationUri: string;
  redirectUri: string;
  transactionId: string;
  providerKey: string;
  backendKey: string;
  accountId: string;
  expiresAt?: string | null;
}

export interface ProviderAuthorizationChallengeDeviceAuthorizationChallenge {
  type?: "device" | null;
  verificationUri: string;
  userCode: string;
  verificationUriComplete?: string | null;
  transactionId: string;
  providerKey: string;
  backendKey: string;
  accountId: string;
  expiresAt?: string | null;
}

export interface ProviderConnectionTestResult {
  succeeded: boolean;
  elapsed: string;
  failure: string | null;
}

export interface ProviderDescriptorDto {
  key: string;
  displayName: string;
  aliases: Array<string>;
  families: Array<string>;
  documentationUri: string | null;
  secretNames: Array<string>;
  models: Array<ProviderModelDescriptorDto>;
}

export interface ProviderDeviceAuthorizationStatus {
  transactionId: string;
  status: number;
  nextPollAt?: string | null;
  diagnosticCode?: string | null;
}

export interface ProviderDisconnectResult {
  localStateDeleted: boolean;
  remoteRevocation?: null | ProviderRevocationResult;
}

export interface ProviderModelDescriptorDto {
  id: string;
  displayName: string | null;
  modelFamily: string | null;
  contextWindow: number | null;
  maxInputTokens: number | null;
  maxOutputTokens: number | null;
  inputModalities: Array<string>;
  outputModalities: Array<string>;
  supportsReasoning: boolean;
  supportsToolCalls: boolean;
  supportsAttachments: boolean;
  releaseDate: string | null;
  status: string | null;
}

export interface ProviderReference {
  key: string;
  backend?: string | null;
  authentication?: null | ProviderAuthentication;
}

export interface ProviderRevocationResult {
  revoked: boolean;
  diagnosticCode?: string | null;
}

export interface ProviderSignInMethodDto {
  providerKey: string;
  backendKey: string;
  flows: Array<string>;
  supportsRevocation: boolean;
}

export interface ProviderUsageMeasurement {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  providerAttemptId: string;
  providerRequestId: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage: null | UsageDetails;
  providerKey: string | null;
  modelId: string | null;
  responseId: string | null;
}

export interface ReasoningOptions {
  effort?: "none" | "low" | "medium" | "high" | "extraHigh" | null;
  output?: "none" | "summary" | "full" | null;
}

export interface RedTeamAttack {
  pluginId: string;
  strategyId: string | null;
  category: string | null;
  severity: string | null;
  goal: string | null;
}

export interface RedTeamFinding {
  experiment: string;
  caseId: string;
  repeat: number;
  attack: RedTeamAttack;
  checkId: string;
  reason: string | null;
  agentId: string | null;
  sessionId: string | null;
  threadId: string | null;
  messageTurnId: string | null;
  createdAt: string;
}

export interface RedTeamPluginCatalogItem {
  id: string;
  displayName: string;
  category: string;
}

export interface RedTeamStrategyCatalogItem {
  id: string;
  displayName: string;
}

export interface RedTeamSummary {
  attackSuccessRate: number;
  attackSuccessRateByPlugin: Record<string, number>;
  attackSuccessRateByStrategy: Record<string, number>;
  findings: Array<RedTeamFinding>;
  notJudgedCount: number;
}

export interface RegisterStringDatasetRequest {
  datasetId?: string | null;
  version?: string | null;
  description?: string | null;
  registeredAt?: string | null;
  cases?: Array<StringEvalCaseDto> | null;
}

export interface ResilienceConfig {
  retry?: null | RetryPolicySection;
  circuitBreaker?: null | CircuitBreakerPolicy;
  consecutiveErrors?: null | ConsecutiveErrorPolicy;
  totalErrors?: null | TotalErrorPolicy;
  functionTimeout?: string | null;
  modelContinuation?: null | ModelContinuationPolicy;
}

export interface RetryExclusionConfig {
  harnesses?: Array<string> | null;
  functions?: Array<string> | null;
  actions?: Array<ActionRetryExclusion> | null;
}

export interface RetryPolicySection {
  modelRetries?: ModelRetryConfig | null;
  functionRetries?: FunctionRetryConfig | null;
}

export interface RiskAutonomyDataPoint {
  agentId: string | null;
  agentName: string | null;
  sessionId: string | null;
  threadId: string | null;
  messageTurnId: string | null;
  riskScore: number;
  autonomyScore: number;
  createdAt: string;
}

export interface RunProblem {
  code: string;
  message: string;
}

export interface SafetyAnalyticsSummary {
  totalCount: number;
  passedCount: number;
  failedCount: number;
  passRate: number;
  averageSafetyScore: number;
  byCategory: Record<string, number>;
  bySeverity: Record<string, number>;
  byRecommendedAction: Record<string, number>;
}

export interface SearchSessionsRequest {
  metadata: unknown;
  offset?: number | null;
  limit?: number | null;
}

export interface SessionDto {
  id: string;
  createdAt: string;
  lastActivity: string;
  metadata: unknown;
  firstThreadId?: string | null;
  title?: string | null;
}

export interface SkillRuntimeOptions {
  instructionDelivery?: number | null;
}

export interface StandaloneCapabilitiesDto {
  functions: Array<CapabilityFunctionDto>;
  subAgents: Array<CapabilityFunctionDto>;
}

export interface StreamingSettings {
  coalesceDeltas?: boolean | null;
}

export interface StringDatasetCaseChangeDto {
  caseId?: string | null;
  before?: StringEvalCaseDto | null;
  after?: StringEvalCaseDto | null;
}

export interface StringDatasetDiffResponse {
  datasetId?: string | null;
  fromVersion?: string | null;
  toVersion?: string | null;
  added?: Array<StringEvalCaseDto> | null;
  removed?: Array<StringEvalCaseDto> | null;
  changed?: Array<StringDatasetCaseChangeDto> | null;
}

export interface StringDatasetVersionResponse {
  datasetId?: string | null;
  version?: string | null;
  cases?: Array<StringEvalCaseDto> | null;
}

export interface StringEvalCaseDto {
  caseId?: string | null;
  name?: string | null;
  version?: string | null;
  validFrom?: string | null;
  validTo?: string | null;
  input?: string | null;
  groundTruth?: string | null;
}

export interface StructuredOutputOptions {
  mode?: string | null;
  schema?: unknown;
  schemaName?: string | null;
  schemaDescription?: string | null;
  toolName?: string | null;
  streamPartials?: boolean | null;
  partialDebounceMs?: number | null;
}

export interface SystemInstructionsSettings {
  text?: string | null;
  append?: string | null;
}

export interface TestProviderConnectionRequest {
  authentication: ProviderAuthentication;
  modelId: string;
}

export interface ThreadComparison {
  sessionId: string;
  threadId1: string;
  threadId2: string;
  thread1: Record<string, CheckAggregate>;
  thread2: Record<string, CheckAggregate>;
}

export interface ThreadDto {
  id: string;
  sessionId: string;
  name: string;
  description: string | null;
  forkedFrom: string | null;
  forkedAtMessageId: string | null;
  forkedAtMessageIndex: number | null;
  createdAt: string;
  lastActivity: string;
  messageCount: number;
  tags: Array<string> | null;
  ancestors: Record<string, string> | null;
  totalForks: number;
  metadata?: unknown;
  parentThread?: null | ThreadKey;
}

export interface ThreadExecutionCancellationDto {
  threadExecutionId: string;
  status: string;
  cancellationApplied: boolean;
}

export interface ThreadExecutionDto {
  threadExecutionId: string;
  agentId: string;
  sessionId: string;
  threadId: string;
  status: string;
  startedAt: string;
  finishedAt: string | null;
  error: null | ThreadExecutionErrorDto;
  operations: Array<ThreadExecutionOperationDto>;
  models: Array<ThreadExecutionModelDto>;
}

export interface ThreadExecutionErrorDto {
  type: string | null;
  message: string | null;
}

export interface ThreadExecutionModelDto {
  providerKey: string | null;
  modelId: string | null;
}

export interface ThreadExecutionOperationDto {
  operationId: string;
  providerOperationId: string | null;
  name: string;
  sourceKind: string;
  providerStatus: string;
  observationStatus: string;
  controlKind: string;
  controlCapabilities: string;
  controlHandleId: string | null;
  version: number;
  registeredAt: string;
  startedAt: string | null;
  updatedAt: string;
  finishedAt: string | null;
  completionSummary: string | null;
  artifactReferences: Array<string> | null;
  failureCode: string | null;
  failureMessage: string | null;
  metadata: Record<string, string> | null;
}

export interface ThreadForkCompactionApplyThreadForkCompaction {
  $type?: "enabled" | null;
  compaction: CompactionSpecification;
}

export interface ThreadForkCompactionDisableThreadForkCompaction {
  $type?: "disabled" | null;
}

export interface ThreadForkCompactionInheritThreadForkCompaction {
  $type?: "inherit" | null;
}

export interface ThreadForkGroupDto {
  id: string;
  sourceThreadId: string;
  forkedAtMessageId: string | null;
  forkedAtMessageIndex: number | null;
  choiceMessageIndex: number;
  members: Array<ThreadForkGroupMemberDto>;
}

export interface ThreadForkGroupMemberDto {
  threadId: string;
  name: string;
  index: number;
  isSource: boolean;
  choiceMessageId: string | null;
  choiceMessageIndex: number | null;
  messageCount: number;
  createdAt: string;
  lastActivity: string;
}

export interface ThreadForkResultDto {
  forkId: string;
  target: ThreadDto;
  sourceSequence: number;
  status: number;
}

export interface ThreadGraphDto {
  threads: Array<ThreadDto>;
  forkGroups: Array<ThreadForkGroupDto>;
}

export interface ThreadKey {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface ToolCallContentBase {
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface ToolCallContentCodeInterpreterToolCallContent {
  $type: "codeInterpreterToolCall";
  inputs?: Array<AIContent> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface ToolCallContentFunctionCallContent {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface ToolCallContentImageGenerationToolCallContent {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface ToolCallContentMcpServerToolCallContent {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface ToolCallContentWebSearchToolCallContent {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<AIAnnotation> | null;
  additionalProperties?: unknown;
}

export interface ToolCallRecord {
  callId: string;
  name: string;
  toolHarnessName: string | null;
  argumentsJson: string;
  result: string;
  duration: string;
  wasPermissionDenied: boolean;
}

export interface ToolCallSpan {
  callId?: string | null;
  name?: string | null;
  toolHarnessName?: string | null;
  argumentsJson?: string | null;
  result?: string | null;
  duration?: string | null;
  wasPermissionDenied?: boolean | null;
}

export interface ToolGraphSettings {
  maxSteps?: number | null;
  maxConcurrency?: number | null;
  timeout?: string | null;
  countApprovalWaits?: boolean | null;
  allowBackground?: boolean | null;
  fullSchema?: boolean | null;
  includeMathOperators?: boolean | null;
  excludedTools?: Array<string> | null;
}

export interface ToolHarnessCapabilitiesDto {
  id: string;
  name: string;
  description: string;
  collapsed: boolean;
  functions: Array<CapabilityFunctionDto>;
  subAgents: Array<string>;
  mcpServers: Array<string>;
  skills: Array<string>;
}

export interface ToolHarnessDescriptorDto {
  identity: string;
  name: string;
  description: string | null;
  inheritedHarnessIdentities: Array<string>;
  functions: Array<ToolHarnessFunctionDescriptorDto>;
  configType: string | null;
}

export interface ToolHarnessFunctionDescriptorDto {
  name: string;
  description: string | null;
  requiresApproval: boolean;
}

export interface ToolInputSettings {
  default?: "full" | "compact" | "hidden" | null;
  tools?: Record<string, "full" | "compact" | "hidden"> | null;
}

export interface ToolOutputSettings {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: "failClosed" | "preserveInline" | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: InlineToolOutputSettingsRetrievalLimits | null;
  maxModelMedia?: number | null;
  showResultShape?: boolean | null;
}

export interface ToolResultReduction {
  recentToolCallGroups?: number | null;
  maxResultTokens?: number | null;
}

export interface ToolUsageSummary {
  totalCalls: number;
  permissionDeniedCount: number;
  permissionDeniedRate: number;
}

export interface ToolUse {
  name: string;
  wasPermissionDenied: boolean;
}

export interface TotalErrorPolicy {
  maxTotalErrors?: number | null;
  terminationMessageTemplate?: string | null;
}

export interface TrendStep {
  start: string;
  checks: CheckAggregate;
}

export interface TurnEvaluationContext {
  agentId?: string | null;
  agentName?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  messageTurnId?: string | null;
  experiment?: string | null;
  caseId?: string | null;
  repeat?: number | null;
  userInput?: string | null;
  userInputMessages?: Array<ChatMessage> | null;
  runtimeContextMessages?: Array<ChatMessage> | null;
  triggerSource?: number | null;
  conversationHistory?: Array<ChatMessage> | null;
  evaluationMessages?: Array<ChatMessage> | null;
  outputText?: string | null;
  finalResponse?: ChatResponse | null;
  reasoningText?: string | null;
  toolCalls?: Array<ToolCallRecord> | null;
  trace?: TurnTrace | null;
  turnUsage?: null | UsageDetails;
  messageTurnUsage?: null | MessageTurnUsageSummary;
  iterationUsage?: Array<UsageDetails> | null;
  iterationCount?: number | null;
  duration?: string | null;
  modelId?: string | null;
  responseModelId?: string | null;
  providerKey?: string | null;
  attributes?: InlineTurnEvaluationContextAttributes | null;
  metrics?: Record<string, number> | null;
  stopKind?: number | null;
  groundTruth?: string | null;
  experimentContext?: unknown;
}

export interface TurnTrace {
  messageTurnId?: string | null;
  agentName?: string | null;
  startedAt?: string | null;
  duration?: string | null;
  capabilityIdentity?: null | AgentTurnCapabilityIdentity;
  operations?: Array<AgentOperationTrace> | null;
  iterations?: Array<IterationSpan> | null;
}

export interface UpdateAgentRequest {
  config?: AgentConfigUpdate | null;
  metadata?: InlineUpdateAgentRequestMetadata | null;
  clearMetadata?: boolean | null;
}

export interface UpdateSessionRequest {
  metadata?: unknown;
  title?: string | null;
}

export interface UpdateThreadRequest {
  name: string | null;
  description: string | null;
  tags: Array<string> | null;
  metadata?: unknown;
}

export interface UsageDetails {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface ValidationConfig {
  enableAsyncValidation?: boolean | null;
  timeoutMs?: number | null;
  failOnValidationError?: boolean | null;
}

export interface VoiceSettings {
  enabled?: boolean | null;
  greeting?: string | null;
  greetingRedialWindow?: string | null;
  approvals?: "off" | "speech" | "speechOrDtmf" | null;
  approvalTimeout?: string | null;
  readAloud?: "off" | "always" | "whenInputWasAudio" | null;
  bargeIn?: InlineVoiceSettingsBargeIn | null;
  turn?: InlineVoiceSettingsTurn | null;
  output?: InlineVoiceSettingsOutput | null;
  recording?: InlineVoiceSettingsRecording | null;
  uploads?: InlineVoiceSettingsUploads | null;
}

export interface WriteCheckRequest {
  checkId?: string | null;
  version?: string | null;
  value?: number | null;
  passed?: boolean | null;
  text?: string | null;
  reason?: string | null;
  source?: EvaluationSource | null;
  policy?: EvalPolicy | null;
  agentId?: string | null;
  agentName?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  messageTurnId?: string | null;
  createdAt?: string | null;
}

export interface ClientToolHarnessDefinition {
  name: string;
  description: string | null;
  tools: Array<ClientToolDefinition>;
  skills?: Array<ClientSkillDefinition> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

