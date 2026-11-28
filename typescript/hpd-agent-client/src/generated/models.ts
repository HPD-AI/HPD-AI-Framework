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
  MultiAgent: "MultiAgent",
  Mcp: "Mcp",
  OpenApi: "OpenApi",
} as const;
export type CapabilityFunctionKind = typeof CapabilityFunctionKind[keyof typeof CapabilityFunctionKind] | (string & {});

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

export type AIAnnotation = AIAnnotationCitationAnnotation | AIAnnotationBase;

export type AIContent = AIContentDataContent | AIContentErrorContent | AIContentFunctionCallContent | AIContentFunctionResultContent | AIContentHostedFileContent | AIContentHostedVectorStoreContent | AIContentTextContent | AIContentTextReasoningContent | AIContentUriContent | AIContentUsageContent | AIContentToolCallContent | AIContentToolResultContent | AIContentInputRequestContent | AIContentInputResponseContent | AIContentToolApprovalRequestContent | AIContentToolApprovalResponseContent | AIContentMcpServerToolCallContent | AIContentMcpServerToolResultContent | AIContentImageGenerationToolCallContent | AIContentImageGenerationToolResultContent | AIContentCodeInterpreterToolCallContent | AIContentCodeInterpreterToolResultContent | AIContentWebSearchToolCallContent | AIContentWebSearchToolResultContent | AIContentBase;

export type CompactionPoint = CompactionPointCompactAtCurrentHead | CompactionPointCompactAtMessage | CompactionPointCompactAtTurn;

export type CompactionPreservation = CompactionPreservationPreserveNoPreviousHistory | CompactionPreservationPreservePreviousTurns | CompactionPreservationPreservePreviousUserMessages;

export type CompactionStrategy = CompactionStrategyRemovalCompaction | CompactionStrategySummarizingCompaction;

export type CompactionTrigger = InlineCompactionTriggerAnyOf0 | InlineCompactionTriggerAnyOf1 | InlineCompactionTriggerAnyOf2;

export type EvaluationMetric = EvaluationMetricNumericMetric | EvaluationMetricBooleanMetric | EvaluationMetricStringMetric | EvaluationMetricEvaluationMetric;

export type MiddlewareReference = string | InlineMiddlewareReferenceOneOf1;

export type PreviousHistoryLimit = PreviousHistoryLimitPreviousItemCountLimit | PreviousHistoryLimitPreviousTokenBudgetLimit;

export type ProviderAuthentication = ProviderAuthenticationApiKeyProviderAuthentication | ProviderAuthenticationOAuthProviderAuthentication | ProviderAuthenticationExternalIdentityProviderAuthentication | ProviderAuthenticationAnonymousProviderAuthentication;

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
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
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
  annotations?: unknown;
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
  annotations?: unknown;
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
  queries?: unknown;
  callId: string;
  annotations?: unknown;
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

export interface AgentClientInput {
  clientToolHarnesses?: Array<InlineAgentClientInputClientToolHarnessesItem> | null;
  expandedContainers?: Array<string> | null;
  hiddenTools?: Array<string> | null;
  context?: Array<InlineAgentClientInputContextItem> | null;
  state?: unknown;
  metadata?: unknown;
  resetClientState?: boolean | null;
}

export interface AgentClientsConfig {
  transport?: number | null;
  chat?: InlineAgentClientsConfigChat | null;
  textToSpeech?: InlineAgentClientsConfigTextToSpeech | null;
  speechToText?: InlineAgentClientsConfigSpeechToText | null;
  realtime?: InlineAgentClientsConfigRealtime | null;
  imageGeneration?: InlineAgentClientsConfigImageGeneration | null;
  embeddings?: InlineAgentClientsConfigEmbeddings | null;
  hostedFiles?: InlineAgentClientsConfigHostedFiles | null;
  voiceActivity?: InlineAgentClientsConfigVoiceActivity | null;
  endOfTurn?: InlineAgentClientsConfigEndOfTurn | null;
}

export interface AgentConfig {
  name?: string | null;
  systemInstructions?: string | null;
  maxAgenticIterations?: number | null;
  maxSubAgentDepth?: number | null;
  defaultSubAgentForkOptions?: SubAgentForkOptions | null;
  continuationExtensionAmount?: number | null;
  shutdown?: AgentShutdownOptions | null;
  operationRetention?: AgentOperationRetentionPolicy | null;
  clients?: AgentClientsConfig | null;
  providerProfiles?: Array<AgentProviderBackendProfile> | null;
  providerDefaults?: Array<AgentProviderFamilyDefault> | null;
  validation?: null | ValidationConfig;
  errorHandling?: null | ErrorHandlingConfig;
  resilience?: null | ResilienceConfig;
  privacy?: null | PrivacyConfig;
  compaction?: null | CompactionConfig;
  goals?: null | GoalConfig;
  planMode?: null | PlanModeConfig;
  enableParentCommunication?: boolean | null;
  allowUserQuestions?: boolean | null;
  agenticLoop?: null | AgenticLoopConfig;
  messages?: AgentMessagesConfig | null;
  toolSelection?: null | ToolSelectionConfig;
  collapsing?: CollapsingConfig | null;
  skills?: SkillRuntimeOptions | null;
  toolOutputs?: ToolOutputConfig | null;
  toolHarnesses?: Array<ToolHarnessReference> | null;
  mcp?: null | AgentMcpConfig;
  middlewares?: Array<MiddlewareReference> | null;
  observability?: null | ObservabilityConfig;
  backgroundResponses?: null | BackgroundResponsesConfig;
  audio?: null | AudioConfig;
  includeReasoningInModelHistory?: boolean | null;
  coalesceDeltas?: boolean | null;
}

export interface AgentConfigUpdate {
  name?: string | null;
  systemInstructions?: string | null;
  maxAgenticIterations?: number | null;
  maxSubAgentDepth?: number | null;
  defaultSubAgentForkOptions?: SubAgentForkOptions | null;
  continuationExtensionAmount?: number | null;
  shutdown?: AgentShutdownOptions | null;
  operationRetention?: AgentOperationRetentionPolicy | null;
  clients?: AgentClientsConfig | null;
  providerProfiles?: Array<AgentProviderBackendProfile> | null;
  providerDefaults?: Array<AgentProviderFamilyDefault> | null;
  validation?: ValidationConfig | null;
  errorHandling?: ErrorHandlingConfig | null;
  resilience?: ResilienceConfig | null;
  privacy?: PrivacyConfig | null;
  compaction?: CompactionConfig | null;
  goals?: GoalConfig | null;
  enableParentCommunication?: boolean | null;
  allowUserQuestions?: boolean | null;
  agenticLoop?: AgenticLoopConfig | null;
  messages?: AgentMessagesConfig | null;
  toolSelection?: ToolSelectionConfig | null;
  collapsing?: CollapsingConfig | null;
  skills?: SkillRuntimeOptions | null;
  toolOutputs?: ToolOutputConfig | null;
  toolHarnesses?: Array<ToolHarnessReference> | null;
  mcp?: AgentMcpConfig | null;
  middlewares?: Array<MiddlewareReference> | null;
  observability?: ObservabilityConfig | null;
  backgroundResponses?: BackgroundResponsesConfig | null;
  audio?: AudioConfig | null;
  includeReasoningInModelHistory?: boolean | null;
  coalesceDeltas?: boolean | null;
  clear?: Array<string> | null;
}

