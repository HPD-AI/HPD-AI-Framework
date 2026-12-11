using HPD.Base;

namespace HPD.Graph.Base;

/// <summary>
/// Records that a suspended graph execution has a continuation scheduled from a given journal length. The execution's
/// state is its journal, which is durable as it is written; this record only makes scheduling the continuation an
/// atomic, fenced step of the activation that suspended.
/// </summary>
[BaseCollection("hpd.graph.continuations", typeof(BaseGraphActivationJsonContext), SystemOwnerModuleId = "hpd.graph")]
public sealed partial record BaseGraphContinuationRecord
{
    /// <summary>Gets the continuation's id: the execution id and the journal length it continues from.</summary>
    [BaseField("hpd.graph.continuation.id")]
    public required string ContinuationId { get; init; }

    /// <summary>Gets the logical execution identity.</summary>
    [BaseField("hpd.graph.continuation.execution-id")]
    public required string ExecutionId { get; init; }

    /// <summary>Gets the exact graph identity.</summary>
    [BaseField("hpd.graph.continuation.graph-id")]
    public required string GraphId { get; init; }

    /// <summary>Gets the exact graph version.</summary>
    [BaseField("hpd.graph.continuation.graph-version")]
    public required string GraphVersion { get; init; }

    /// <summary>Gets the graph-definition checksum encoded as lowercase hexadecimal.</summary>
    [BaseField("hpd.graph.continuation.graph-checksum")]
    public required string GraphChecksum { get; init; }
}

/// <summary>Schedules the continuation of a suspended graph execution through the shared atomic module protocol.</summary>
[BaseRegisteredModuleMutation(
    "hpd.graph.continuation.schedule",
    typeof(BaseGraphActivationJsonContext),
    typeof(BaseGraphContinuationRequest),
    typeof(BaseGraphContinuationResult),
    Version = 1,
    OwningModuleId = "hpd.graph",
    GrantId = "hpd.graph.continuation.schedule")]
public static partial class BaseGraphContinuationMutation
{
    /// <summary>Gets the sealed continuation operation.</summary>
    public static BaseRegisteredModuleMutationDefinition Definition { get; } = BaseModuleMutationContract.Seal(new()
    {
        Id = "hpd.graph.continuation.schedule",
        Version = 1,
        OwningModuleId = "hpd.graph",
        GrantId = "hpd.graph.continuation.schedule",
        Audience = BaseModuleMutationAudience.Service,
        RequestTypeId = "hpd.graph.continuation.schedule.request",
        ResultTypeId = "hpd.graph.continuation.schedule.result",
        SystemCollectionIds = [BaseGraphContinuationRecord.Collection.Id],
        SystemSourceGrants =
        [
            new()
            {
                CollectionId = BaseGraphContinuationRecord.Collection.Id,
                GrantId = "hpd.graph.continuation.source",
            },
        ],
        GenerationCellIds = [],
        ImportedSubjectContractIds = [],
        Template = Template(),
        Limits = Limits(),
        ReceiptPolicy = new BaseModuleMutationReceiptPolicy
        {
            FormatVersion = 1,
            Lifetime = TimeSpan.FromDays(30),
        },
        Checksum = BaseModuleMutationChecksum.Create(new byte[BaseModuleMutationChecksum.Length]),
    });

    private static BaseModuleMutationTemplate Template()
    {
        BaseModuleValue<string> ContinuationId(string id) => BaseModuleMutationTemplateBuilder.Request(id, RequestProperties.ContinuationId);
        BaseModuleValue<BaseRecordId<BaseGraphContinuationRecord>> RecordId(string id) =>
            BaseModuleMutationTemplateBuilder.RecordIdFromString<BaseGraphContinuationRecord>(id + ".record", ContinuationId(id + ".value"));
        BaseModuleRecordObject<BaseGraphContinuationRecord> Payload(string id) =>
            BaseModuleMutationTemplateBuilder.Object<BaseGraphContinuationRecord>(id,
                BaseModuleMutationTemplateBuilder.Field(BaseGraphContinuationRecord.Fields.ExecutionId,
                    BaseModuleMutationTemplateBuilder.Request(id + ".execution", RequestProperties.ExecutionId)),
                BaseModuleMutationTemplateBuilder.Field(BaseGraphContinuationRecord.Fields.GraphChecksum,
                    BaseModuleMutationTemplateBuilder.Request(id + ".checksum", RequestProperties.GraphChecksum)),
                BaseModuleMutationTemplateBuilder.Field(BaseGraphContinuationRecord.Fields.GraphId,
                    BaseModuleMutationTemplateBuilder.Request(id + ".graph", RequestProperties.GraphId)),
                BaseModuleMutationTemplateBuilder.Field(BaseGraphContinuationRecord.Fields.GraphVersion,
                    BaseModuleMutationTemplateBuilder.Request(id + ".version", RequestProperties.GraphVersion)),
                BaseModuleMutationTemplateBuilder.Field(BaseGraphContinuationRecord.Fields.ContinuationId, ContinuationId(id + ".id")));
        return new BaseModuleMutationTemplate
        {
            Captures =
            [
                BaseModuleMutationTemplateBuilder.CaptureRecord(
                    "continuation", RecordId("capture.id"), BaseModuleCapturePresence.AllowEither),
            ],
            Guards = [],
            Preconditions = [],
            Body = new BaseModuleMutationBlock
            {
                Statements =
                [
                    BaseModuleMutationTemplateBuilder.Upsert(
                        "schedule", RecordId("write.id"), Payload("create"), Payload("update"), RecordUpsertUpdateMode.Replace),
                ],
            },
            Result = BaseModuleMutationTemplateBuilder.Result(
                BaseModuleMutationTemplateBuilder.ResultObject(
                    "result",
                    BaseModuleMutationTemplateBuilder.Property(ResultProperties.ContinuationId, ContinuationId("result.id")))),
        };
    }

