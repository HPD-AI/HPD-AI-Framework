using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using EventChannel = HPD.Events.EventChannel;
using EventDirection = HPD.Events.EventDirection;

namespace HPD.Agent.Serialization;

/// <summary>
/// Source generator context for Native AOT compatible event serialization.
/// All framework event types must be registered here for proper serialization.
/// </summary>
/// <remarks>
/// <para>
/// This context uses System.Text.Json source generation for:
/// - Zero reflection overhead
/// - Faster startup time
/// - Smaller binary size
/// - Native AOT compatibility
/// </para>
/// <para>
/// Custom events defined by users are auto-registered via the CustomEventSourceGenerator.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false
)]
// Base types
[JsonSerializable(typeof(UnrecognizedAgentEvent))]
[JsonSerializable(typeof(PermissionResolvedEvent))]
[JsonSerializable(typeof(AgentMetadata))]
[JsonSerializable(typeof(AgentEventCatalog))]
[JsonSerializable(typeof(AgentEventCatalogEntry))]
[JsonSerializable(typeof(AgentMessageSource))]
[JsonSerializable(typeof(AgentMessageVisibility))]
[JsonSerializable(typeof(AgentMessagePersistence))]
[JsonSerializable(typeof(ThreadCompactionRequest))]
[JsonSerializable(typeof(ClientTools.ClientToolOperationOutcomeState))]
[JsonSerializable(typeof(CompactionPointDescriptor))]
[JsonSerializable(typeof(CompactionPreservationDescriptor))]
[JsonSerializable(typeof(CompactionStrategyDescriptor))]
[JsonSerializable(typeof(HarnessRunOverride))]
[JsonSerializable(typeof(MiddlewareRunOverride))]
[JsonSerializable(typeof(List<MiddlewareRunOverride>))]
[JsonSerializable(typeof(ToolOutputSettings))]
[JsonSerializable(typeof(ToolInputSettings))]
[JsonSerializable(typeof(ToolOutputFailureMode))]
[JsonSerializable(typeof(ContentRetrievalLimits))]
[JsonSerializable(typeof(ContentResult))]
[JsonSerializable(typeof(ContentListResult))]
[JsonSerializable(typeof(ContentStatResult))]
[JsonSerializable(typeof(ContentToolReadResult))]
[JsonSerializable(typeof(StoredContentReferenceContent))]
[JsonSerializable(typeof(List<HarnessRunOverride>))]
[JsonSerializable(typeof(List<List<HarnessRunOverride>>))]
[JsonSerializable(typeof(AgentRunConfig))]
[JsonSerializable(typeof(ClientsSettings))]
[JsonSerializable(typeof(SystemInstructionsSettings))]
[JsonSerializable(typeof(AgentToolsSettings))]
[JsonSerializable(typeof(AgentContextSettings))]
[JsonSerializable(typeof(StreamingSettings))]
[JsonSerializable(typeof(AgentSecuritySettings))]
[JsonSerializable(typeof(AgentSandboxSettings))]
[JsonSerializable(typeof(HPD.Agent.Goals.GoalSettings))]
[JsonSerializable(typeof(HPD.Agent.Goals.GoalPolicySettings))]
[JsonSerializable(typeof(HPD.Agent.Permissions.PermissionOverride))]
[JsonSerializable(typeof(AgentApprovalPolicy))]
[JsonSerializable(typeof(AgentSandboxEscapePolicy))]
[JsonSerializable(typeof(CompactionSettings))]
[JsonSerializable(typeof(CollapsingSettings))]
[JsonSerializable(typeof(ToolGraphSettings))]
[JsonSerializable(typeof(EnvironmentSettings))]
[JsonSerializable(typeof(ContainerRecoveryHistoryMode))]
[JsonSerializable(typeof(CompactionSpecification))]
[JsonSerializable(typeof(AutomaticCompactionPolicy))]
[JsonSerializable(typeof(ThreadContextUsage))]
[JsonSerializable(typeof(VoiceSettings))]
[JsonSerializable(typeof(VoiceBargeInSettings))]
[JsonSerializable(typeof(VoiceTurnSettings))]
[JsonSerializable(typeof(VoicePreemptiveSettings))]
[JsonSerializable(typeof(VoiceOutputSettings))]
[JsonSerializable(typeof(VoiceRecordingSettings))]
[JsonSerializable(typeof(VoiceUploadsSettings))]
[JsonSerializable(typeof(ChatClientSettings))]
[JsonSerializable(typeof(RealtimeClientSettings))]
[JsonSerializable(typeof(ImageGenerationClientSettings))]
[JsonSerializable(typeof(EmbeddingsClientSettings))]
[JsonSerializable(typeof(TextToSpeechClientSettings))]
[JsonSerializable(typeof(SpeechToTextClientSettings))]
[JsonSerializable(typeof(HostedFilesClientSettings))]
[JsonSerializable(typeof(DecisionClientSettings))]
[JsonSerializable(typeof(ModelCatalogClientSettings))]
[JsonSerializable(typeof(VoiceActivityClientSettings))]
[JsonSerializable(typeof(EndOfTurnClientSettings))]
[JsonSerializable(typeof(RealtimeAudioFormatSettings))]
[JsonSerializable(typeof(RealtimeTranscriptionSettings))]
[JsonSerializable(typeof(ImageSizeSettings))]
[JsonSerializable(typeof(ReasoningOptions))]
[JsonSerializable(typeof(ChatMessage), TypeInfoPropertyName = "MicrosoftExtensionsAiChatMessage")]
[JsonSerializable(typeof(AIContent), TypeInfoPropertyName = "MicrosoftExtensionsAiAIContent")]
[JsonSerializable(typeof(Microsoft.Extensions.AI.TextContent), TypeInfoPropertyName = "MicrosoftExtensionsAiTextContent")]
[JsonSerializable(typeof(DataContent), TypeInfoPropertyName = "MicrosoftExtensionsAiDataContent")]
[JsonSerializable(typeof(UriContent), TypeInfoPropertyName = "MicrosoftExtensionsAiUriContent")]
[JsonSerializable(typeof(ErrorContent), TypeInfoPropertyName = "MicrosoftExtensionsAiErrorContent")]
[JsonSerializable(typeof(ToolCallContent), TypeInfoPropertyName = "MicrosoftExtensionsAiToolCallContent")]
[JsonSerializable(typeof(ToolResultContent), TypeInfoPropertyName = "MicrosoftExtensionsAiToolResultContent")]
[JsonSerializable(typeof(UsageContent), TypeInfoPropertyName = "MicrosoftExtensionsAiUsageContent")]
[JsonSerializable(typeof(TextReasoningContent), TypeInfoPropertyName = "MicrosoftExtensionsAiTextReasoningContent")]
[JsonSerializable(typeof(ToolApprovalRequestContent), TypeInfoPropertyName = "MicrosoftExtensionsAiToolApprovalRequestContent")]
[JsonSerializable(typeof(ToolApprovalResponseContent), TypeInfoPropertyName = "MicrosoftExtensionsAiToolApprovalResponseContent")]
[JsonSerializable(typeof(ImageGenerationToolCallContent), TypeInfoPropertyName = "MicrosoftExtensionsAiImageGenerationToolCallContent")]
[JsonSerializable(typeof(ImageGenerationToolResultContent), TypeInfoPropertyName = "MicrosoftExtensionsAiImageGenerationToolResultContent")]
[JsonSerializable(typeof(CodeInterpreterToolCallContent), TypeInfoPropertyName = "MicrosoftExtensionsAiCodeInterpreterToolCallContent")]
[JsonSerializable(typeof(CodeInterpreterToolResultContent), TypeInfoPropertyName = "MicrosoftExtensionsAiCodeInterpreterToolResultContent")]
[JsonSerializable(typeof(McpServerToolCallContent), TypeInfoPropertyName = "MicrosoftExtensionsAiMcpServerToolCallContent")]
[JsonSerializable(typeof(McpServerToolResultContent), TypeInfoPropertyName = "MicrosoftExtensionsAiMcpServerToolResultContent")]
[JsonSerializable(typeof(WebSearchToolCallContent), TypeInfoPropertyName = "MicrosoftExtensionsAiWebSearchToolCallContent")]
[JsonSerializable(typeof(HostedFileContent), TypeInfoPropertyName = "MicrosoftExtensionsAiHostedFileContent")]
[JsonSerializable(typeof(HostedVectorStoreContent), TypeInfoPropertyName = "MicrosoftExtensionsAiHostedVectorStoreContent")]
[JsonSerializable(typeof(InputRequestContent), TypeInfoPropertyName = "MicrosoftExtensionsAiInputRequestContent")]
[JsonSerializable(typeof(InputResponseContent), TypeInfoPropertyName = "MicrosoftExtensionsAiInputResponseContent")]
[JsonSerializable(typeof(IReadOnlyList<ChatMessage>), TypeInfoPropertyName = "MicrosoftExtensionsAiChatMessageReadOnlyList")]
[JsonSerializable(typeof(List<ChatMessage>), TypeInfoPropertyName = "MicrosoftExtensionsAiChatMessageList")]