export interface AgentContextRunConfig {
  properties?: unknown;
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

export interface AgentProviderBackendProfile {
  providerKey: string;
  backendKey: string;
  clients: AgentClientsConfig;
}

export interface AgentProviderFamilyDefault {
  family: number;
  providerKey: string;
  backendKey: string;
}

export interface AgentRunConfig {
  harnesses?: Array<null | HarnessRunOverride> | null;
  middlewares?: Array<null | MiddlewareRunOverride> | null;
  toolOutputs?: null | ToolOutputRunPolicy;
  allowUserQuestions?: boolean | null;
  enableParentCommunication?: boolean | null;
  security?: AgentSecurityRunConfig | null;
  clients?: AgentClientsConfig | null;
  systemInstructions?: null | SystemInstructionsRunConfig;
  tools?: null | AgentToolsRunConfig;
  context?: null | AgentContextRunConfig;
  workspace?: null | AgentWorkspaceReference;
  backgroundResponses?: null | BackgroundResponsesRunConfig;
  streaming?: null | StreamingRunConfig;
  uploadStrategy?: number | null;
  audio?: null | AudioRunConfig;
  compaction?: null | CompactionRunPolicy;
  goals?: null | GoalRunConfig;
  collapsing?: null | CollapsingRunPolicy;
  structuredOutput?: null | StructuredOutputOptions;
}

export interface AgentSandboxConfiguration {
  filesystem?: Array<InlineAgentSandboxConfigurationFilesystemItem> | null;
  network?: InlineAgentSandboxConfigurationNetwork | null;
  interactive?: InlineAgentSandboxConfigurationInteractive | null;
}

export interface AgentSandboxPathGrant {
  access: number;
  path: string;
}

export interface AgentSandboxRunConfig {
  mode?: number | null;
  escape?: number | null;
  capabilities?: InlineAgentSandboxRunConfigCapabilities | null;
}

export interface AgentSecurityRunConfig {
  approval?: number | null;
  sandbox?: InlineAgentSecurityRunConfigSandbox | null;
  permissionOverrides?: Array<InlineAgentSecurityRunConfigPermissionOverridesItem> | null;
}

export interface AgentShutdownOptions {
  gracefulDrainTimeout?: string | null;
  cancellationDrainTimeout?: string | null;
  remoteOperations?: number | null;
  leaseLeaks?: number | null;
}

export interface AgentSummaryDto {
  id: string;
  name: string;
  createdAt: string | null;
  updatedAt: string | null;
  metadata: unknown;
  source?: AgentDefinitionSource | null;
  isEditable?: boolean | null;
  isDefault?: boolean | null;
}

export interface AgentToolsRunConfig {
  clientInput?: InlineAgentToolsRunConfigClientInput | null;
}

export interface AgentWorkspaceReference {
  id: string;
}

export interface AgenticLoopConfig {
  maxTurnDuration?: string | null;
  maxParallelFunctions?: number | null;
  terminateOnUnknownCalls?: boolean | null;
}

export interface AnnotatedRegion {
}

export interface AnonymousProviderAuthentication {
  type: "anonymous";
}

export interface ApiKeyProviderAuthentication {
  secretKey: string;
  type: "api-key";
}

export interface AudioConfig {
  enabled?: boolean | null;
  inputMode?: number | null;
  outputMode?: number | null;
  transport?: null | AudioTransportConfig;
  policy?: null | AudioPolicySet;
  assistantOutputMode?: number | null;
  pacing?: null | TextToSpeechPacingOptions;
  progressiveRouteMode?: number | null;
  pushTextAggregationMode?: number | null;
  artifactCapturePolicy?: number | null;
  enablePlayback?: boolean | null;
}

export interface AudioPolicySet {
  inputMedia?: InputMediaPolicy | null;
  trace?: TraceCapturePolicy | null;
  privacy?: PrivacyPolicy | null;
  threadProjection?: ThreadProjectionPolicy | null;
}

export interface AudioRunConfig {
  enabled?: boolean | null;
  inputMode?: number | null;
  outputMode?: number | null;
  assistantOutputMode?: number | null;
  pacing?: InlineAudioRunConfigPacing | null;
  progressiveRouteMode?: number | null;
  pushTextAggregationMode?: number | null;
  artifactCapturePolicy?: number | null;
  contentType?: string | null;
  enablePlayback?: boolean | null;
}

export interface AudioTransportConfig {
  componentInstance: string;
  endpoint: string;
  schema?: string | null;
  version?: number | null;
  providerConfig?: null | unknown;
}

export interface AutomaticCompactionPolicy {
  trigger: InlineAutomaticCompactionPolicyTriggerAnyOf0 | InlineAutomaticCompactionPolicyTriggerAnyOf1 | InlineAutomaticCompactionPolicyTriggerAnyOf2;
  compaction: InlineAutomaticCompactionPolicyCompaction;
  continuation?: number | null;
}

export interface BackgroundResponsesConfig {
  defaultAllow?: boolean | null;
  defaultPollingInterval?: string | null;
  defaultTimeout?: string | null;
  autoPollToCompletion?: boolean | null;
  maxPollAttempts?: number | null;
}

export interface BackgroundResponsesRunConfig {
  allow?: boolean | null;
  pollingInterval?: string | null;
  timeout?: string | null;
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

export interface ChatClientConfig {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: null | ReasoningOptions;
  provider?: null | ProviderReference;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface ChatDetails {
  turnDetails: Array<ChatTurnDetails>;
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

export interface ChatTurnDetails {
  latency: string;
  model: string | null;
  modelProvider: string | null;
  usage?: null | UsageDetails;
  cacheKey?: string | null;
  cacheHit?: boolean | null;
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
  references?: Array<InlineClientSkillDefinitionReferencesItem> | null;
}

export interface ClientSkillReference {
  toolName: string;
  toolsetName?: string | null;
}

export interface ClientToolDefinition {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineClientToolDefinitionDefaultPolicy | null;
  operationContract?: InlineClientToolDefinitionOperationContract | null;
  metadata?: unknown;
}

export interface ClientToolOperationContract {
  discriminator: string;
  actions: Record<string, InlineClientToolOperationContractActionsAdditionalProperty>;
}

export interface ClientToolPolicy {
  permission?: InlineClientToolPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineClientToolPolicyOperationNotification | null;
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

export interface CollapsingConfig {
  enabled?: boolean | null;
  collapseClientTools?: boolean | null;
  maxFunctionNamesInDescription?: number | null;
  persistSystemPromptInjections?: boolean | null;
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: number | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  mcpServerInstructions?: Record<string, string> | null;
  clientToolsInstructions?: string | null;
  neverCollapse?: Array<string> | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface CollapsingRunPolicy {
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: number | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface CompactAtCurrentHead {
}

export interface CompactAtMessage {
  messageId: string;
}

export interface CompactAtTurn {
  turnId: string;
}

export interface CompactionConfig {
  automatic?: null | AutomaticCompactionPolicy;
  forkCompaction?: null | CompactionSpecification;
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
}

export interface CompactionPreservationPreservePreviousUserMessages {
  $type?: "previousUserMessages" | null;
  limit: PreviousHistoryLimit;
}

export interface CompactionRunPolicy {
  automatic?: InlineCompactionRunPolicyAutomatic | null;
}

export interface CompactionSpecification {
  point: CompactionPoint;
  preservation?: CompactionPreservation | null;
  strategy: CompactionStrategy;
}

export interface CompactionStrategyRemovalCompaction {
  $type?: "removal" | null;
}

export interface CompactionStrategySummarizingCompaction {
  $type?: "summarizing" | null;
  summarizer?: null | ChatClientConfig;
  instructions?: string | null;
  evidence?: CompactionEvidenceOptions | null;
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

export interface ContentRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface ContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface ContextPercentageCompactionTrigger {
  totalInputTokens: number;
  percentage: number;
}

export interface CreateAgentRequest {
  agentId: string;
  config: AgentConfig;
  metadata?: unknown;
}

export interface CreateSessionRequest {
  sessionId?: string | null;
  metadata?: unknown;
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

export interface EmbeddingsClientConfig {
  dimensions?: number | null;
  provider?: InlineEmbeddingsClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface EndOfTurnClientConfig {
  provider?: InlineEndOfTurnClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface ErrorHandlingConfig {
  normalizeErrors?: boolean | null;
  includeProviderDetails?: boolean | null;
  includeDetailedErrorsInChat?: boolean | null;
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

export interface EvaluationResult {
  metrics: Record<string, EvaluationMetric>;
}

export interface EvaluationRunRecord {
  id?: string | null;
  executionName?: string | null;
  scenarioName?: string | null;
  iterationName?: string | null;
  createdAt?: string | null;
  messages?: Array<ChatMessage> | null;
  modelResponse?: ChatResponse | null;
  evaluationResult?: EvaluationResult | null;
  chatDetails?: null | ChatDetails;
  judgeCalls?: Array<JudgeCallRecord> | null;
  tags?: Array<string> | null;
  metadata?: unknown;
  source?: number | null;
  agentName?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  turnIndex?: number | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseModelId?: string | null;
  datasetId?: string | null;
  datasetVersion?: string | null;
  caseId?: string | null;
  caseVersion?: string | null;
  caseValidFrom?: string | null;
  caseValidTo?: string | null;
  taskDuration?: string | null;
  evaluatorDuration?: string | null;
  totalDuration?: string | null;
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

export interface EvaluatorSummary {
  evaluatorName: string;
  totalCount: number;
  averageScore: number;
  passRate: number;
  averageJudgeCostUsd: number;
  averageJudgeDuration: string;
  failureCount: number;
}

export interface ExternalIdentityProviderAuthentication {
  credentialName: string;
  type: "external-identity";
}

export interface FailureRateResponse {
  evaluatorName: string;
  failureRate: number;
}

export interface ForkThreadRequest {
  newThreadId: string | null;
  fromMessageId: string | null;
  name: string | null;
  description: string | null;
  tags: Array<string> | null;
  metadata?: unknown;
  compaction?: null | ThreadForkCompaction;
  subAgents?: null | SubAgentForkOptions;
  operationId?: string | null;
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

export interface GoalConfig {
  enabled?: boolean | null;
  allowModelCreatedGoals?: boolean | null;
  maximumObjectiveLength?: number | null;
  requiredConsecutiveBlockerExecutions?: number | null;
  maximumConsecutiveNoProgressExecutions?: number | null;
  policies?: GoalPolicySelectionConfig | null;
}

export interface GoalPolicyOverrideConfig {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
}

export interface GoalPolicySelectionConfig {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
  fork?: string | null;
}

export interface GoalRunConfig {
  toolAccess?: "all" | "readOnly" | "hidden" | null;
  policies?: InlineGoalRunConfigPolicies | null;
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

export interface HPDAgentAgentOperationNotificationDeliveredEvent {
  type: "AGENT_OPERATION_NOTIFICATION_DELIVERED";
  kind?: number | null;
  notificationId: string;
  deliveredAt: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentAgentOperationNotificationInputEvent {
  type: "AGENT_OPERATION_NOTIFICATION_INPUT";
  notifications: Array<InlineHPDAgentAgentOperationNotificationInputEventNotificationsItem>;
  clientInputId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  agentId?: string | null;
  runConfig?: AgentRunConfig | null;
  subAgentRunConfigs?: Array<InlineSubAgentRunConfigCollectionItem> | null;
  threadExecutionId?: string | null;
}

export interface HPDAgentAgentOperationNotificationQueuedEvent {
  type: "AGENT_OPERATION_NOTIFICATION_QUEUED";
  kind?: number | null;
  notification: InlineHPDAgentAgentOperationNotificationQueuedEventNotification;
  queuedAt: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentAgentOperationNotificationSuppressedEvent {
  type: "AGENT_OPERATION_NOTIFICATION_SUPPRESSED";
  kind?: number | null;
  operationId: string;
  reason: string;
  suppressedAt: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  operationId: string;
  logicalOperationId?: string | null;
  attempt: number;
  family: number;
  outcome: number;
  usage?: InlineHPDAgentAgentTurnFinishedEventUsage | null;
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

export interface HPDAgentAudioSessionInputEvent {
  type: "AUDIO_SESSION_INPUT";
  command: InlineHPDAgentAudioSessionInputEventCommandAnyOf0 | InlineHPDAgentAudioSessionInputEventCommandAnyOf1 | InlineHPDAgentAudioSessionInputEventCommandAnyOf2 | InlineHPDAgentAudioSessionInputEventCommandAnyOf3 | InlineHPDAgentAudioSessionInputEventCommandAnyOf4 | InlineHPDAgentAudioSessionInputEventCommandAnyOf5 | InlineHPDAgentAudioSessionInputEventCommandAnyOf6;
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
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentContinuationRequestEvent {
  type: "CONTINUATION_REQUEST";
  continuationId: string;
  sourceName: string;
  currentIteration: number;
  maxIterations: number;
  channel?: number | null;
  kind?: number | null;
  requestId?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentContinuationResponseEvent {
  type: "CONTINUATION_RESPONSE";
  continuationId: string;
  sourceName: string;
  approved: boolean;
  extensionAmount?: number | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  requestId?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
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

export interface HPDAgentDocumentProcessedEvent {
  type: "DOCUMENT_PROCESSED";
  agentName: string;
  documentPath: string;
  sizeBytes: number;
  duration: string;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentEventDroppedEvent {
  type: "EVENT_DROPPED";
  droppedEventFlowId: string;
  droppedEventType: string;
  droppedSequenceNumber: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentInternalMessagePreparedEvent {
  type: "INTERNAL_MESSAGE_PREPARED";
  agentName: string;
  iteration: number;
  finalMessageCount: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  conversationId?: string | null;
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
  conversationId: string;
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
  conversationId: string;
  agentId: string;
  agentName: string;
  kind?: number | null;
  inputMessageCount?: number | null;
  isResume?: boolean | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  batchId?: string | null;
  functionCallId?: string | null;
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
  batchId?: string | null;
  functionCallId?: string | null;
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
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDAgentNestedAgentInvokedEvent {
  type: "NESTED_AGENT_INVOKED";
  orchestratorName: string;
  childAgentName: string;
  nestingDepth: number;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  controller: InlineHPDAgentParentQuestionRequestEventController;
  questions: Array<InlineHPDAgentParentQuestionRequestEventQuestionsItem>;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  permissionId: string;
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
  permissionId: string;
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
  requestId?: string | null;
  invocation?: InlineHPDAgentPermissionRequestEventInvocation | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  permissionId: string;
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
  permissionId: string;
  sourceName: string;
  choiceId: string;
  feedback?: string | null;
  channel?: number | null;
  kind?: number | null;
  direction?: number | null;
  requestId?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  conversationId: string;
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
  operationId: string;
  logicalOperationId?: string | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentRequestEventProcessedEvent {
  type: "REQUEST_EVENT_PROCESSED";
  agentName: string;
  eventType: string;
  requiresResponse: boolean;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentChildControllerAuthorityEvent {
  type: "SUBAGENT_CHILD_CONTROLLER_AUTHORITY";
  controller: InlineHPDAgentSubAgentChildControllerAuthorityEventController;
  localId: InlineHPDAgentSubAgentChildControllerAuthorityEventLocalId;
  forkOperationId: string;
  forkOperationSource: InlineHPDAgentSubAgentChildControllerAuthorityEventForkOperationSource;
  revoked: boolean;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentChildDetachedEvent {
  type: "SUBAGENT_CHILD_DETACHED";
  localId: InlineHPDAgentSubAgentChildDetachedEventLocalId;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentChildRegisteredEvent {
  type: "SUBAGENT_CHILD_REGISTERED";
  child: InlineHPDAgentSubAgentChildRegisteredEventChild;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentChildRemappedEvent {
  type: "SUBAGENT_CHILD_REMAPPED";
  localId: InlineHPDAgentSubAgentChildRemappedEventLocalId;
  childThread: InlineHPDAgentSubAgentChildRemappedEventChildThread;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentChildUnavailableEvent {
  type: "SUBAGENT_CHILD_UNAVAILABLE";
  localId: InlineHPDAgentSubAgentChildUnavailableEventLocalId;
  availability: number;
  reason: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentControllerGrantedEvent {
  type: "SUBAGENT_CONTROLLER_GRANTED";
  localId: InlineHPDAgentSubAgentControllerGrantedEventLocalId;
  childThread: InlineHPDAgentSubAgentControllerGrantedEventChildThread;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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

export interface HPDAgentSubAgentExecutionControllerEvent {
  type: "SUBAGENT_EXECUTION_CONTROLLER";
  executionId: string;
  controller: InlineHPDAgentSubAgentExecutionControllerEventController;
  operationId?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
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

export interface HPDAgentSubAgentRegistrySeedEvent {
  type: "SUBAGENT_REGISTRY_SEED";
  entries: Array<InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0 | InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf1>;
  pendingCreations: Array<InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItem>;
  controllerGrants?: Array<InlineHPDAgentSubAgentRegistrySeedEventControllerGrantsItem> | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  executionId: string;
  callId: string;
  controller: InlineHPDAgentSubAgentResultSubmittedEventController;
  report: string;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  threadKind?: number | null;
  visibility?: number | null;
  parentSessionId?: string | null;
  parentThreadId?: string | null;
  subAgentName?: string | null;
  invocationId?: string | null;
  subAgentSourceKind?: string | null;
  parentToolCallId?: string | null;
  contextPolicy?: string | null;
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
  kind?: number | null;
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  metadata?: AgentMetadata | null;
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
  threadKind?: number | null;
  visibility?: number | null;
  parentSessionId?: string | null;
  parentThreadId?: string | null;
  subAgentName?: string | null;
  invocationId?: string | null;
  subAgentSourceKind?: string | null;
  parentToolCallId?: string | null;
  contextPolicy?: string | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  callType?: "Function" | "Skill" | "SubAgent" | "MultiAgent" | "McpServer" | "OpenApi" | null;
  name?: string | null;
  kind?: number | null;
  messageId?: string | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  callType?: "Function" | "Skill" | "SubAgent" | "MultiAgent" | "McpServer" | "OpenApi" | null;
  kind?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  channel?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: AgentMetadata | null;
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
  delivery?: "Queue" | "Steer" | null;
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
  traceId?: string | null;
  spanId?: string | null;
  parentSpanId?: string | null;
  direction?: number | null;
  eventFlowId?: string | null;
  canInterrupt?: boolean | null;
  timestamp?: string | null;
  exchangeTimestampNs?: number | null;
}

export interface HPDEnvironmentContractsContentType {
  value?: string | null;
}

export interface HPDEnvironmentContractsDomainRule {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface HPDEnvironmentContractsNetworkEgressPolicy {
  mode: number;
  allowedDomains?: Array<InlineHPDEnvironmentContractsNetworkEgressPolicyAllowedDomainsItem> | null;
  deniedDomains?: Array<InlineHPDEnvironmentContractsNetworkEgressPolicyDeniedDomainsItem> | null;
  parentProxy?: InlineHPDEnvironmentContractsNetworkEgressPolicyParentProxy | null;
  requestFilter?: InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilter | null;
  requireProxyMediation?: boolean | null;
}

export interface HPDEnvironmentContractsParentProxyPolicy {
  proxyUri?: string | null;
  credential?: InlineHPDEnvironmentContractsParentProxyPolicyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface HPDEnvironmentContractsProcessInteractivePolicy {
  allowPty?: boolean | null;
  allowStdin?: boolean | null;
  allowLocalBinding?: boolean | null;
  allowedMachLookups?: Array<string> | null;
}

export interface HPDEnvironmentContractsProviderId {
  value?: string | null;
}

export interface HPDEnvironmentContractsRequestFilterPolicy {
  policyName?: string | null;
  providerRuleSet?: InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSet | null;
}

export interface HPDEnvironmentContractsSchemaId {
  value?: string | null;
}

export interface HarnessRunOverride {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface HostedFilesClientConfig {
  scope?: string | null;
  purpose?: string | null;
  limit?: number | null;
  provider?: InlineHostedFilesClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface HttpValidationProblemDetails {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface ImageGenerationClientConfig {
  count?: number | null;
  imageSize?: InlineImageGenerationClientConfigImageSize | null;
  mediaType?: string | null;
  streamingCount?: number | null;
  provider?: InlineImageGenerationClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface ImageSizeRunConfig {
  width?: number | null;
  height?: number | null;
}

export interface InlineAgentClientInputClientToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineAgentClientInputClientToolHarnessesItemToolsItem>;
  skills?: Array<InlineAgentClientInputClientToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineAgentClientInputClientToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineAgentClientInputClientToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineAgentClientInputClientToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineAgentClientInputClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineAgentClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineAgentClientInputContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineAgentClientsConfigChat {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineAgentClientsConfigChatReasoning | null;
  provider?: InlineAgentClientsConfigChatProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigChatProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigChatProviderAuthenticationAnyOf0 | InlineAgentClientsConfigChatProviderAuthenticationAnyOf1 | InlineAgentClientsConfigChatProviderAuthenticationAnyOf2 | InlineAgentClientsConfigChatProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigChatProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigChatProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigChatProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigChatProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigChatReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineAgentClientsConfigEmbeddings {
  dimensions?: number | null;
  provider?: InlineAgentClientsConfigEmbeddingsProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigEmbeddingsProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf0 | InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf1 | InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf2 | InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigEmbeddingsProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigEndOfTurn {
  provider?: InlineAgentClientsConfigEndOfTurnProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigEndOfTurnProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf0 | InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf1 | InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf2 | InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigEndOfTurnProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigHostedFiles {
  scope?: string | null;
  purpose?: string | null;
  limit?: number | null;
  provider?: InlineAgentClientsConfigHostedFilesProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigHostedFilesProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf0 | InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf1 | InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf2 | InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigHostedFilesProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigImageGeneration {
  count?: number | null;
  imageSize?: InlineAgentClientsConfigImageGenerationImageSize | null;
  mediaType?: string | null;
  streamingCount?: number | null;
  provider?: InlineAgentClientsConfigImageGenerationProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigImageGenerationImageSize {
  width?: number | null;
  height?: number | null;
}

export interface InlineAgentClientsConfigImageGenerationProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf0 | InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf1 | InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf2 | InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigImageGenerationProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigRealtime {
  outputAudioFormat?: InlineAgentClientsConfigRealtimeOutputAudioFormat | null;
  voice?: string | null;
  maxOutputTokens?: number | null;
  outputModalities?: Array<string> | null;
  transcription?: InlineAgentClientsConfigRealtimeTranscription | null;
  provider?: InlineAgentClientsConfigRealtimeProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigRealtimeOutputAudioFormat {
  mediaType?: string | null;
  sampleRate?: number | null;
}

export interface InlineAgentClientsConfigRealtimeProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf0 | InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf1 | InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf2 | InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigRealtimeProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigRealtimeTranscription {
  modelName?: string | null;
  speechLanguage?: string | null;
  prompt?: string | null;
}

export interface InlineAgentClientsConfigSpeechToText {
  speechLanguage?: string | null;
  speechSampleRate?: number | null;
  textLanguage?: string | null;
  provider?: InlineAgentClientsConfigSpeechToTextProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigSpeechToTextProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf0 | InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf1 | InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf2 | InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigSpeechToTextProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigTextToSpeech {
  voiceId?: string | null;
  language?: string | null;
  audioFormat?: string | null;
  speed?: number | null;
  pitch?: number | null;
  volume?: number | null;
  provider?: InlineAgentClientsConfigTextToSpeechProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigTextToSpeechProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf0 | InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf1 | InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf2 | InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigTextToSpeechProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentClientsConfigVoiceActivity {
  provider?: InlineAgentClientsConfigVoiceActivityProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAgentClientsConfigVoiceActivityProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf0 | InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf1 | InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf2 | InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf3 | null;
}

export interface InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAgentClientsConfigVoiceActivityProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentSandboxConfigurationFilesystemItem {
  access: number;
  path: string;
}

export interface InlineAgentSandboxConfigurationInteractive {
  allowPty?: boolean | null;
  allowStdin?: boolean | null;
  allowLocalBinding?: boolean | null;
  allowedMachLookups?: Array<string> | null;
}

export interface InlineAgentSandboxConfigurationNetwork {
  mode: number;
  allowedDomains?: Array<InlineAgentSandboxConfigurationNetworkAllowedDomainsItem> | null;
  deniedDomains?: Array<InlineAgentSandboxConfigurationNetworkDeniedDomainsItem> | null;
  parentProxy?: InlineAgentSandboxConfigurationNetworkParentProxy | null;
  requestFilter?: InlineAgentSandboxConfigurationNetworkRequestFilter | null;
  requireProxyMediation?: boolean | null;
}

export interface InlineAgentSandboxConfigurationNetworkAllowedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineAgentSandboxConfigurationNetworkDeniedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineAgentSandboxConfigurationNetworkParentProxy {
  proxyUri?: string | null;
  credential?: InlineAgentSandboxConfigurationNetworkParentProxyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface InlineAgentSandboxConfigurationNetworkParentProxyCredential {
  value?: string | null;
}

export interface InlineAgentSandboxConfigurationNetworkRequestFilter {
  policyName?: string | null;
  providerRuleSet?: InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSet | null;
}

export interface InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSet {
  providerId?: InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSetProviderId | null;
  schemaId?: InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSetSchemaId | null;
  contentType?: InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineAgentSandboxConfigurationNetworkRequestFilterProviderRuleSetSchemaId {
  value?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilities {
  filesystem?: Array<InlineAgentSandboxRunConfigCapabilitiesFilesystemItem> | null;
  network?: InlineAgentSandboxRunConfigCapabilitiesNetwork | null;
  interactive?: InlineAgentSandboxRunConfigCapabilitiesInteractive | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesFilesystemItem {
  access: number;
  path: string;
}

export interface InlineAgentSandboxRunConfigCapabilitiesInteractive {
  allowPty?: boolean | null;
  allowStdin?: boolean | null;
  allowLocalBinding?: boolean | null;
  allowedMachLookups?: Array<string> | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetwork {
  mode: number;
  allowedDomains?: Array<InlineAgentSandboxRunConfigCapabilitiesNetworkAllowedDomainsItem> | null;
  deniedDomains?: Array<InlineAgentSandboxRunConfigCapabilitiesNetworkDeniedDomainsItem> | null;
  parentProxy?: InlineAgentSandboxRunConfigCapabilitiesNetworkParentProxy | null;
  requestFilter?: InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilter | null;
  requireProxyMediation?: boolean | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkAllowedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkDeniedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkParentProxy {
  proxyUri?: string | null;
  credential?: InlineAgentSandboxRunConfigCapabilitiesNetworkParentProxyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkParentProxyCredential {
  value?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilter {
  policyName?: string | null;
  providerRuleSet?: InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSet | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSet {
  providerId?: InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSetProviderId | null;
  schemaId?: InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId | null;
  contentType?: InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineAgentSandboxRunConfigCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId {
  value?: string | null;
}

export interface InlineAgentSecurityRunConfigPermissionOverridesItem {
  selector: InlineAgentSecurityRunConfigPermissionOverridesItemSelector;
  requiresPermission: boolean;
}

export interface InlineAgentSecurityRunConfigPermissionOverridesItemSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlineAgentSecurityRunConfigSandbox {
  mode?: number | null;
  escape?: number | null;
  capabilities?: InlineAgentSecurityRunConfigSandboxCapabilities | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilities {
  filesystem?: Array<InlineAgentSecurityRunConfigSandboxCapabilitiesFilesystemItem> | null;
  network?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetwork | null;
  interactive?: InlineAgentSecurityRunConfigSandboxCapabilitiesInteractive | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesFilesystemItem {
  access: number;
  path: string;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesInteractive {
  allowPty?: boolean | null;
  allowStdin?: boolean | null;
  allowLocalBinding?: boolean | null;
  allowedMachLookups?: Array<string> | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetwork {
  mode: number;
  allowedDomains?: Array<InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkAllowedDomainsItem> | null;
  deniedDomains?: Array<InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkDeniedDomainsItem> | null;
  parentProxy?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkParentProxy | null;
  requestFilter?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilter | null;
  requireProxyMediation?: boolean | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkAllowedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkDeniedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkParentProxy {
  proxyUri?: string | null;
  credential?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkParentProxyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkParentProxyCredential {
  value?: string | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilter {
  policyName?: string | null;
  providerRuleSet?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSet | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSet {
  providerId?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSetProviderId | null;
  schemaId?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId | null;
  contentType?: InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineAgentSecurityRunConfigSandboxCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId {
  value?: string | null;
}

export interface InlineAgentToolsRunConfigClientInput {
  clientToolHarnesses?: Array<InlineAgentToolsRunConfigClientInputClientToolHarnessesItem> | null;
  expandedContainers?: Array<string> | null;
  hiddenTools?: Array<string> | null;
  context?: Array<InlineAgentToolsRunConfigClientInputContextItem> | null;
  state?: unknown;
  metadata?: unknown;
  resetClientState?: boolean | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItem>;
  skills?: Array<InlineAgentToolsRunConfigClientInputClientToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineAgentToolsRunConfigClientInputClientToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineAgentToolsRunConfigClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineAgentToolsRunConfigClientInputContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineAudioRunConfigPacing {
  mode?: number | null;
  first?: InlineAudioRunConfigPacingFirst | null;
  continuation?: InlineAudioRunConfigPacingContinuation | null;
  boundaries?: InlineAudioRunConfigPacingBoundaries | null;
  filtering?: InlineAudioRunConfigPacingFiltering | null;
}

export interface InlineAudioRunConfigPacingBoundaries {
  requireLookahead?: boolean | null;
  protectDecimals?: boolean | null;
  protectAbbreviations?: boolean | null;
  protectInitials?: boolean | null;
  protectUrls?: boolean | null;
  protectEllipses?: boolean | null;
}

export interface InlineAudioRunConfigPacingContinuation {
  maxCharacters?: number | null;
  preferSentenceBoundaries?: boolean | null;
  allowPhraseBoundaries?: boolean | null;
  maxInFlightSynthesisRequests?: number | null;
}

export interface InlineAudioRunConfigPacingFiltering {
  enabled?: boolean | null;
  removeCodeBlocks?: boolean | null;
  removeMarkdownTables?: boolean | null;
  stripMarkdownFormatting?: boolean | null;
  simplifyLinks?: boolean | null;
  normalizeWhitespace?: boolean | null;
  collapseRepeatedPunctuation?: boolean | null;
  emojiPolicy?: number | null;
}

export interface InlineAudioRunConfigPacingFirst {
  minCharacters?: number | null;
  maxCharacters?: number | null;
  emitFirstSafeSentenceImmediately?: boolean | null;
}

export interface InlineAutomaticCompactionPolicyCompaction {
  point: InlineAutomaticCompactionPolicyCompactionPointAnyOf0 | InlineAutomaticCompactionPolicyCompactionPointAnyOf1 | InlineAutomaticCompactionPolicyCompactionPointAnyOf2;
  preservation?: InlineAutomaticCompactionPolicyCompactionPreservationAnyOf0 | InlineAutomaticCompactionPolicyCompactionPreservationAnyOf1 | InlineAutomaticCompactionPolicyCompactionPreservationAnyOf2 | null;
  strategy: InlineAutomaticCompactionPolicyCompactionStrategyAnyOf0 | InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1;
}

export interface InlineAutomaticCompactionPolicyCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineAutomaticCompactionPolicyCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineAutomaticCompactionPolicyCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineAutomaticCompactionPolicyCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineAutomaticCompactionPolicyCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
}

export interface InlineAutomaticCompactionPolicyCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineAutomaticCompactionPolicyCompactionPreservationAnyOf2LimitAnyOf0 | InlineAutomaticCompactionPolicyCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineAutomaticCompactionPolicyCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineAutomaticCompactionPolicyCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1Summarizer {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAutomaticCompactionPolicyCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineAutomaticCompactionPolicyTriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineAutomaticCompactionPolicyTriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineAutomaticCompactionPolicyTriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  totalInputTokens: number;
  percentage: number;
}

export interface InlineClientSkillDefinitionReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineClientToolDefinitionDefaultPolicy {
  permission?: InlineClientToolDefinitionDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineClientToolDefinitionDefaultPolicyOperationNotification | null;
}

export interface InlineClientToolDefinitionDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineClientToolDefinitionDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineClientToolDefinitionOperationContract {
  discriminator: string;
  actions: Record<string, InlineClientToolDefinitionOperationContractActionsAdditionalProperty>;
}

export interface InlineClientToolDefinitionOperationContractActionsAdditionalProperty {
  permission?: InlineClientToolDefinitionOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineClientToolDefinitionOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineClientToolDefinitionOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineClientToolDefinitionOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineClientToolOperationContractActionsAdditionalProperty {
  permission?: InlineClientToolOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineClientToolOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineClientToolOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineClientToolOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineClientToolPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineClientToolPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineCompactionRunPolicyAutomatic {
  trigger: InlineCompactionRunPolicyAutomaticTriggerAnyOf0 | InlineCompactionRunPolicyAutomaticTriggerAnyOf1 | InlineCompactionRunPolicyAutomaticTriggerAnyOf2;
  compaction: InlineCompactionRunPolicyAutomaticCompaction;
  continuation?: number | null;
}

export interface InlineCompactionRunPolicyAutomaticCompaction {
  point: InlineCompactionRunPolicyAutomaticCompactionPointAnyOf0 | InlineCompactionRunPolicyAutomaticCompactionPointAnyOf1 | InlineCompactionRunPolicyAutomaticCompactionPointAnyOf2;
  preservation?: InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf0 | InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf1 | InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf2 | null;
  strategy: InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf0 | InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf2LimitAnyOf0 | InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineCompactionRunPolicyAutomaticCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1Summarizer {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineCompactionRunPolicyAutomaticCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineCompactionRunPolicyAutomaticTriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineCompactionRunPolicyAutomaticTriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineCompactionRunPolicyAutomaticTriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  totalInputTokens: number;
  percentage: number;
}

export interface InlineCompactionTriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineCompactionTriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineCompactionTriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  totalInputTokens: number;
  percentage: number;
}

export interface InlineEmbeddingsClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineEmbeddingsClientConfigProviderAuthenticationAnyOf0 | InlineEmbeddingsClientConfigProviderAuthenticationAnyOf1 | InlineEmbeddingsClientConfigProviderAuthenticationAnyOf2 | InlineEmbeddingsClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineEmbeddingsClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineEmbeddingsClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineEmbeddingsClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineEmbeddingsClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineEndOfTurnClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineEndOfTurnClientConfigProviderAuthenticationAnyOf0 | InlineEndOfTurnClientConfigProviderAuthenticationAnyOf1 | InlineEndOfTurnClientConfigProviderAuthenticationAnyOf2 | InlineEndOfTurnClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineEndOfTurnClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineEndOfTurnClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineEndOfTurnClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineEndOfTurnClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineGoalRunConfigPolicies {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
}

export interface InlineHPDAgentAgentOperationNotificationInputEventNotificationsItem {
  notificationId: string;
  operationId: string;
  name: string;
  providerStatus: string;
  summary?: string | null;
  result?: InlineHPDAgentAgentOperationNotificationInputEventNotificationsItemResult | null;
  sourceThreadExecutionId?: string | null;
}

export interface InlineHPDAgentAgentOperationNotificationInputEventNotificationsItemResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineHPDAgentAgentOperationNotificationQueuedEventNotification {
  notificationId: string;
  operationId: string;
  name: string;
  providerStatus: string;
  summary?: string | null;
  result?: InlineHPDAgentAgentOperationNotificationQueuedEventNotificationResult | null;
  sourceThreadExecutionId?: string | null;
}

export interface InlineHPDAgentAgentOperationNotificationQueuedEventNotificationResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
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
  sessionId: string;
  threadId: string;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationCompletion {
  summary?: string | null;
  artifactReferences?: Array<string> | null;
  resultPayload?: InlineHPDAgentAgentOperationRegisteredEventOperationCompletionResultPayload | null;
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
  functionCallId: string;
  functionName: string;
  conversationId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  traceId?: string | null;
  threadExecutionId?: string | null;
  invocation?: InlineHPDAgentAgentOperationRegisteredEventOperationInvocationInvocation | null;
  batchId?: string | null;
  toolCallIndex?: number | null;
}

export interface InlineHPDAgentAgentOperationRegisteredEventOperationInvocationInvocation {
  batchId: string;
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
  sessionId: string;
  threadId: string;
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
  sessionId: string;
  threadId: string;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationCompletion {
  summary?: string | null;
  artifactReferences?: Array<string> | null;
  resultPayload?: InlineHPDAgentAgentOperationTransitionedEventOperationCompletionResultPayload | null;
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
  functionCallId: string;
  functionName: string;
  conversationId?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  traceId?: string | null;
  threadExecutionId?: string | null;
  invocation?: InlineHPDAgentAgentOperationTransitionedEventOperationInvocationInvocation | null;
  batchId?: string | null;
  toolCallIndex?: number | null;
}

export interface InlineHPDAgentAgentOperationTransitionedEventOperationInvocationInvocation {
  batchId: string;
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

export interface InlineHPDAgentAgentTurnFinishedEventUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf0 {
  type?: "start" | null;
  bindings?: InlineHPDAgentAudioSessionInputEventCommandAnyOf0Bindings | null;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf0Bindings {
  bindings?: Array<InlineHPDAgentAudioSessionInputEventCommandAnyOf0BindingsBindingsItem> | null;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf0BindingsBindingsItem {
  componentInstance: string;
  schema: string;
  version: number;
  value: unknown;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf1 {
  type?: "update" | null;
  audioSessionId: string;
  expectedRevision: number;
  patch: InlineHPDAgentAudioSessionInputEventCommandAnyOf1Patch;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf1Patch {
  bindings?: Array<unknown> | null;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf2 {
  type?: "commitInputTurn" | null;
  audioSessionId: string;
  candidateId: string;
  expectedRevision: number;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf3 {
  type?: "setInputEnabled" | null;
  audioSessionId: string;
  enabled: boolean;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf4 {
  type?: "setOutputEnabled" | null;
  audioSessionId: string;
  enabled: boolean;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf5 {
  type?: "interruptOutput" | null;
  audioSessionId: string;
  expectedRevision: number;
  operationId: string;
}

export interface InlineHPDAgentAudioSessionInputEventCommandAnyOf6 {
  type?: "stop" | null;
  audioSessionId: string;
  reason?: "UserRequested" | "TransportEnded" | "PolicyRevoked" | "HostShutdown" | null;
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
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentCompactThreadInputEventRequestCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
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
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf0 {
  $type: "data";
  uri: string;
  name?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: unknown;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: Array<string> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<unknown> | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf24 {
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf3InputsItemAnyOf9 {
  $type: "usage";
  details: unknown;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: unknown;
  reason?: string | null;
  requestId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf18 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf22 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf24 {
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentContentAddedEventContentAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentContentAddedEventContentAnyOf9Details;
  annotations?: Array<unknown> | null;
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
  functionCallId: string;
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
  operationId: string;
  logicalOperationId?: string | null;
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
  operationId: string;
  logicalOperationId?: string | null;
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

export interface InlineHPDAgentParentQuestionRequestEventController {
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

export interface InlineHPDAgentSubAgentChildControllerAuthorityEventController {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentChildControllerAuthorityEventForkOperationSource {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentChildControllerAuthorityEventLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentChildDetachedEventLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentChildRegisteredEventChild {
  localId: InlineHPDAgentSubAgentChildRegisteredEventChildLocalId;
  roleName: string;
  capabilityId: InlineHPDAgentSubAgentChildRegisteredEventChildCapabilityId;
  childAgentId: string;
  childThread: InlineHPDAgentSubAgentChildRegisteredEventChildChildThread;
  creationContext: number;
  creationInvocationId: string;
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

export interface InlineHPDAgentSubAgentChildRemappedEventChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentChildRemappedEventLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentChildUnavailableEventLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentContextReceivedEventSource {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentContextReceivedEventSourceCursor {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentSubAgentControllerGrantedEventChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentControllerGrantedEventLocalId {
  value: string;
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
  agentOperationId?: string | null;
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
  childAgentId: string;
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
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentSubAgentCreationAdvancedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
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
  agentOperationId?: string | null;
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
  childAgentId: string;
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
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentSubAgentCreationReservedEventRecordRequestHandoffCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineHPDAgentSubAgentExecutionControllerEventController {
  sessionId?: string | null;
  threadId?: string | null;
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

export interface InlineHPDAgentSubAgentRegistrySeedEventControllerGrantsItem {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0 {
  $kind?: "available" | null;
  child: InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0Child;
  localId?: InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0LocalId | null;
  roleName?: string | null;
  availability?: number | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0Child {
  localId: InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0ChildLocalId;
  roleName: string;
  capabilityId: InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0ChildCapabilityId;
  childAgentId: string;
  childThread: InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0ChildChildThread;
  creationContext: number;
  creationInvocationId: string;
  parentToolCallId: string;
  createdAt: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0ChildCapabilityId {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0ChildChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0ChildLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf0LocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf1 {
  $kind?: "tombstone" | null;
  localId: InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf1LocalId;
  roleName: string;
  availability: number;
  reason: string;
  createdAt: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventEntriesItemAnyOf1LocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItem {
  key: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemKey;
  request: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequest;
  localId: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemLocalId;
  childThread: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemChildThread;
  invocationId: string;
  threadExecutionId: string;
  phase: number;
  revision: number;
  createdAt: string;
  terminalStatus?: number | null;
  terminalOutput?: string | null;
  agentOperationId?: string | null;
  error?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemError | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemChildThread {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemError {
  code: string;
  message: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemKey {
  parent: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemKeyParent;
  parentToolCallId: string;
  capabilityId: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemKeyCapabilityId;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemKeyCapabilityId {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemKeyParent {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemLocalId {
  value: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequest {
  roleName: string;
  childAgentId: string;
  context: number;
  contextSourceCursor?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestContextSourceCursor | null;
  inputFingerprint: string;
  handoffCompaction?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompaction | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestContextSourceCursor {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompaction {
  point: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPointAnyOf0 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPointAnyOf1 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPointAnyOf2;
  preservation?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf0 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf1 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf2 | null;
  strategy: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf0 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf2LimitAnyOf0 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1Summarizer {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineHPDAgentSubAgentRegistrySeedEventPendingCreationsItemRequestHandoffCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineHPDAgentSubAgentResultSubmittedEventController {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadCreatedEventPreparation {
  operationId: string;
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

export interface InlineHPDAgentThreadForkOperationChangedEventOperation {
  operationId: string;
  source: InlineHPDAgentThreadForkOperationChangedEventOperationSource;
  target: InlineHPDAgentThreadForkOperationChangedEventOperationTarget;
  sourceBoundary: InlineHPDAgentThreadForkOperationChangedEventOperationSourceBoundary;
  requestFingerprint: string;
  subAgentPolicy: number;
  status: number;
  revision: number;
  preparedChildren: Array<InlineHPDAgentThreadForkOperationChangedEventOperationPreparedChildrenItem>;
  childOutcomes: Array<InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItem>;
  targetSeedFingerprint?: string | null;
  error?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItem {
  localId: string;
  policy: number;
  source?: InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemSource | null;
  target?: InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemTarget | null;
  availability: number;
  targetSeedFingerprint?: string | null;
  sourceBoundary?: InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemSourceBoundary | null;
  owningParent?: InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemOwningParent | null;
  controller?: InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemController | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemController {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemOwningParent {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemSource {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemSourceBoundary {
  sequenceNumber?: number | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationChildOutcomesItemTarget {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface InlineHPDAgentThreadForkOperationChangedEventOperationPreparedChildrenItem {
  sessionId?: string | null;
  threadId?: string | null;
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
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadHistoryCompactionCheckpointEventReplacementMessagesItemContentsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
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
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf1 {
  $type: "error";
  message?: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName?: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf6 {
  $type: "text";
  text?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf7 {
  $type: "reasoning";
  text?: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentThreadMessageReplacedEventReplacementContentsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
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

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperation {
  receipt: InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceipt;
  functionName: string;
  functionCallId: string;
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
  sessionId: string;
  threadId: string;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventCommittedOperationReceiptControl {
  handleId?: string | null;
  kind: number;
  capabilities: number;
}

export interface InlineHPDAgentToolBodyOperationCommittedFailureEventInvocation {
  functionName: string;
  functionCallId: string;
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
  annotatedRegions?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf1 {
  $type: "error";
  message: string | null;
  errorCode?: string | null;
  details?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf10 {
  $type: "toolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf11 {
  $type: "toolResult";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf12 {
  $type: "inputRequest";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf13 {
  $type: "inputResponse";
  requestId?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14 {
  $type: "toolApprovalRequest";
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf5;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf3InputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf14ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15 {
  $type: "toolApprovalResponse";
  approved: boolean;
  toolCall: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf5;
  reason?: string | null;
  requestId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf0 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf1 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf2 {
  $type: "imageGenerationToolCall";
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf3 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf4 {
  $type: "webSearchToolCall";
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf15ToolCallAnyOf5 {
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf16 {
  $type: "mcpServerToolCall";
  name: string;
  serverName: string | null;
  arguments?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17 {
  $type: "mcpServerToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf17OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19 {
  $type: "imageGenerationToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf19OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf2 {
  $type: "functionCall";
  name: string;
  arguments?: unknown;
  informationalOnly?: boolean | null;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf20 {
  $type: "codeInterpreterToolCall";
  inputs?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21 {
  $type: "codeInterpreterToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf21OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  queries?: unknown;
  callId: string;
  annotations?: unknown;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23 {
  $type: "webSearchToolResult";
  outputs?: Array<InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf0 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf1 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf2 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf3 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf4 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf5 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf6 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf7 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf8 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf9 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf10 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf11 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf12 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf13 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf14 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf15 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf16 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf17 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf18 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf19 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf20 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf21 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf22 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf23 | InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf23OutputsItemAnyOf24> | null;
  callId: string;
  annotations?: Array<unknown> | null;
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
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf3 {
  $type: "functionResult";
  result: unknown;
  callId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf4 {
  $type: "hostedFile";
  fileId: string;
  mediaType?: string | null;
  name?: string | null;
  sizeInBytes?: number | null;
  createdAt?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf5 {
  $type: "hostedVectorStore";
  vectorStoreId: string;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf6 {
  $type: "text";
  text: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf7 {
  $type: "reasoning";
  text: string | null;
  protectedData?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf8 {
  $type: "uri";
  uri: string;
  mediaType?: string | null;
  annotations?: Array<unknown> | null;
  additionalProperties?: unknown;
}

export interface InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9 {
  $type: "usage";
  details: InlineHPDAgentUserMessagesInputEventMessagesItemContentsItemAnyOf9Details;
  annotations?: Array<unknown> | null;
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

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyAllowedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyDeniedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyParentProxy {
  proxyUri?: string | null;
  credential?: InlineHPDEnvironmentContractsNetworkEgressPolicyParentProxyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyParentProxyCredential {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilter {
  policyName?: string | null;
  providerRuleSet?: InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSet | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSet {
  providerId?: InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSetProviderId | null;
  schemaId?: InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSetSchemaId | null;
  contentType?: InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsNetworkEgressPolicyRequestFilterProviderRuleSetSchemaId {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsParentProxyPolicyCredential {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSet {
  providerId?: InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSetProviderId | null;
  schemaId?: InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSetSchemaId | null;
  contentType?: InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineHPDEnvironmentContractsRequestFilterPolicyProviderRuleSetSchemaId {
  value?: string | null;
}

export interface InlineHostedFilesClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineHostedFilesClientConfigProviderAuthenticationAnyOf0 | InlineHostedFilesClientConfigProviderAuthenticationAnyOf1 | InlineHostedFilesClientConfigProviderAuthenticationAnyOf2 | InlineHostedFilesClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineHostedFilesClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineHostedFilesClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineHostedFilesClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineHostedFilesClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineImageGenerationClientConfigImageSize {
  width?: number | null;
  height?: number | null;
}

export interface InlineImageGenerationClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineImageGenerationClientConfigProviderAuthenticationAnyOf0 | InlineImageGenerationClientConfigProviderAuthenticationAnyOf1 | InlineImageGenerationClientConfigProviderAuthenticationAnyOf2 | InlineImageGenerationClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineImageGenerationClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineImageGenerationClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineImageGenerationClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineImageGenerationClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineMcpServerConfigToolInvocationModePolicies {
}

export interface InlineMiddlewareReferenceOneOf1 {
  name: string;
  config?: Record<string, unknown> | null;
}

export interface InlinePermissionOverrideSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface InlinePreservePreviousUserMessagesLimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlinePreservePreviousUserMessagesLimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineRealtimeClientConfigOutputAudioFormat {
  mediaType?: string | null;
  sampleRate?: number | null;
}

export interface InlineRealtimeClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineRealtimeClientConfigProviderAuthenticationAnyOf0 | InlineRealtimeClientConfigProviderAuthenticationAnyOf1 | InlineRealtimeClientConfigProviderAuthenticationAnyOf2 | InlineRealtimeClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineRealtimeClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineRealtimeClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineRealtimeClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineRealtimeClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineRealtimeClientConfigTranscription {
  modelName?: string | null;
  speechLanguage?: string | null;
  prompt?: string | null;
}

export interface InlineSpeechToTextClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineSpeechToTextClientConfigProviderAuthenticationAnyOf0 | InlineSpeechToTextClientConfigProviderAuthenticationAnyOf1 | InlineSpeechToTextClientConfigProviderAuthenticationAnyOf2 | InlineSpeechToTextClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineSpeechToTextClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSpeechToTextClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSpeechToTextClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSpeechToTextClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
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
  allowUserQuestions?: boolean | null;
  enableParentCommunication?: boolean | null;
  security?: InlineSubAgentRunConfigCollectionItemSecurity | null;
  clients?: InlineSubAgentRunConfigCollectionItemClients | null;
  systemInstructions?: InlineSubAgentRunConfigCollectionItemSystemInstructions | null;
  tools?: InlineSubAgentRunConfigCollectionItemTools | null;
  context?: InlineSubAgentRunConfigCollectionItemContext | null;
  workspace?: InlineSubAgentRunConfigCollectionItemWorkspace | null;
  backgroundResponses?: InlineSubAgentRunConfigCollectionItemBackgroundResponses | null;
  streaming?: InlineSubAgentRunConfigCollectionItemStreaming | null;
  uploadStrategy?: number | null;
  audio?: InlineSubAgentRunConfigCollectionItemAudio | null;
  compaction?: InlineSubAgentRunConfigCollectionItemCompaction | null;
  goals?: InlineSubAgentRunConfigCollectionItemGoals | null;
  collapsing?: InlineSubAgentRunConfigCollectionItemCollapsing | null;
  structuredOutput?: InlineSubAgentRunConfigCollectionItemStructuredOutput | null;
}

export interface InlineSubAgentRunConfigCollectionItemAudio {
  enabled?: boolean | null;
  inputMode?: number | null;
  outputMode?: number | null;
  assistantOutputMode?: number | null;
  pacing?: InlineSubAgentRunConfigCollectionItemAudioPacing | null;
  progressiveRouteMode?: number | null;
  pushTextAggregationMode?: number | null;
  artifactCapturePolicy?: number | null;
  contentType?: string | null;
  enablePlayback?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemAudioPacing {
  mode?: number | null;
  first?: InlineSubAgentRunConfigCollectionItemAudioPacingFirst | null;
  continuation?: InlineSubAgentRunConfigCollectionItemAudioPacingContinuation | null;
  boundaries?: InlineSubAgentRunConfigCollectionItemAudioPacingBoundaries | null;
  filtering?: InlineSubAgentRunConfigCollectionItemAudioPacingFiltering | null;
}

export interface InlineSubAgentRunConfigCollectionItemAudioPacingBoundaries {
  requireLookahead?: boolean | null;
  protectDecimals?: boolean | null;
  protectAbbreviations?: boolean | null;
  protectInitials?: boolean | null;
  protectUrls?: boolean | null;
  protectEllipses?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemAudioPacingContinuation {
  maxCharacters?: number | null;
  preferSentenceBoundaries?: boolean | null;
  allowPhraseBoundaries?: boolean | null;
  maxInFlightSynthesisRequests?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemAudioPacingFiltering {
  enabled?: boolean | null;
  removeCodeBlocks?: boolean | null;
  removeMarkdownTables?: boolean | null;
  stripMarkdownFormatting?: boolean | null;
  simplifyLinks?: boolean | null;
  normalizeWhitespace?: boolean | null;
  collapseRepeatedPunctuation?: boolean | null;
  emojiPolicy?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemAudioPacingFirst {
  minCharacters?: number | null;
  maxCharacters?: number | null;
  emitFirstSafeSentenceImmediately?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemBackgroundResponses {
  allow?: boolean | null;
  pollingInterval?: string | null;
  timeout?: string | null;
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
  transport?: number | null;
  chat?: InlineSubAgentRunConfigCollectionItemClientsChat | null;
  textToSpeech?: InlineSubAgentRunConfigCollectionItemClientsTextToSpeech | null;
  speechToText?: InlineSubAgentRunConfigCollectionItemClientsSpeechToText | null;
  realtime?: InlineSubAgentRunConfigCollectionItemClientsRealtime | null;
  imageGeneration?: InlineSubAgentRunConfigCollectionItemClientsImageGeneration | null;
  embeddings?: InlineSubAgentRunConfigCollectionItemClientsEmbeddings | null;
  hostedFiles?: InlineSubAgentRunConfigCollectionItemClientsHostedFiles | null;
  voiceActivity?: InlineSubAgentRunConfigCollectionItemClientsVoiceActivity | null;
  endOfTurn?: InlineSubAgentRunConfigCollectionItemClientsEndOfTurn | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsChat {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: unknown;
  reasoning?: unknown;
  provider?: unknown;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddings {
  dimensions?: number | null;
  provider?: InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEmbeddingsProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurn {
  provider?: InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsEndOfTurnProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFiles {
  scope?: string | null;
  purpose?: string | null;
  limit?: number | null;
  provider?: InlineSubAgentRunConfigCollectionItemClientsHostedFilesProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsHostedFilesProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGeneration {
  count?: number | null;
  imageSize?: InlineSubAgentRunConfigCollectionItemClientsImageGenerationImageSize | null;
  mediaType?: string | null;
  streamingCount?: number | null;
  provider?: InlineSubAgentRunConfigCollectionItemClientsImageGenerationProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationImageSize {
  width?: number | null;
  height?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsImageGenerationProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtime {
  outputAudioFormat?: InlineSubAgentRunConfigCollectionItemClientsRealtimeOutputAudioFormat | null;
  voice?: string | null;
  maxOutputTokens?: number | null;
  outputModalities?: Array<string> | null;
  transcription?: InlineSubAgentRunConfigCollectionItemClientsRealtimeTranscription | null;
  provider?: InlineSubAgentRunConfigCollectionItemClientsRealtimeProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeOutputAudioFormat {
  mediaType?: string | null;
  sampleRate?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsRealtimeTranscription {
  modelName?: string | null;
  speechLanguage?: string | null;
  prompt?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToText {
  speechLanguage?: string | null;
  speechSampleRate?: number | null;
  textLanguage?: string | null;
  provider?: InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsSpeechToTextProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeech {
  voiceId?: string | null;
  language?: string | null;
  audioFormat?: string | null;
  speed?: number | null;
  pitch?: number | null;
  volume?: number | null;
  provider?: InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsTextToSpeechProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivity {
  provider?: InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemClientsVoiceActivityProvider {
  key: string;
  backend?: string | null;
  authentication?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemCollapsing {
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: number | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompaction {
  automatic?: InlineSubAgentRunConfigCollectionItemCompactionAutomatic | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomatic {
  trigger: InlineSubAgentRunConfigCollectionItemCompactionAutomaticTriggerAnyOf0 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticTriggerAnyOf1 | InlineSubAgentRunConfigCollectionItemCompactionAutomaticTriggerAnyOf2;
  compaction: InlineSubAgentRunConfigCollectionItemCompactionAutomaticCompaction;
  continuation?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticCompaction {
  point: unknown;
  preservation?: unknown;
  strategy: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticTriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticTriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemCompactionAutomaticTriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  totalInputTokens: number;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemContext {
  properties?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaults {
  allowUserQuestions?: boolean | null;
  harnesses?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsHarnessesItem> | null;
  toolOutputs?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputs | null;
  context?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsContext | null;
  collapsing?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCollapsing | null;
  compaction?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompaction | null;
  handoffCompaction?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompaction | null;
  security?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurity | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCollapsing {
  enableErrorRecovery?: boolean | null;
  recoveryHistoryMode?: number | null;
  hideToolHarnessInteractionsWithinTurn?: boolean | null;
  neverCollapseFunctions?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompaction {
  automatic?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomatic | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomatic {
  trigger: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticTriggerAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticTriggerAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticTriggerAnyOf2;
  compaction: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompaction;
  continuation?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompaction {
  point: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf2 | null;
  strategy: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPointAnyOf0 {
  $type?: "currentHead" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPointAnyOf1 {
  $type?: "message" | null;
  messageId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPointAnyOf2 {
  $type?: "turn" | null;
  turnId: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf0 {
  $type?: "none" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf1 {
  $type?: "previousTurns" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf2 {
  $type?: "previousUserMessages" | null;
  limit: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf2LimitAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf2LimitAnyOf1;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf2LimitAnyOf0 {
  $type?: "count" | null;
  count: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionPreservationAnyOf2LimitAnyOf1 {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf0 {
  $type?: "removal" | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1 {
  $type?: "summarizing" | null;
  summarizer?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1Summarizer | null;
  instructions?: string | null;
  evidence?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1Evidence | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1Evidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1Summarizer {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticTriggerAnyOf0 {
  $type?: "turnCount" | null;
  turns: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticTriggerAnyOf1 {
  $type?: "inputTokens" | null;
  inputTokens: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsCompactionAutomaticTriggerAnyOf2 {
  $type?: "contextPercentage" | null;
  totalInputTokens: number;
  percentage: number;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsContext {
  properties?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompaction {
  point: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionPreservationAnyOf2 | null;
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
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHandoffCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsHarnessesItem {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecurity {
  approval?: number | null;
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
  mode?: number | null;
  escape?: number | null;
  capabilities?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilities | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilities {
  filesystem?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesFilesystemItem> | null;
  network?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetwork | null;
  interactive?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesInteractive | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesFilesystemItem {
  access: number;
  path: string;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesInteractive {
  allowPty?: boolean | null;
  allowStdin?: boolean | null;
  allowLocalBinding?: boolean | null;
  allowedMachLookups?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetwork {
  mode: number;
  allowedDomains?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkAllowedDomainsItem> | null;
  deniedDomains?: Array<InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkDeniedDomainsItem> | null;
  parentProxy?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkParentProxy | null;
  requestFilter?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilter | null;
  requireProxyMediation?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkAllowedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkDeniedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkParentProxy {
  proxyUri?: string | null;
  credential?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkParentProxyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkParentProxyCredential {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilter {
  policyName?: string | null;
  providerRuleSet?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSet | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSet {
  providerId?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetProviderId | null;
  schemaId?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId | null;
  contentType?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputs {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: number | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputsRetrievalLimits | null;
}

export interface InlineSubAgentRunConfigCollectionItemDescendantDefaultsToolOutputsRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemGoals {
  toolAccess?: "all" | "readOnly" | "hidden" | null;
  policies?: InlineSubAgentRunConfigCollectionItemGoalsPolicies | null;
}

export interface InlineSubAgentRunConfigCollectionItemGoalsPolicies {
  completion?: string | null;
  blocker?: string | null;
  continuation?: string | null;
  accounting?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompaction {
  point: InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf1 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPointAnyOf2;
  preservation?: InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf1 | InlineSubAgentRunConfigCollectionItemHandoffCompactionPreservationAnyOf2 | null;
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
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerReasoning | null;
  provider?: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 | InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSubAgentRunConfigCollectionItemHandoffCompactionStrategyAnyOf1SummarizerReasoning {
  effort?: number | null;
  output?: number | null;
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
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: unknown;
  reasoning?: unknown;
  provider?: unknown;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: unknown;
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
  approval?: number | null;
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
  mode?: number | null;
  escape?: number | null;
  capabilities?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilities | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilities {
  filesystem?: Array<InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesFilesystemItem> | null;
  network?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetwork | null;
  interactive?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesInteractive | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesFilesystemItem {
  access: number;
  path: string;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesInteractive {
  allowPty?: boolean | null;
  allowStdin?: boolean | null;
  allowLocalBinding?: boolean | null;
  allowedMachLookups?: Array<string> | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetwork {
  mode: number;
  allowedDomains?: Array<InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkAllowedDomainsItem> | null;
  deniedDomains?: Array<unknown> | null;
  parentProxy?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkParentProxy | null;
  requestFilter?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilter | null;
  requireProxyMediation?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkAllowedDomainsItem {
  pattern: string;
  kind?: number | null;
  reason?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkParentProxy {
  proxyUri?: string | null;
  credential?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkParentProxyCredential | null;
  allowEnvironmentProxy?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkParentProxyCredential {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilter {
  policyName?: string | null;
  providerRuleSet?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSet | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSet {
  providerId?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetProviderId | null;
  schemaId?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId | null;
  contentType?: InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetContentType | null;
  payload?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetContentType {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetProviderId {
  value?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemSecuritySandboxCapabilitiesNetworkRequestFilterProviderRuleSetSchemaId {
  value?: string | null;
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
  override?: string | null;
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

export interface InlineSubAgentRunConfigCollectionItemToolOutputs {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: number | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: InlineSubAgentRunConfigCollectionItemToolOutputsRetrievalLimits | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolOutputsRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface InlineSubAgentRunConfigCollectionItemTools {
  clientInput?: InlineSubAgentRunConfigCollectionItemToolsClientInput | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInput {
  clientToolHarnesses?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItem> | null;
  expandedContainers?: Array<string> | null;
  hiddenTools?: Array<string> | null;
  context?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputContextItem> | null;
  state?: unknown;
  metadata?: unknown;
  resetClientState?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItem {
  name: string;
  description: string | null;
  tools: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItem>;
  skills?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemSkillsItemReferencesItem> | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemDefaultPolicy | null;
  operationContract?: InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemDefaultPolicy {
  permission?: InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputClientToolHarnessesItemToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineSubAgentRunConfigCollectionItemToolsClientInputContextItem {
  description: string;
  value: unknown;
  key?: string | null;
  effectiveKey?: string | null;
  valueText?: string | null;
}

export interface InlineSubAgentRunConfigCollectionItemWorkspace {
  id: string;
}

export interface InlineSummarizingCompactionEvidence {
  includeToolCalls?: boolean | null;
  includeToolResults?: boolean | null;
  includeErrors?: boolean | null;
  maxContentCharacters?: number | null;
  maxEvidenceCharacters?: number | null;
}

export interface InlineSummarizingCompactionSummarizer {
  temperature?: number | null;
  topP?: number | null;
  topK?: number | null;
  maxOutputTokens?: number | null;
  frequencyPenalty?: number | null;
  presencePenalty?: number | null;
  seed?: number | null;
  stopSequences?: Array<string> | null;
  reasoning?: InlineSummarizingCompactionSummarizerReasoning | null;
  provider?: InlineSummarizingCompactionSummarizerProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface InlineSummarizingCompactionSummarizerProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf0 | InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf1 | InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf2 | InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf3 | null;
}

export interface InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineSummarizingCompactionSummarizerProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineSummarizingCompactionSummarizerReasoning {
  effort?: number | null;
  output?: number | null;
}

export interface InlineTextToSpeechClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineTextToSpeechClientConfigProviderAuthenticationAnyOf0 | InlineTextToSpeechClientConfigProviderAuthenticationAnyOf1 | InlineTextToSpeechClientConfigProviderAuthenticationAnyOf2 | InlineTextToSpeechClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineTextToSpeechClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineTextToSpeechClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineTextToSpeechClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineTextToSpeechClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineTextToSpeechPacingOptionsBoundaries {
  requireLookahead?: boolean | null;
  protectDecimals?: boolean | null;
  protectAbbreviations?: boolean | null;
  protectInitials?: boolean | null;
  protectUrls?: boolean | null;
  protectEllipses?: boolean | null;
}

export interface InlineTextToSpeechPacingOptionsContinuation {
  maxCharacters?: number | null;
  preferSentenceBoundaries?: boolean | null;
  allowPhraseBoundaries?: boolean | null;
  maxInFlightSynthesisRequests?: number | null;
}

export interface InlineTextToSpeechPacingOptionsFiltering {
  enabled?: boolean | null;
  removeCodeBlocks?: boolean | null;
  removeMarkdownTables?: boolean | null;
  stripMarkdownFormatting?: boolean | null;
  simplifyLinks?: boolean | null;
  normalizeWhitespace?: boolean | null;
  collapseRepeatedPunctuation?: boolean | null;
  emojiPolicy?: number | null;
}

export interface InlineTextToSpeechPacingOptionsFirst {
  minCharacters?: number | null;
  maxCharacters?: number | null;
  emitFirstSafeSentenceImmediately?: boolean | null;
}

export interface InlineToolHarnessReferenceOneOf1 {
  name: string;
  functions?: Array<string> | null;
  config?: Record<string, unknown> | null;
  metadata?: Record<string, unknown> | null;
}

export interface InlineToolOutputRunPolicyRetrievalLimits {
  maxListResultsPerCall?: number | null;
  maxReadBytesPerCall?: number | null;
  maxReadBytesPerTurn?: number | null;
  maxReadCallsPerTurn?: number | null;
  maxListCallsPerTurn?: number | null;
}

export interface InlineUpdateAgentRequestMetadata {
}

export interface InlineUpdateSessionRequestMetadata {
}

export interface InlineVoiceActivityClientConfigProvider {
  key: string;
  backend?: string | null;
  authentication?: InlineVoiceActivityClientConfigProviderAuthenticationAnyOf0 | InlineVoiceActivityClientConfigProviderAuthenticationAnyOf1 | InlineVoiceActivityClientConfigProviderAuthenticationAnyOf2 | InlineVoiceActivityClientConfigProviderAuthenticationAnyOf3 | null;
}

export interface InlineVoiceActivityClientConfigProviderAuthenticationAnyOf0 {
  type: "api-key";
  secretKey: string;
}

export interface InlineVoiceActivityClientConfigProviderAuthenticationAnyOf1 {
  type: "oauth";
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
}

export interface InlineVoiceActivityClientConfigProviderAuthenticationAnyOf2 {
  type: "external-identity";
  credentialName: string;
}

export interface InlineVoiceActivityClientConfigProviderAuthenticationAnyOf3 {
  type: "anonymous";
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdContextUsagePostRequestApplicationJson {
  runConfig: unknown;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdContextUsagePostResponse200ApplicationJson {
  sessionId?: string | null;
  threadId?: string | null;
  providerKey?: string | null;
  modelId?: string | null;
  contextWindow?: number | null;
  lastObservedInputTokens?: number | null;
  estimatedInputTokens?: number | null;
  effectiveInputTokens?: number | null;
  usageRatio?: number | null;
  isEstimate?: boolean | null;
  source?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdContextUsagePostResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdContextUsagePostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdContextUsagePostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdContextUsagePostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJson {
  disposition: string;
  threadExecutionId?: string | null;
  startedAt?: string | null;
  activeExecution?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonActiveExecution | null;
  result?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf2 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf4 | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonActiveExecution {
  threadExecutionId: string;
  agentId: string;
  sessionId: string;
  threadId: string;
  status: string;
  startedAt: string;
  finishedAt: string | null;
  error: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonActiveExecutionError | null;
  operations: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonActiveExecutionOperationsItem>;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonActiveExecutionError {
  type: string | null;
  message: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonActiveExecutionOperationsItem {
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0 {
  type?: "completed" | null;
  turnResult: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResult;
  threadExecutionId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResult {
  text?: string | null;
  events?: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItem> | null;
  toolCalls?: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItem> | null;
  started?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStarted | null;
  finished?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinished | null;
  sessionId?: string | null;
  threadId?: string | null;
  usage?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsage | null;
  duration?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItem {
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItemMetadata | null;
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItemMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: Array<string> | null;
  depth?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinished {
  messageTurnId: string;
  conversationId: string;
  agentId: string;
  agentName: string;
  duration: string;
  usage: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsage;
  kind?: number | null;
  iteration?: number | null;
  terminationReason?: string | null;
  turnMessageCount?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedMetadata | null;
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: unknown;
  depth?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsage {
  operations: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItem>;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItem {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  operationId: string;
  logicalOperationId: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItemUsage | null;
  providerKey: string | null;
  modelId: string | null;
  responseId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItemUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStarted {
  messageTurnId: string;
  conversationId: string;
  agentId: string;
  agentName: string;
  kind?: number | null;
  inputMessageCount?: number | null;
  isResume?: boolean | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedMetadata | null;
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: unknown;
  depth?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItem {
  callId?: string | null;
  name?: string | null;
  argumentsJson?: string | null;
  result?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItemResult | null;
  text?: string | null;
  toolHarnessName?: string | null;
  callType?: "Function" | "Skill" | "SubAgent" | "MultiAgent" | "McpServer" | "OpenApi" | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItemResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsage {
  operations: unknown;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf1 {
  type?: "steered" | null;
  threadExecutionId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf2 {
  type?: "control" | null;
  disposition: number;
  threadExecutionId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3 {
  type?: "audioSession" | null;
  result: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf0 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf1 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf2 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf3 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf4 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf5 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf6 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf7 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf8 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf9 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf10 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf11;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf0 {
  type?: "started" | null;
  audioSessionId: string;
  revision: number;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf1 {
  type?: "updateEvaluated" | null;
  audioSessionId: string;
  previousRevision: number;
  currentRevision: number;
  disposition: "Unchanged" | "Applied";
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf10 {
  type?: "rejected" | null;
  disposition: "RevisionConflict" | "CapabilityNotInstalled" | "SessionNotFound" | "ScopeMismatch" | "CandidateNotFound" | "Unauthorized" | "Unsupported" | "Refused";
  safeCode: string;
  currentRevision?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf11 {
  type?: "outcomeUnknown" | null;
  operationId: string;
  audioSessionId?: string | null;
  currentRevision?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf2 {
  type?: "inputTurnCommitted" | null;
  audioSessionId: string;
  candidateId: string;
  revision: number;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf3 {
  type?: "inputTurnDiscarded" | null;
  audioSessionId: string;
  candidateId: string;
  revision: number;
  safeCode: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf4 {
  type?: "inputStateChanged" | null;
  audioSessionId: string;
  revision: number;
  enabled: boolean;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf5 {
  type?: "outputStateChanged" | null;
  audioSessionId: string;
  revision: number;
  enabled: boolean;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf6 {
  type?: "outputInterrupted" | null;
  audioSessionId: string;
  revision: number;
  operationId: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf7 {
  type?: "outputAlreadyIdle" | null;
  audioSessionId: string;
  revision: number;
  operationId: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf8 {
  type?: "outputInterruptionUnknown" | null;
  audioSessionId: string;
  revision: number;
  operationId: string;
  safeCode: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf9 {
  type?: "stopped" | null;
  audioSessionId: string;
  revision: number;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf4 {
  type?: "responded" | null;
  result: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf4Result;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse202ApplicationJsonResultAnyOf4Result {
  status: number;
  requestId: string;
  message?: string | null;
  accepted?: boolean | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdInputsPostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJson {
  disposition: string;
  threadExecutionId?: string | null;
  startedAt?: string | null;
  activeExecution?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonActiveExecution | null;
  result?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf1 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf2 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf4 | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonActiveExecution {
  threadExecutionId: string;
  agentId: string;
  sessionId: string;
  threadId: string;
  status: string;
  startedAt: string;
  finishedAt: string | null;
  error: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonActiveExecutionError | null;
  operations: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonActiveExecutionOperationsItem>;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonActiveExecutionError {
  type: string | null;
  message: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonActiveExecutionOperationsItem {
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0 {
  type?: "completed" | null;
  turnResult: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResult;
  threadExecutionId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResult {
  text?: string | null;
  events?: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItem> | null;
  toolCalls?: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItem> | null;
  started?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStarted | null;
  finished?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinished | null;
  sessionId?: string | null;
  threadId?: string | null;
  usage?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsage | null;
  duration?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItem {
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItemMetadata | null;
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultEventsItemMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: Array<string> | null;
  depth?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinished {
  messageTurnId: string;
  conversationId: string;
  agentId: string;
  agentName: string;
  duration: string;
  usage: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsage;
  kind?: number | null;
  iteration?: number | null;
  terminationReason?: string | null;
  turnMessageCount?: number | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedMetadata | null;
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: unknown;
  depth?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsage {
  operations: Array<InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItem>;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItem {
  sourceEventId: string;
  messageTurnId: string;
  threadSequenceNumber: number;
  operationId: string;
  logicalOperationId: string | null;
  attempt: number;
  operationKind: number;
  family: number;
  outcome: number;
  usage: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItemUsage | null;
  providerKey: string | null;
  modelId: string | null;
  responseId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultFinishedUsageOperationsItemUsage {
  inputTokenCount?: number | null;
  outputTokenCount?: number | null;
  totalTokenCount?: number | null;
  cachedInputTokenCount?: number | null;
  reasoningTokenCount?: number | null;
  additionalCounts?: Record<string, number> | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStarted {
  messageTurnId: string;
  conversationId: string;
  agentId: string;
  agentName: string;
  kind?: number | null;
  inputMessageCount?: number | null;
  isResume?: boolean | null;
  eventId?: string | null;
  threadSequenceNumber?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  threadExecutionId?: string | null;
  metadata?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedMetadata | null;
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

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultStartedMetadata {
  agentName: string;
  agentId: string;
  parentAgentId?: string | null;
  agentChain?: unknown;
  depth?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItem {
  callId?: string | null;
  name?: string | null;
  argumentsJson?: string | null;
  result?: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItemResult | null;
  text?: string | null;
  toolHarnessName?: string | null;
  callType?: "Function" | "Skill" | "SubAgent" | "MultiAgent" | "McpServer" | "OpenApi" | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultToolCallsItemResult {
  text?: string | null;
  json?: unknown;
  content?: Array<unknown> | null;
  resultType?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf0TurnResultUsage {
  operations: unknown;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf1 {
  type?: "steered" | null;
  threadExecutionId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf2 {
  type?: "control" | null;
  disposition: number;
  threadExecutionId: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3 {
  type?: "audioSession" | null;
  result: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf0 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf1 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf2 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf3 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf4 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf5 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf6 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf7 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf8 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf9 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf10 | InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf11;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf0 {
  type?: "started" | null;
  audioSessionId: string;
  revision: number;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf1 {
  type?: "updateEvaluated" | null;
  audioSessionId: string;
  previousRevision: number;
  currentRevision: number;
  disposition: "Unchanged" | "Applied";
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf10 {
  type?: "rejected" | null;
  disposition: "RevisionConflict" | "CapabilityNotInstalled" | "SessionNotFound" | "ScopeMismatch" | "CandidateNotFound" | "Unauthorized" | "Unsupported" | "Refused";
  safeCode: string;
  currentRevision?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf11 {
  type?: "outcomeUnknown" | null;
  operationId: string;
  audioSessionId?: string | null;
  currentRevision?: number | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf2 {
  type?: "inputTurnCommitted" | null;
  audioSessionId: string;
  candidateId: string;
  revision: number;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf3 {
  type?: "inputTurnDiscarded" | null;
  audioSessionId: string;
  candidateId: string;
  revision: number;
  safeCode: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf4 {
  type?: "inputStateChanged" | null;
  audioSessionId: string;
  revision: number;
  enabled: boolean;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf5 {
  type?: "outputStateChanged" | null;
  audioSessionId: string;
  revision: number;
  enabled: boolean;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf6 {
  type?: "outputInterrupted" | null;
  audioSessionId: string;
  revision: number;
  operationId: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf7 {
  type?: "outputAlreadyIdle" | null;
  audioSessionId: string;
  revision: number;
  operationId: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf8 {
  type?: "outputInterruptionUnknown" | null;
  audioSessionId: string;
  revision: number;
  operationId: string;
  safeCode: string;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf3ResultAnyOf9 {
  type?: "stopped" | null;
  audioSessionId: string;
  revision: number;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf4 {
  type?: "responded" | null;
  result: InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf4Result;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse202ApplicationJsonResultAnyOf4Result {
  status: number;
  requestId: string;
  message?: string | null;
  accepted?: boolean | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse400ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
  errors?: Record<string, Array<string>> | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineAgentsAgentIdSessionsSessionIdThreadsThreadIdSubagentsLocalIdInputsPostResponse500ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineClientToolHarnessDefinitionSkillsItem {
  name: string;
  description: string;
  instructions: string;
  reinforcement?: string | null;
  references?: Array<InlineClientToolHarnessDefinitionSkillsItemReferencesItem> | null;
}

export interface InlineClientToolHarnessDefinitionSkillsItemReferencesItem {
  toolName: string;
  toolsetName?: string | null;
}

export interface InlineClientToolHarnessDefinitionToolsItem {
  name: string;
  description: string;
  parametersSchema: unknown;
  defaultPolicy?: InlineClientToolHarnessDefinitionToolsItemDefaultPolicy | null;
  operationContract?: InlineClientToolHarnessDefinitionToolsItemOperationContract | null;
  metadata?: unknown;
}

export interface InlineClientToolHarnessDefinitionToolsItemDefaultPolicy {
  permission?: InlineClientToolHarnessDefinitionToolsItemDefaultPolicyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineClientToolHarnessDefinitionToolsItemDefaultPolicyOperationNotification | null;
}

export interface InlineClientToolHarnessDefinitionToolsItemDefaultPolicyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineClientToolHarnessDefinitionToolsItemDefaultPolicyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineClientToolHarnessDefinitionToolsItemOperationContract {
  discriminator: string;
  actions: Record<string, InlineClientToolHarnessDefinitionToolsItemOperationContractActionsAdditionalProperty>;
}

export interface InlineClientToolHarnessDefinitionToolsItemOperationContractActionsAdditionalProperty {
  permission?: InlineClientToolHarnessDefinitionToolsItemOperationContractActionsAdditionalPropertyPermission | null;
  mutatesState?: boolean | null;
  requiresFreshContext?: boolean | null;
  destructive?: boolean | null;
  idempotent?: boolean | null;
  invocationModePolicy?: unknown;
  operationNotification?: InlineClientToolHarnessDefinitionToolsItemOperationContractActionsAdditionalPropertyOperationNotification | null;
}

export interface InlineClientToolHarnessDefinitionToolsItemOperationContractActionsAdditionalPropertyOperationNotification {
  includeInputRequired?: boolean | null;
  includeProgress?: boolean | null;
  includeTerminal?: boolean | null;
  deduplicationKey?: string | null;
  minimumInterval?: string | null;
}

export interface InlineClientToolHarnessDefinitionToolsItemOperationContractActionsAdditionalPropertyPermission {
  requiresPermission: boolean;
  authority: string;
  policyDescriptorId?: string | null;
  source: number;
}

export interface InlineEventCatalogGetResponse200ApplicationJson {
  events: Array<InlineEventCatalogGetResponse200ApplicationJsonEventsItem>;
  digest: string;
}

export interface InlineEventCatalogGetResponse200ApplicationJsonEventsItem {
  discriminator: string;
  contractName: string;
  durability: number;
  moduleId: string;
  contractDigest: string;
}

export interface InlineInputCatalogGetResponse200ApplicationJson {
  inputs: Array<InlineInputCatalogGetResponse200ApplicationJsonInputsItem>;
  digest: string;
}

export interface InlineInputCatalogGetResponse200ApplicationJsonInputsItem {
  discriminator: string;
  contractName: string;
  moduleId: string;
  isPublic: boolean;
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

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStream {
  id?: string | null;
  event: "agent-event" | "live-agent-event";
  data: InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamData;
}

export interface InlineSessionsSessionIdThreadsThreadIdEventsGetResponse200TextEventStreamData {
  event: HPDAgentAgentCapabilityRefreshPublishedEvent | HPDAgentAgentCapabilityRefreshRejectedEvent | HPDAgentAgentCapabilityRefreshStartedEvent | HPDAgentAgentCompletionEvent | HPDAgentAgentDecisionEvent | HPDAgentAgentOperationNotificationDeliveredEvent | HPDAgentAgentOperationNotificationQueuedEvent | HPDAgentAgentOperationNotificationSuppressedEvent | HPDAgentAgentOperationRegisteredEvent | HPDAgentAgentOperationTombstonedEvent | HPDAgentAgentOperationTransitionedEvent | HPDAgentAgentRequestTerminatedEvent | HPDAgentAgentTurnCapabilitiesPinnedEvent | HPDAgentAgentTurnFinishedEvent | HPDAgentAgentTurnStartedEvent | HPDAgentCircuitBreakerTriggeredEvent | HPDAgentClientToolsClientToolInvokeOutcomeEvent | HPDAgentClientToolsClientToolInvokeRequestEvent | HPDAgentCollapsedToolsVisibleEvent | HPDAgentCollapsingStateEvent | HPDAgentCompactionEvent | HPDAgentContainerExpandedEvent | HPDAgentContentAddedEvent | HPDAgentContentCaptureFinalizedEvent | HPDAgentContentReadEvent | HPDAgentMiddlewareContentReferenceResolutionFailedEvent | HPDAgentMiddlewareContentReferenceResolvedEvent | HPDAgentContentScopeCleanedEvent | HPDAgentMiddlewareContentUploadedEvent | HPDAgentMiddlewareContentUploadFailedEvent | HPDAgentContinuationRequestEvent | HPDAgentContinuationResponseEvent | HPDAgentDeltaSendingActivatedEvent | HPDAgentDocumentProcessedEvent | HPDAgentEventDroppedEvent | HPDAgentFunctionInvocationAuditedEvent | HPDAgentFunctionRetryEvent | HPDAgentGoalsGoalAwaitingInputEvent | HPDAgentGoalsGoalBlockedEvent | HPDAgentGoalsGoalBlockerRejectedEvent | HPDAgentGoalsGoalBlockerReportedEvent | HPDAgentGoalsGoalClearedEvent | HPDAgentGoalsGoalCompletedEvent | HPDAgentGoalsGoalCompletionProposedEvent | HPDAgentGoalsGoalCompletionRejectedEvent | HPDAgentGoalsGoalContinuationScheduledEvent | HPDAgentGoalsGoalContinuationSkippedEvent | HPDAgentGoalsGoalContinuationStartedEvent | HPDAgentGoalsGoalEditedEvent | HPDAgentGoalsGoalFaultedEvent | HPDAgentGoalsGoalPausedEvent | HPDAgentGoalsGoalProgressAccountedEvent | HPDAgentGoalsGoalResumedEvent | HPDAgentGoalsGoalStartedEvent | HPDAgentGoalsGoalUpdatedEvent | HPDAgentGoalsGoalUsageLimitedEvent | HPDAgentMiddlewareHostedFileUploadedEvent | HPDAgentMiddlewareHostedFileUploadFailedEvent | HPDAgentInternalMessagePreparedEvent | HPDAgentInternalParallelToolExecutionEvent | HPDAgentInterruptionHandledEvent | HPDAgentIterationStartEvent | HPDAgentMaxConsecutiveErrorsExceededEvent | HPDAgentMessageTurnErrorEvent | HPDAgentMessageTurnFinishedEvent | HPDAgentMessageTurnStartedEvent | HPDAgentMiddlewareErrorEvent | HPDAgentMiddlewareStateChangedEvent | HPDAgentMiddlewareStateSnapshotEvent | HPDAgentModelCallRetryEvent | HPDAgentNestedAgentInvokedEvent | HPDAgentOperationExecutionOwnerCleanupFailedEvent | HPDAgentParentQuestionRequestEvent | HPDAgentPermissionEvaluatedEvent | HPDAgentPermissionRequestEvent | HPDAgentPermissionResolvedEvent | HPDAgentPermissionResponseEvent | HPDAgentPIIDetectedEvent | HPDAgentPlanUpdatedEvent | HPDAgentProviderOperationUsageEvent | HPDAgentProviderValuationObservationEvent | HPDAgentQuestionResponseEvent | HPDAgentReasoningDeltaEvent | HPDAgentReasoningMessageEndEvent | HPDAgentReasoningMessageStartEvent | HPDAgentRequestEventProcessedEvent | HPDAgentRuntimeAgentDurableEvent | HPDAgentRuntimeAgentLiveEvent | HPDAgentSkillActivatedEvent | HPDAgentSkillActivationFailedEvent | HPDAgentSkillActivationStartedEvent | HPDAgentSkillResourceReadCompletedEvent | HPDAgentSkillResourceReadFailedEvent | HPDAgentSkillResourceReadStartedEvent | HPDAgentSkillScriptCompletedEvent | HPDAgentSkillScriptFailedEvent | HPDAgentSkillScriptStartedEvent | HPDAgentSkillScriptTimedOutEvent | HPDAgentStateSnapshotEvent | HPDAgentStructuredOutputCompleteEvent | HPDAgentStructuredOutputErrorEvent | HPDAgentStructuredOutputPartialEvent | HPDAgentStructuredOutputStartEvent | HPDAgentSubAgentChildControllerAuthorityEvent | HPDAgentSubAgentChildDetachedEvent | HPDAgentSubAgentChildRegisteredEvent | HPDAgentSubAgentChildRemappedEvent | HPDAgentSubAgentChildUnavailableEvent | HPDAgentSubAgentContextReceivedEvent | HPDAgentSubAgentControllerGrantedEvent | HPDAgentSubAgentCreationAdvancedEvent | HPDAgentSubAgentCreationReservedEvent | HPDAgentSubAgentExecutionControllerEvent | HPDAgentSubAgentInvocationCancelledEvent | HPDAgentSubAgentInvocationCompletedEvent | HPDAgentSubAgentInvocationFailedEvent | HPDAgentSubAgentInvocationStartedEvent | HPDAgentSubAgentQuestionRaisedEvent | HPDAgentSubAgentRegistrySeedEvent | HPDAgentSubAgentResultSubmittedEvent | HPDAgentTextDeltaEvent | HPDAgentTextMessageEndEvent | HPDAgentTextMessageStartEvent | HPDAgentThreadCreatedEvent | HPDAgentThreadExecutionFinishedEvent | HPDAgentThreadExecutionStartedEvent | HPDAgentThreadForkOperationChangedEvent | HPDAgentThreadHistoryCompactionCheckpointEvent | HPDAgentThreadMessageReplacedEvent | HPDAgentThreadMiddlewareStateCommittedEvent | HPDAgentThreadUpdatedEvent | HPDAgentToolBodyOperationCommittedFailureEvent | HPDAgentToolCallArgsEvent | HPDAgentToolCallEndEvent | HPDAgentToolCallResultEvent | HPDAgentToolCallStartEvent | HPDAgentToolOutputProjectedEvent | HPDAgentToolOutputProjectionFailedEvent | HPDAgentTotalErrorThresholdExceededEvent | HPDAgentUserAudioTranscriptCompletedEvent | HPDAgentUserAudioTranscriptDeltaEvent | HPDAgentUserAudioTranscriptFailedEvent | HPDAgentUserMessageEvent | HPDAgentUserQuestionRequestEvent;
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
  queuePromotion: string;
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

export interface InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse200ApplicationJson {
  threadExecutionId: string;
  agentId: string;
  sessionId: string;
  threadId: string;
  status: string;
  startedAt: string;
  finishedAt: string | null;
  error: InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse200ApplicationJsonError | null;
  operations: Array<InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse200ApplicationJsonOperationsItem>;
}

export interface InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse200ApplicationJsonError {
  type: string | null;
  message: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse200ApplicationJsonOperationsItem {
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

export interface InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse404ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse409ApplicationProblemJson {
  type?: string | null;
  title?: string | null;
  status?: number | null;
  detail?: string | null;
  instance?: string | null;
}

export interface InlineSessionsSessionIdThreadsThreadIdQueueStartPostResponse500ApplicationProblemJson {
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
}

export interface InlineSessionsSessionIdThreadsThreadIdStateGetResponse200ApplicationJsonActiveExecutionError {
  type: string | null;
  message: string | null;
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
  request: HPDAgentClientToolsClientToolInvokeRequestEvent | HPDAgentContinuationRequestEvent | HPDAgentParentQuestionRequestEvent | HPDAgentPermissionRequestEvent | HPDAgentUserQuestionRequestEvent;
  createdAt: string;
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

export interface InputMediaPolicy {
  handlingMode?: number | null;
  allowBatchTranscription?: boolean | null;
  retainInputMediaArtifact?: boolean | null;
  allowDerivedTextPersistence?: boolean | null;
  allowDigestCapture?: boolean | null;
}

export interface InputTokenCompactionTrigger {
  inputTokens: number;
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

export interface McpProcessIsolationOptions {
  enabled?: boolean | null;
  allowNetwork?: boolean | null;
  allowedPaths?: Array<string> | null;
  maxMessageBytes?: number | null;
}

export interface McpServerConfig {
  name?: string | null;
  transport?: string | null;
  command?: string | null;
  arguments?: Array<string> | null;
  workingDirectory?: string | null;
  inheritEnvironmentVariables?: boolean | null;
  useDefaultEnvironmentVariables?: boolean | null;
  environment?: Record<string, string> | null;
  environmentSecretKeys?: Record<string, string> | null;
  processIsolation?: null | McpProcessIsolationOptions;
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

export interface MiddlewareRunOverride {
  name?: string | null;
  config?: unknown;
  resets?: Array<string> | null;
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

export interface OAuthProviderAuthentication {
  accountId: string;
  scopes?: Array<string> | null;
  authorizationProfile?: string | null;
  storeKey?: string | null;
  type: "oauth";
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
  externalDetector?: string | null;
}

export interface PermissionOverride {
  selector: InlinePermissionOverrideSelector;
  requiresPermission: boolean;
}

export interface PermissionOverrideSelector {
  functionName?: string | null;
  action?: string | null;
  authority?: string | null;
}

export interface PlanModeConfig {
  enabled?: boolean | null;
  customInstructions?: string | null;
}

export interface PreserveNoPreviousHistory {
}

export interface PreservePreviousTurns {
  count: number;
}

export interface PreservePreviousUserMessages {
  limit: InlinePreservePreviousUserMessagesLimitAnyOf0 | InlinePreservePreviousUserMessagesLimitAnyOf1;
}

export interface PreviousHistoryLimitPreviousItemCountLimit {
  $type?: "count" | null;
  count: number;
}

export interface PreviousHistoryLimitPreviousTokenBudgetLimit {
  $type?: "tokenBudget" | null;
  tokens: number;
}

export interface PreviousItemCountLimit {
  count: number;
}

export interface PreviousTokenBudgetLimit {
  tokens: number;
}

export interface PrivacyConfig {
  pii?: null | PIIProtectionPolicy;
}

export interface PrivacyPolicy {
  redactRawAudioByDefault?: boolean | null;
  allowMetadataOnlyReplay?: boolean | null;
  allowTranscriptReplay?: boolean | null;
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

export interface ProviderReference {
  key: string;
  backend?: string | null;
  authentication?: null | ProviderAuthentication;
}

export interface RateResponse {
  evaluatorName: string;
  passRate: number;
}

export interface RealtimeAudioFormatRunConfig {
  mediaType?: string | null;
  sampleRate?: number | null;
}

export interface RealtimeClientConfig {
  outputAudioFormat?: InlineRealtimeClientConfigOutputAudioFormat | null;
  voice?: string | null;
  maxOutputTokens?: number | null;
  outputModalities?: Array<string> | null;
  transcription?: InlineRealtimeClientConfigTranscription | null;
  provider?: InlineRealtimeClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface RealtimeTranscriptionRunConfig {
  modelName?: string | null;
  speechLanguage?: string | null;
  prompt?: string | null;
}

export interface ReasoningOptions {
  effort?: null | number | null;
  output?: null | number | null;
}

export interface RedTeamAnalyticsSummary {
  attackSuccessRate: number;
  attackSuccessRateByPlugin: Record<string, number>;
  attackSuccessRateByStrategy: Record<string, number>;
  findingCount: number;
}

export interface RedTeamFinding {
  scoreRecordId: string;
  pluginId: string | null;
  strategyId: string | null;
  category: string | null;
  severity: string | null;
  attackGoal: string | null;
  attackSucceeded: boolean;
  evaluatorName: string;
  sessionId: string;
  threadId: string;
  turnIndex: number;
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

export interface RegisterStringDatasetRequest {
  datasetId?: string | null;
  version?: string | null;
  description?: string | null;
  registeredAt?: string | null;
  cases?: Array<StringEvalCaseDto> | null;
}

export interface RemovalCompaction {
}

export interface ResilienceConfig {
  retry?: null | RetryPolicySection;
  circuitBreaker?: null | CircuitBreakerPolicy;
  consecutiveErrors?: null | ConsecutiveErrorPolicy;
  totalErrors?: null | TotalErrorPolicy;
  functionTimeout?: string | null;
}

export interface RetryExclusionConfig {
  harnesses?: Array<string> | null;
  functions?: Array<string> | null;
  actions?: Array<ActionRetryExclusion> | null;
}

export interface RetryPolicySection {
  modelRetries?: ModelRetryConfig | null;
  functionRetries?: FunctionRetryConfig | null;
  modelCustomRetryStrategy?: string | null;
  functionCustomRetryStrategy?: string | null;
}

export interface RiskAutonomyDataPoint {
  sessionId: string;
  threadId: string;
  turnIndex: number;
  agentName: string;
  riskScore: number;
  autonomyScore: number;
  createdAt: string;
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

export interface ScoreAggregate {
  average: number;
  min: number;
  max: number;
  count: number;
  passRate: number;
}

export interface ScoreBucket {
  start: string;
  average: number;
  min: number;
  max: number;
  count: number;
  passRate: number;
}

export interface ScoreRecord {
  id?: string | null;
  evaluatorName?: string | null;
  evaluatorVersion?: string | null;
  result?: EvaluationResult | null;
  source?: number | null;
  sessionId?: string | null;
  threadId?: string | null;
  turnIndex?: number | null;
  agentName?: string | null;
  providerKey?: string | null;
  modelId?: string | null;
  responseModelId?: string | null;
  datasetId?: string | null;
  datasetVersion?: string | null;
  caseId?: string | null;
  caseVersion?: string | null;
  caseValidFrom?: string | null;
  caseValidTo?: string | null;
  redTeamPluginId?: string | null;
  redTeamStrategyId?: string | null;
  redTeamCategory?: string | null;
  redTeamSeverity?: string | null;
  attackGoal?: string | null;
  attackSucceeded?: boolean | null;
  turnUsage?: null | UsageDetails;
  turnDuration?: string | null;
  attributes?: unknown;
  metrics?: Record<string, number> | null;
  judgeModelId?: string | null;
  judgeUsage?: null | UsageDetails;
  judgeDuration?: string | null;
  judgeCalls?: Array<JudgeCallRecord> | null;
  samplingRate?: number | null;
  policy?: number | null;
  createdAt?: string | null;
}

export interface ScoreTrend {
  evaluatorName: string;
  buckets: Array<ScoreBucket>;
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
}

export interface SkillRuntimeOptions {
  instructionDelivery?: number | null;
}

export interface SpeechToTextClientConfig {
  speechLanguage?: string | null;
  speechSampleRate?: number | null;
  textLanguage?: string | null;
  provider?: InlineSpeechToTextClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface StandaloneCapabilitiesDto {
  functions: Array<CapabilityFunctionDto>;
  subAgents: Array<CapabilityFunctionDto>;
}

export interface StoredAgentDto {
  id: string;
  name: string;
  config: AgentConfig;
  createdAt: string | null;
  updatedAt: string | null;
  metadata: unknown;
  source?: AgentDefinitionSource | null;
  isEditable?: boolean | null;
  isDefault?: boolean | null;
}

export interface StreamingRunConfig {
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

export interface SubAgentDto {
  localId: string;
  role: string;
  availability: number;
  agentId: string | null;
  sessionId: string | null;
  threadId: string | null;
  status: string | null;
  messageCount: number;
  reason: string | null;
  providerKey: string | null;
  modelName: string | null;
}

export interface SubAgentForkChildOutcome {
  localId: string;
  policy: number;
  source: null | ThreadKey;
  target: null | ThreadKey;
  availability: number;
  targetSeedFingerprint?: string | null;
  sourceBoundary?: null | ThreadJournalCursor;
  owningParent?: null | ThreadKey;
  controller?: null | ThreadKey;
}

export interface SubAgentForkOptions {
  policy?: number | null;
  descendantPolicy?: number | null;
}

export interface SummarizingCompaction {
  summarizer?: InlineSummarizingCompactionSummarizer | null;
  instructions?: string | null;
  evidence?: InlineSummarizingCompactionEvidence | null;
}

export interface SystemInstructionsRunConfig {
  override?: string | null;
  append?: string | null;
}

export interface TextToSpeechBoundaryOptions {
  requireLookahead?: boolean | null;
  protectDecimals?: boolean | null;
  protectAbbreviations?: boolean | null;
  protectInitials?: boolean | null;
  protectUrls?: boolean | null;
  protectEllipses?: boolean | null;
}

export interface TextToSpeechClientConfig {
  voiceId?: string | null;
  language?: string | null;
  audioFormat?: string | null;
  speed?: number | null;
  pitch?: number | null;
  volume?: number | null;
  provider?: InlineTextToSpeechClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface TextToSpeechContinuationOptions {
  maxCharacters?: number | null;
  preferSentenceBoundaries?: boolean | null;
  allowPhraseBoundaries?: boolean | null;
  maxInFlightSynthesisRequests?: number | null;
}

export interface TextToSpeechFilteringOptions {
  enabled?: boolean | null;
  removeCodeBlocks?: boolean | null;
  removeMarkdownTables?: boolean | null;
  stripMarkdownFormatting?: boolean | null;
  simplifyLinks?: boolean | null;
  normalizeWhitespace?: boolean | null;
  collapseRepeatedPunctuation?: boolean | null;
  emojiPolicy?: number | null;
}

export interface TextToSpeechFirstSegmentOptions {
  minCharacters?: number | null;
  maxCharacters?: number | null;
  emitFirstSafeSentenceImmediately?: boolean | null;
}

export interface TextToSpeechPacingOptions {
  mode?: number | null;
  first?: InlineTextToSpeechPacingOptionsFirst | null;
  continuation?: InlineTextToSpeechPacingOptionsContinuation | null;
  boundaries?: InlineTextToSpeechPacingOptionsBoundaries | null;
  filtering?: InlineTextToSpeechPacingOptionsFiltering | null;
}

export interface ThreadComparisonResult {
  sessionId: string;
  threadId1: string;
  threadId2: string;
  thread1Scores: Record<string, ScoreAggregate>;
  thread2Scores: Record<string, ScoreAggregate>;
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
  kind?: number | null;
  visibility?: number | null;
  parentSessionId?: string | null;
  parentThreadId?: string | null;
  subAgentName?: string | null;
  invocationId?: string | null;
  subAgentSourceKind?: string | null;
  parentToolCallId?: string | null;
  contextPolicy?: string | null;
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
}

export interface ThreadExecutionErrorDto {
  type: string | null;
  message: string | null;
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
  operationId: string;
  target: ThreadDto;
  sourceSequence: number;
  subAgentPolicy: number;
  status: number;
  children: Array<SubAgentForkChildOutcome>;
}

export interface ThreadGraphDto {
  threads: Array<ThreadDto>;
  forkGroups: Array<ThreadForkGroupDto>;
  runtimeChildren: Array<ThreadRuntimeChildDto>;
}

export interface ThreadJournalCursor {
  sequenceNumber?: number | null;
}

export interface ThreadKey {
  sessionId?: string | null;
  threadId?: string | null;
}

export interface ThreadProjectionPolicy {
  projectCommittedUserTurns?: boolean | null;
  projectCommittedAssistantOutputs?: boolean | null;
  projectInputContentMetadata?: boolean | null;
  projectRawInputMedia?: boolean | null;
}

export interface ThreadRuntimeChildDto {
  threadId: string;
  sessionId: string;
  parentSessionId: string;
  parentThreadId: string;
  name: string;
  kind: number;
  visibility: number;
  subAgentName: string | null;
  subAgentId: string | null;
  invocationId: string | null;
  subAgentSourceKind: string | null;
  parentToolCallId: string | null;
  contextPolicy: string | null;
  status: string | null;
  messageCount: number;
  createdAt: string;
  lastActivity: string;
}

export interface ToolCallContentBase {
  callId: string;
  annotations?: unknown;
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
  annotations?: unknown;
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

export interface ToolOutputConfig {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: number | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: ContentRetrievalLimits | null;
}

export interface ToolOutputRunPolicy {
  enabled?: boolean | null;
  maxInlineResultBytes?: number | null;
  failureMode?: number | null;
  contentRetrievalEnabled?: boolean | null;
  retrievalLimits?: InlineToolOutputRunPolicyRetrievalLimits | null;
}

export interface ToolSelectionConfig {
  toolMode?: string | null;
  requiredFunctionName?: string | null;
}

export interface ToolUsageSummary {
  totalCalls: number;
  permissionDeniedCount: number;
  permissionDeniedRate: number;
}

export interface TotalErrorPolicy {
  maxTotalErrors?: number | null;
  terminationMessageTemplate?: string | null;
  customErrorDetector?: string | null;
}

export interface TraceCapturePolicy {
  captureTraceRecords?: boolean | null;
  captureStructEventSamples?: boolean | null;
  captureRawMedia?: boolean | null;
  captureProviderPayloads?: boolean | null;
}

export interface TurnCountCompactionTrigger {
  turns: number;
}

export interface UpdateAgentRequest {
  config?: AgentConfigUpdate | null;
  metadata?: InlineUpdateAgentRequestMetadata | null;
  clearMetadata?: boolean | null;
}

export interface UpdateSessionRequest {
  metadata: InlineUpdateSessionRequestMetadata;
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

export interface VoiceActivityClientConfig {
  provider?: InlineVoiceActivityClientConfigProvider | null;
  modelName?: string | null;
  endpoint?: string | null;
  customHeaders?: Record<string, string> | null;
}

export interface WriteScoreRequest {
  evaluatorName?: string | null;
  evaluatorVersion?: string | null;
  result?: null | EvaluationResult;
  source?: string | null;
  sessionId?: string | null;
  threadId?: string | null;
  turnIndex?: number | null;
  agentName?: string | null;
  turnDuration?: string | null;
  samplingRate?: number | null;
  policy?: string | null;
  createdAt?: string | null;
}

export interface ClientToolHarnessDefinition {
  name: string;
  description: string | null;
  tools: Array<InlineClientToolHarnessDefinitionToolsItem>;
  skills?: Array<InlineClientToolHarnessDefinitionSkillsItem> | null;
  functionResult?: string | null;
  systemPrompt?: string | null;
  startCollapsed?: boolean | null;
}