    private static BaseModuleMutationLimits Limits() => new()
    {
        MaximumCaptures = 1,
        MaximumDisabledCaptures = 0,
        MaximumRecordCaptures = 1,
        MaximumRelationTargetCaptures = 1,
        MaximumGenerationCaptures = 1,
        MaximumRecordMutations = 1,
        MaximumGenerationReads = 1,
        MaximumGenerationComparisons = 1,
        MaximumGenerationIncrements = 1,
        MaximumGuardNodes = 1,
        MaximumGuardDepth = 8,
        MaximumPreconditions = 0,
        MaximumRequestGuardEvaluations = 0,
        MaximumStaticSetMembers = 0,
        MaximumStaticSetComparisons = 0,
        MaximumStatements = 1,
        MaximumBranches = 1,
        MaximumRemovedFields = 0,
        MaximumExpressionNodes = 32,
        MaximumReadIntervals = 4,
        MaximumSubjectValidations = 1,
        MaximumAuthorityReads = 4,
        MaximumRelationChecks = 1,
        MaximumUniqueConstraintChecks = 1,
        MaximumRequestBytes = 65_536,
        MaximumSelectedBytes = 65_536,
        MaximumGenerationBytes = 1,
        MaximumEvidenceBytes = 65_536,
        MaximumWrittenBytes = 65_536,
        MaximumFactBytes = 65_536,
        MaximumJournalBytes = 65_536,
        MaximumReceiptBytes = 65_536,
        MaximumResultBytes = 4_096,
        MaximumTransientBytes = 1_048_576,
        Deadlines = new BaseAtomicMutationDeadlines
        {
            AcquisitionTimeout = TimeSpan.FromSeconds(5),
            TransactionTimeout = TimeSpan.FromSeconds(30),
            CommitObservationTimeout = TimeSpan.FromSeconds(30),
            ReceiptResolutionTimeout = TimeSpan.FromSeconds(30),
        },
    };
}

/// <summary>Names the suspended execution whose continuation is scheduled.</summary>
public sealed record BaseGraphContinuationRequest
{
    /// <summary>Gets the continuation's id: the execution id and the journal length it continues from.</summary>
    [BaseField("hpd.graph.continuation.schedule.continuation-id")]
    public required string ContinuationId { get; init; }
    /// <summary>Gets the logical execution identity.</summary>
    [BaseField("hpd.graph.continuation.schedule.execution-id")]
    public required string ExecutionId { get; init; }
    /// <summary>Gets the exact graph identity.</summary>
    [BaseField("hpd.graph.continuation.schedule.graph-id")]
    public required string GraphId { get; init; }
    /// <summary>Gets the exact graph version.</summary>
    [BaseField("hpd.graph.continuation.schedule.graph-version")]
    public required string GraphVersion { get; init; }
    /// <summary>Gets the graph checksum as lowercase hexadecimal.</summary>
    [BaseField("hpd.graph.continuation.schedule.graph-checksum")]
    public required string GraphChecksum { get; init; }
}

/// <summary>Returns the continuation the atomic operation scheduled.</summary>
public sealed record BaseGraphContinuationResult
{
    /// <summary>Gets the scheduled continuation's id.</summary>
    [BaseField("hpd.graph.continuation.schedule.result.continuation-id")]
    public required string ContinuationId { get; init; }
}