// Message Turn Events

// Agent Turn Events
[JsonSerializable(typeof(ProviderUsageValuation))]
[JsonSerializable(typeof(ProviderUsageValuationInput))]
[JsonSerializable(typeof(ProviderUsageValuationComponent))]
[JsonSerializable(typeof(ProviderUsageUnpricedQuantity))]
[JsonSerializable(typeof(ProviderUsageValuationDiagnostic))]
[JsonSerializable(typeof(ProviderReportedValuationProvenance))]
[JsonSerializable(typeof(ContractValuationProvenance))]
[JsonSerializable(typeof(InvoiceValuationProvenance))]
[JsonSerializable(typeof(AuthorityAttemptValuationProvenance))]
[JsonSerializable(typeof(CatalogPricingValuationProvenance))]
[JsonSerializable(typeof(CatalogPricingValuationDetails))]
[JsonSerializable(typeof(CatalogPricingRateSelection))]
[JsonSerializable(typeof(ProviderUsageMeasurement))]
[JsonSerializable(typeof(MessageTurnUsageSummary))]
[JsonSerializable(typeof(ProviderReportedMonetaryObservation))]
[JsonSerializable(typeof(ThreadExecutionError))]
[JsonSerializable(typeof(AgentTurnInput))]
[JsonSerializable(typeof(IReadOnlyList<AgentTurnInput>))]
[JsonSerializable(typeof(SubAgentCreationRecord))]
[JsonSerializable(typeof(SubAgentCreationKey))]
[JsonSerializable(typeof(SubAgentCreationRequest))]
[JsonSerializable(typeof(AgentClientInheritance))]
[JsonSerializable(typeof(SubAgentChildReference))]
[JsonSerializable(typeof(SubAgentRunConfig))]
[JsonSerializable(typeof(List<SubAgentRunConfig>))]
[JsonSerializable(typeof(SubAgentTarget))]
[JsonSerializable(typeof(AllSubAgentTarget))]
[JsonSerializable(typeof(AgentIdSubAgentTarget))]
[JsonSerializable(typeof(DeclaredSubAgentTarget))]
[JsonSerializable(typeof(SubAgentDeclarationIdentity))]
[JsonSerializable(typeof(SubAgentRunDefaults))]
[JsonSerializable(typeof(SubAgentClientPropagation))]
[JsonSerializable(typeof(DirectSubAgentClientPropagation))]
[JsonSerializable(typeof(BoundedSubAgentClientPropagation))]
[JsonSerializable(typeof(UnboundedSubAgentClientPropagation))]
[JsonSerializable(typeof(SubAgentClientPropagationScope))]
[JsonSerializable(typeof(List<SubAgentClientPropagationScope>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(ThreadForkOperationRecord))]
[JsonSerializable(typeof(ThreadForkResult))]
[JsonSerializable(typeof(SubAgentOperationResult))]
[JsonSerializable(typeof(SubAgentActionResult))]
[JsonSerializable(typeof(SubAgentListResult))]
[JsonSerializable(typeof(SubAgentWaitResult))]
[JsonSerializable(typeof(AgentInputResult))]
[JsonSerializable(typeof(AgentInputResult.Completed))]
[JsonSerializable(typeof(AgentInputResult.NotRun))]
[JsonSerializable(typeof(AgentAdmission))]
[JsonSerializable(typeof(AgentAdmission.Started), TypeInfoPropertyName = "AgentAdmissionStarted")]
[JsonSerializable(typeof(AgentAdmission.Joined), TypeInfoPropertyName = "AgentAdmissionJoined")]
[JsonSerializable(typeof(AgentAdmission.Queued), TypeInfoPropertyName = "AgentAdmissionQueued")]
[JsonSerializable(typeof(AgentAdmission.Interrupted), TypeInfoPropertyName = "AgentAdmissionInterrupted")]
[JsonSerializable(typeof(AgentAdmission.Rejected), TypeInfoPropertyName = "AgentAdmissionRejected")]
[JsonSerializable(typeof(AgentAdmission.Duplicate), TypeInfoPropertyName = "AgentAdmissionDuplicate")]
[JsonSerializable(typeof(AgentAdmission.NoExecution), TypeInfoPropertyName = "AgentAdmissionNoExecution")]
[JsonSerializable(typeof(AgentInputResult.Control))]
[JsonSerializable(typeof(AgentInputResult.Responded))]
[JsonSerializable(typeof(UserMessagesInputEvent))]
[JsonSerializable(typeof(CompactThreadInputEvent))]
[JsonSerializable(typeof(Goals.CreateGoalInputEvent))]
[JsonSerializable(typeof(AgentNotificationInputEvent))]
[JsonSerializable(typeof(ClientTools.ClientToolOperationOutcomeEvent))]
[JsonSerializable(typeof(RuntimeAgentInputEvent))]
[JsonSerializable(typeof(RuntimeAgentLiveEvent))]
[JsonSerializable(typeof(RuntimeAgentDurableEvent))]
[JsonSerializable(typeof(RuntimeAgentExtensionCatalog))]
[JsonSerializable(typeof(RuntimeAgentExtensionDescriptor))]

// Content Events
[JsonSerializable(typeof(ToolOutputProjectedEvent))]
[JsonSerializable(typeof(ToolOutputProjectionFailedEvent))]
[JsonSerializable(typeof(ContentCaptureFinalizedEvent))]
[JsonSerializable(typeof(ContentReadEvent))]
[JsonSerializable(typeof(ContentScopeCleanedEvent))]

// Reasoning Events

// Tool Events
[JsonSerializable(typeof(FunctionInvocationSnapshot))]
[JsonSerializable(typeof(ToolInvocationInfo))]
[JsonSerializable(typeof(ToolResultPayload))]
[JsonSerializable(typeof(IReadOnlyList<ClientTools.IToolResultContent>), TypeInfoPropertyName = "IReadOnlyListIToolResultContent")]
[JsonSerializable(typeof(List<ClientTools.IToolResultContent>))]
[JsonSerializable(typeof(ToolCallType))]
[JsonSerializable(typeof(FunctionInvocationDisposition))]
[JsonSerializable(typeof(FunctionBodySettlement))]
[JsonSerializable(typeof(FunctionInvocationOutcome))]
[JsonSerializable(typeof(FunctionCallOutcome))]

// Background Task Events
[JsonSerializable(typeof(AgentNotification))]
[JsonSerializable(typeof(AgentNotificationSource))]
[JsonSerializable(typeof(OperationNotificationSource))]
[JsonSerializable(typeof(HarnessNotificationSource))]
[JsonSerializable(typeof(EnvironmentNotificationSource))]
[JsonSerializable(typeof(AgentNotificationDelivery))]
[JsonSerializable(typeof(AgentNotificationWhenIdle))]
[JsonSerializable(typeof(AgentOperationRetentionPolicy))]
[JsonSerializable(typeof(AgentOperationTombstone))]
[JsonSerializable(typeof(AgentTurnCapabilityIdentity))]
[JsonSerializable(typeof(AgentCapabilitySourceRevision))]
[JsonSerializable(typeof(IReadOnlyList<AgentCapabilitySourceRevision>))]
[JsonSerializable(typeof(AgentOperationSnapshot))]
[JsonSerializable(typeof(AgentOperationCompletion))]
[JsonSerializable(typeof(AgentOperationFailure))]
[JsonSerializable(typeof(AgentOperationRecoveryReference))]

// Permission Events

// Question Events

// Middleware Events
[JsonSerializable(typeof(CompactionStatus))]
[JsonSerializable(typeof(CompactionStrategy))]
[JsonSerializable(typeof(PIIStrategy))]

// Client Tool Events
[JsonSerializable(typeof(ClientTools.ClientToolInvokeOutcomeKind))]
[JsonSerializable(typeof(ClientTools.IToolResultContent))]
[JsonSerializable(typeof(ClientTools.TextContent))]
[JsonSerializable(typeof(ClientTools.BinaryContent))]
[JsonSerializable(typeof(ClientTools.JsonContent))]
[JsonSerializable(typeof(ClientTools.ClientToolAugmentation))]

// Thread events removed - threading is now an application-level concern
// Applications should define their own thread event types if needed

// Content Events
[JsonSerializable(typeof(ContentReferenceResolutionKind))]

// Observability Events
[JsonSerializable(typeof(ContainerType))]
[JsonSerializable(typeof(HPD.Agent.Planning.AgentPlanData))]
[JsonSerializable(typeof(HPD.Agent.Planning.PlanStepData))]
[JsonSerializable(typeof(HPD.Agent.Planning.PlanStepStatus))]
[JsonSerializable(typeof(PlanUpdateType))]
[JsonSerializable(typeof(HPD.Events.ResponsePolicy))]
[JsonSerializable(typeof(HPD.Events.RequestVisibility))]
[JsonSerializable(typeof(HPD.Events.ResponderTarget))]
[JsonSerializable(typeof(HPD.Events.RespondStatus))]
[JsonSerializable(typeof(MiddlewareStateEntrySnapshot))]
[JsonSerializable(typeof(MiddlewareStateChange))]
[JsonSerializable(typeof(IReadOnlyList<MiddlewareStateEntrySnapshot>))]
[JsonSerializable(typeof(List<MiddlewareStateEntrySnapshot>))]
[JsonSerializable(typeof(IReadOnlyList<MiddlewareStateChange>))]
[JsonSerializable(typeof(List<MiddlewareStateChange>))]
[JsonSerializable(typeof(StateScope))]
[JsonSerializable(typeof(FunctionInvocationAuditProjection))]
[JsonSerializable(typeof(FunctionInvocationAuditedEvent))]
[JsonSerializable(typeof(ToolBodyOperationCommittedFailureEvent))]
[JsonSerializable(typeof(OperationExecutionOwnerCleanupFailedEvent))]
[JsonSerializable(typeof(CommittedToolBodyOperation))]

// Channel Routing Enums
[JsonSerializable(typeof(EventChannel))]
[JsonSerializable(typeof(EventDirection))]
[JsonSerializable(typeof(InterruptionSource))]

// Channel Routing Events

// Common types for IDictionary<string, object?> serialization (e.g., PermissionRequestEvent.Arguments)
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(IDictionary<string, object?>))]
[JsonSerializable(typeof(Dictionary<string, object?>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(bool))]

public partial class AgentEventJsonContext : JsonSerializerContext { }
