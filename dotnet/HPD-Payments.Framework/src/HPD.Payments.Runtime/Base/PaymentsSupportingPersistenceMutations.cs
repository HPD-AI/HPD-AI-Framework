using System.Text.Json.Serialization;
using HPD.Base;
using Node = HPD.Base.BaseModuleMutationTemplateBuilder;
using HPD.Payments.Supporting.Custody;
using HPD.Payments.Supporting.Relations;
using HPD.Payments.Persistence.Ports;

namespace HPD.Payments.Runtime.Base;

/// <summary>Stores one immutable, generation-guarded Payments supporting relation.</summary>
[BaseCollection("hpd.payments.relations", typeof(PaymentsSupportingJsonContext), SystemOwnerModuleId = "hpd.payments", MutationMode = BaseCollectionMutationMode.AppendOnlyWithAdministrativePurge)]
public sealed partial record PaymentsRelationRecord
{
    /// <summary>Gets the canonical relation collision scope.</summary>
    [BaseField("hpd.payments.relation.scope", Operators = BaseFieldOperator.Equal)] public required string Scope { get; init; }
    /// <summary>Gets the exact AOT-safe relation payload.</summary>
    [BaseField("hpd.payments.relation.payload")] public required string Payload { get; init; }
}

/// <summary>Stores one immutable, owner-guarded continuation declaration.</summary>
[BaseCollection("hpd.payments.continuations", typeof(PaymentsSupportingJsonContext), SystemOwnerModuleId = "hpd.payments", MutationMode = BaseCollectionMutationMode.AppendOnlyWithAdministrativePurge)]
public sealed partial record PaymentsContinuationRecord
{
    /// <summary>Gets the canonical discovery scope.</summary>
    [BaseField("hpd.payments.continuation.scope", Operators = BaseFieldOperator.Equal)] public required string Scope { get; init; }
    /// <summary>Gets the exact AOT-safe continuation payload.</summary>
    [BaseField("hpd.payments.continuation.payload")] public required string Payload { get; init; }
}

/// <summary>Stores one immutable, owner- and instance-guarded custody observation.</summary>
[BaseCollection("hpd.payments.custody-events", typeof(PaymentsSupportingJsonContext), SystemOwnerModuleId = "hpd.payments", MutationMode = BaseCollectionMutationMode.AppendOnlyWithAdministrativePurge)]
public sealed partial record PaymentsCustodyRecord
{
    /// <summary>Gets the canonical represented owner key.</summary>
    [BaseField("hpd.payments.custody.owner-key", Operators = BaseFieldOperator.Equal, MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string OwnerKey { get; init; }
    /// <summary>Gets the canonical custody-instance key.</summary>
    [BaseField("hpd.payments.custody.instance-key", Operators = BaseFieldOperator.Equal, MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string InstanceKey { get; init; }
    /// <summary>Gets the fixed-width inventory generation.</summary>
    [BaseField("hpd.payments.custody.inventory-generation", Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order)] public required string InventoryGeneration { get; init; }
    /// <summary>Gets the exact AOT-safe custody payload.</summary>
    [BaseField("hpd.payments.custody.payload")] public required string Payload { get; init; }
}

/// <summary>Supplies one relation and the exact generations of both endpoints.</summary>
public sealed record PersistRelationRequest
{
    /// <summary>Gets the immutable relation record identity.</summary>
    [BaseField("hpd.payments.relation.persist.record-id")] public required string RecordId { get; init; }
    /// <summary>Gets the canonical relation scope.</summary>
    [BaseField("hpd.payments.relation.persist.scope")] public required string Scope { get; init; }
    /// <summary>Gets the source owner generation-cell key.</summary>
    [BaseField("hpd.payments.relation.persist.source-owner-key", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string SourceOwnerKey { get; init; }
    /// <summary>Gets the expected source Base generation.</summary>
    [BaseField("hpd.payments.relation.persist.source-generation")] public required BaseModuleGeneration SourceGeneration { get; init; }
    /// <summary>Gets the target owner generation-cell key.</summary>
    [BaseField("hpd.payments.relation.persist.target-owner-key", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string TargetOwnerKey { get; init; }
    /// <summary>Gets the expected target Base generation.</summary>
    [BaseField("hpd.payments.relation.persist.target-generation")] public required BaseModuleGeneration TargetGeneration { get; init; }
    /// <summary>Gets the exact encoded relation.</summary>
    [BaseField("hpd.payments.relation.persist.payload")] public required string Payload { get; init; }
}

/// <summary>Supplies one continuation and its exact owner generation.</summary>
public sealed record PersistContinuationRequest
{
    /// <summary>Gets the immutable continuation record identity.</summary>
    [BaseField("hpd.payments.continuation.persist.record-id")] public required string RecordId { get; init; }
    /// <summary>Gets the canonical discovery scope.</summary>
    [BaseField("hpd.payments.continuation.persist.scope")] public required string Scope { get; init; }
    /// <summary>Gets the owner generation-cell key.</summary>
    [BaseField("hpd.payments.continuation.persist.owner-key", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string OwnerKey { get; init; }
    /// <summary>Gets the expected owner Base generation.</summary>
    [BaseField("hpd.payments.continuation.persist.owner-generation")] public required BaseModuleGeneration OwnerGeneration { get; init; }
    /// <summary>Gets the exact encoded continuation.</summary>
    [BaseField("hpd.payments.continuation.persist.payload")] public required string Payload { get; init; }
}

/// <summary>Supplies one custody observation and its exact owner and instance generations.</summary>
public sealed record PersistCustodyRequest
{
    /// <summary>Gets the immutable custody-event identity.</summary>
    [BaseField("hpd.payments.custody.persist.record-id")] public required string RecordId { get; init; }
    /// <summary>Gets the represented owner generation-cell key.</summary>
    [BaseField("hpd.payments.custody.persist.owner-key", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string OwnerKey { get; init; }
    /// <summary>Gets the expected represented owner Base generation.</summary>
    [BaseField("hpd.payments.custody.persist.owner-generation")] public required BaseModuleGeneration OwnerGeneration { get; init; }
    /// <summary>Gets the custody-instance generation-cell key.</summary>
    [BaseField("hpd.payments.custody.persist.instance-key", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)] public required string InstanceKey { get; init; }
    /// <summary>Gets the prior custody-instance generation, or null for its first observation.</summary>
    [BaseField("hpd.payments.custody.persist.expected-instance-generation")] public BaseModuleGeneration? ExpectedInstanceGeneration { get; init; }
    /// <summary>Gets the fixed-width Payments inventory generation.</summary>
    [BaseField("hpd.payments.custody.persist.inventory-generation")] public required string InventoryGeneration { get; init; }
    /// <summary>Gets the exact encoded custody observation.</summary>
    [BaseField("hpd.payments.custody.persist.payload")] public required string Payload { get; init; }
}

/// <summary>Returns the immutable record identity admitted by a supporting operation.</summary>
public sealed record PaymentsPersistenceResult
{
    /// <summary>Gets the admitted record identity.</summary>
    [BaseField("hpd.payments.persistence.result.record-id")] public required string RecordId { get; init; }
}

/// <summary>Provides the generated client identity for guarded relation persistence.</summary>
[BaseRegisteredModuleMutation("hpd.payments.relation.persist", typeof(PaymentsSupportingJsonContext), typeof(PersistRelationRequest), typeof(PaymentsPersistenceResult), Version = 1, OwningModuleId = "hpd.payments", GrantId = "hpd.payments.relation.persist")]
public static partial class PaymentsRelationMutation
{
    /// <summary>Gets the sealed guarded relation definition.</summary>
    public static BaseRegisteredModuleMutationDefinition Definition => PaymentsSupportingPersistenceMutations.Relation;
}

/// <summary>Provides the generated client identity for continuation persistence.</summary>
[BaseRegisteredModuleMutation("hpd.payments.continuation.persist", typeof(PaymentsSupportingJsonContext), typeof(PersistContinuationRequest), typeof(PaymentsPersistenceResult), Version = 1, OwningModuleId = "hpd.payments", GrantId = "hpd.payments.continuation.persist")]
public static partial class PaymentsContinuationMutation
{
    /// <summary>Gets the sealed continuation definition.</summary>
    public static BaseRegisteredModuleMutationDefinition Definition => PaymentsSupportingPersistenceMutations.Continuation;
}

/// <summary>Provides the generated client identity for custody persistence.</summary>
[BaseRegisteredModuleMutation("hpd.payments.custody.persist", typeof(PaymentsSupportingJsonContext), typeof(PersistCustodyRequest), typeof(PaymentsPersistenceResult), Version = 1, OwningModuleId = "hpd.payments", GrantId = "hpd.payments.custody.persist")]
public static partial class PaymentsCustodyMutation
{
    /// <summary>Gets the sealed custody definition.</summary>
    public static BaseRegisteredModuleMutationDefinition Definition => PaymentsSupportingPersistenceMutations.Custody;
}

/// <summary>Declares the permanent Base operations for relation, continuation, and custody state.</summary>
public static class PaymentsSupportingPersistenceMutations
{
    private const string OwnerCellId = "hpd.payments.owner-fact-generation";
    private const string CustodyCellId = "hpd.payments.custody-generation";

    /// <summary>Gets the per-instance custody generation cell.</summary>
    public static BaseModuleGenerationCellDefinition CustodyCell { get; } = new()
    {
        Id = CustodyCellId, Version = 1, OwningModuleId = "hpd.payments", Scope = BaseModuleGenerationScope.TenantAndKey,
        MaximumKeyUtf8Bytes = 128, MaximumCellsPerOperation = 1,
    };

    /// <summary>Gets the guarded relation operation.</summary>
    public static BaseRegisteredModuleMutationDefinition Relation { get; } = SealRelation();
    /// <summary>Gets the owner-guarded continuation operation.</summary>
    public static BaseRegisteredModuleMutationDefinition Continuation { get; } = SealContinuation();
    /// <summary>Gets the owner- and instance-guarded custody operation.</summary>
    public static BaseRegisteredModuleMutationDefinition Custody { get; } = SealCustody();

    private static BaseRegisteredModuleMutationDefinition SealRelation() => BaseModuleMutationContract.Seal(new()
    {
        Id = "hpd.payments.relation.persist", Version = 1, OwningModuleId = "hpd.payments", GrantId = "hpd.payments.relation.persist",
        Audience = BaseModuleMutationAudience.Service, RequestTypeId = "hpd.payments.relation.persist.request", ResultTypeId = "hpd.payments.persistence.result",
        SystemCollectionIds = [PaymentsRelationRecord.Collection.Id], SystemSourceGrants = [new() { CollectionId = PaymentsRelationRecord.Collection.Id, GrantId = "hpd.payments.relation.source" }],
        GenerationCellIds = [OwnerCellId], ImportedSubjectContractIds = [], Template = RelationTemplate(), Limits = Limits(3, 2), ReceiptPolicy = Receipts(),
        Checksum = BaseModuleMutationChecksum.Create(new byte[BaseModuleMutationChecksum.Length]),
    });

    private static BaseRegisteredModuleMutationDefinition SealContinuation() => BaseModuleMutationContract.Seal(new()
    {
        Id = "hpd.payments.continuation.persist", Version = 1, OwningModuleId = "hpd.payments", GrantId = "hpd.payments.continuation.persist",
        Audience = BaseModuleMutationAudience.Service, RequestTypeId = "hpd.payments.continuation.persist.request", ResultTypeId = "hpd.payments.persistence.result",
        SystemCollectionIds = [PaymentsContinuationRecord.Collection.Id], SystemSourceGrants = [new() { CollectionId = PaymentsContinuationRecord.Collection.Id, GrantId = "hpd.payments.continuation.source" }],
        GenerationCellIds = [OwnerCellId], ImportedSubjectContractIds = [], Template = ContinuationTemplate(), Limits = Limits(2, 1), ReceiptPolicy = Receipts(),
        Checksum = BaseModuleMutationChecksum.Create(new byte[BaseModuleMutationChecksum.Length]),
    });

    private static BaseRegisteredModuleMutationDefinition SealCustody() => BaseModuleMutationContract.Seal(new()
    {
        Id = "hpd.payments.custody.persist", Version = 1, OwningModuleId = "hpd.payments", GrantId = "hpd.payments.custody.persist",
        Audience = BaseModuleMutationAudience.Service, RequestTypeId = "hpd.payments.custody.persist.request", ResultTypeId = "hpd.payments.persistence.result",
        SystemCollectionIds = [PaymentsCustodyRecord.Collection.Id], SystemSourceGrants = [new() { CollectionId = PaymentsCustodyRecord.Collection.Id, GrantId = "hpd.payments.custody.source" }],
        GenerationCellIds = [CustodyCellId, OwnerCellId], ImportedSubjectContractIds = [], Template = CustodyTemplate(), Limits = Limits(3, 2, 1), ReceiptPolicy = Receipts(),
        Checksum = BaseModuleMutationChecksum.Create(new byte[BaseModuleMutationChecksum.Length]),
    });

    private static BaseModuleMutationTemplate RelationTemplate() => new()
    {
        Preconditions = [],
        Captures =
        [
            Node.CaptureRecord("relation", RecordId<PaymentsRelationRecord, PersistRelationRequest>("relation.capture-record-id", PaymentsRelationMutation.RequestProperties.RecordId), BaseModuleCapturePresence.RequireMissing),
            Owner("source", PaymentsRelationMutation.RequestProperties.SourceOwnerKey),
            Owner("target", PaymentsRelationMutation.RequestProperties.TargetOwnerKey),
        ],
        Guards =
        [
            Equal("source-equal", "source", PaymentsRelationMutation.RequestProperties.SourceGeneration),
            Equal("target-equal", "target", PaymentsRelationMutation.RequestProperties.TargetGeneration),
        ],
        Body = Node.Block(
            Require("source", "source-equal"),
            Require("target", "target-equal"),
            Node.Create("create-relation", RecordId<PaymentsRelationRecord, PersistRelationRequest>("relation.write-record-id", PaymentsRelationMutation.RequestProperties.RecordId),
                Node.Object("relation-payload",
                    Node.Field(PaymentsRelationRecord.Fields.Payload, Node.Request("relation.payload", PaymentsRelationMutation.RequestProperties.Payload)),
                    Node.Field(PaymentsRelationRecord.Fields.Scope, Node.Request("relation.scope", PaymentsRelationMutation.RequestProperties.Scope))))),
        Result = Node.Result(Node.ResultObject("result",
            Node.Property(PaymentsRelationMutation.ResultProperties.RecordId, Node.Request("relation.result-record-id", PaymentsRelationMutation.RequestProperties.RecordId)))),
    };

    private static BaseModuleMutationTemplate ContinuationTemplate() => new()
    {
        Preconditions = [],
        Captures =
        [
            Node.CaptureRecord("continuation", RecordId<PaymentsContinuationRecord, PersistContinuationRequest>("continuation.capture-record-id", PaymentsContinuationMutation.RequestProperties.RecordId), BaseModuleCapturePresence.RequireMissing),
            Owner("owner", PaymentsContinuationMutation.RequestProperties.OwnerKey),
        ],
        Guards = [Equal("owner-equal", "owner", PaymentsContinuationMutation.RequestProperties.OwnerGeneration)],
        Body = Node.Block(
            Require("owner", "owner-equal"),
            Node.Create("create-continuation", RecordId<PaymentsContinuationRecord, PersistContinuationRequest>("continuation.write-record-id", PaymentsContinuationMutation.RequestProperties.RecordId),
                Node.Object("continuation-payload",
                    Node.Field(PaymentsContinuationRecord.Fields.Payload, Node.Request("continuation.payload", PaymentsContinuationMutation.RequestProperties.Payload)),
                    Node.Field(PaymentsContinuationRecord.Fields.Scope, Node.Request("continuation.scope", PaymentsContinuationMutation.RequestProperties.Scope))))),
        Result = Node.Result(Node.ResultObject("result",
            Node.Property(PaymentsContinuationMutation.ResultProperties.RecordId, Node.Request("continuation.result-record-id", PaymentsContinuationMutation.RequestProperties.RecordId)))),
    };

    private static BaseModuleMutationTemplate CustodyTemplate() => new()
    {
        Preconditions = [],
        Captures =
        [
            Node.CaptureRecord("custody", RecordId<PaymentsCustodyRecord, PersistCustodyRequest>("custody.capture-record-id", PaymentsCustodyMutation.RequestProperties.RecordId), BaseModuleCapturePresence.RequireMissing),
            Node.CaptureGeneration("instance", CustodyCellId, Node.Request("custody.instance-key", PaymentsCustodyMutation.RequestProperties.InstanceKey), BaseModuleGenerationAbsenceBehavior.AllowEither),
            Owner("owner", PaymentsCustodyMutation.RequestProperties.OwnerKey),
        ],
        Guards =
        [
            Node.Or("instance-admitted", "instance-equal", "instance-missing"),
            Equal("instance-equal", "instance", PaymentsCustodyMutation.RequestProperties.ExpectedInstanceGeneration!),
            Node.Generation("instance-missing", "instance", BaseModuleGenerationComparisonKind.MustBeMissing),
            Equal("owner-equal", "owner", PaymentsCustodyMutation.RequestProperties.OwnerGeneration),
        ],
        Body = Node.Block(
            Require("owner", "owner-equal"),
            Require("instance", "instance-admitted"),
            Node.Create("create-custody", RecordId<PaymentsCustodyRecord, PersistCustodyRequest>("custody.write-record-id", PaymentsCustodyMutation.RequestProperties.RecordId),
                Node.Object("custody-payload",
                    Node.Field(PaymentsCustodyRecord.Fields.InstanceKey, Node.Request("custody.instance", PaymentsCustodyMutation.RequestProperties.InstanceKey)),
                    Node.Field(PaymentsCustodyRecord.Fields.InventoryGeneration, Node.Request("custody.generation", PaymentsCustodyMutation.RequestProperties.InventoryGeneration)),
                    Node.Field(PaymentsCustodyRecord.Fields.OwnerKey, Node.Request("custody.owner", PaymentsCustodyMutation.RequestProperties.OwnerKey)),
                    Node.Field(PaymentsCustodyRecord.Fields.Payload, Node.Request("custody.payload", PaymentsCustodyMutation.RequestProperties.Payload)))),
            Node.IncrementGeneration("advance-instance", "instance", createIfAbsent: true)),
        Result = Node.Result(Node.ResultObject("result",
            Node.Property(PaymentsCustodyMutation.ResultProperties.RecordId, Node.Request("custody.result-record-id", PaymentsCustodyMutation.RequestProperties.RecordId)))),
    };

    private static BaseModuleValue<BaseRecordId<TRecord>> RecordId<TRecord, TRequest>(string id, BaseModuleRequestProperty<TRequest, string> property) =>
        Node.RecordIdFromString<TRecord>(id, Node.Request(id + ".source", property));
    private static BaseModuleGenerationCapture Owner<TRequest>(string id, BaseModuleRequestProperty<TRequest, string> key) =>
        Node.CaptureGeneration(id, OwnerCellId, Node.Request(id + ".key", key), BaseModuleGenerationAbsenceBehavior.AllowEither);
    private static BaseModuleGenerationGuard Equal<TRequest>(string id, string capture, BaseModuleRequestProperty<TRequest, BaseModuleGeneration> expected) =>
        Node.Generation(id, capture, BaseModuleGenerationComparisonKind.MustEqual, Node.Request(id + ".expected", expected));
    private static BaseModuleRequireStatement Require(string id, string guard) =>
        Node.Require("require-" + id, guard, "hpd.payments." + id + ".generation-conflict");
    private static BaseModuleMutationReceiptPolicy Receipts() => new() { FormatVersion = 1, Lifetime = TimeSpan.FromDays(30) };
    private static BaseModuleMutationLimits Limits(int captures, int generations, int increments = 0) => new()
    {
        MaximumCaptures = captures, MaximumRecordCaptures = 1, MaximumRelationTargetCaptures = 1, MaximumGenerationCaptures = generations,
        MaximumRecordMutations = 1, MaximumGenerationReads = generations, MaximumGenerationComparisons = generations + 1, MaximumGenerationIncrements = Math.Max(1, increments),
        MaximumGuardNodes = generations + 2, MaximumGuardDepth = 2, MaximumStatements = generations + 2, MaximumBranches = 1, MaximumExpressionNodes = 48,
        MaximumPreconditions = 0, MaximumRequestGuardEvaluations = 0, MaximumStaticSetMembers = 0, MaximumStaticSetComparisons = 0,
        MaximumDisabledCaptures = 0, MaximumRemovedFields = 0,
        MaximumReadIntervals = 4, MaximumSubjectValidations = 1, MaximumAuthorityReads = 8, MaximumRelationChecks = 1, MaximumUniqueConstraintChecks = 1,
        MaximumRequestBytes = 65_536, MaximumSelectedBytes = 65_536, MaximumGenerationBytes = 4096, MaximumEvidenceBytes = 65_536,
        MaximumWrittenBytes = 65_536, MaximumFactBytes = 65_536, MaximumJournalBytes = 65_536, MaximumReceiptBytes = 65_536,
        MaximumResultBytes = 4096, MaximumTransientBytes = 262_144,
        Deadlines = new() { AcquisitionTimeout = TimeSpan.FromSeconds(5), TransactionTimeout = TimeSpan.FromSeconds(30), CommitObservationTimeout = TimeSpan.FromSeconds(30), ReceiptResolutionTimeout = TimeSpan.FromSeconds(30) },
    };
}

/// <summary>Registers the complete Base-backed Payments supporting persistence graph.</summary>
public static class PaymentsSupportingPersistenceExtensions
{
    /// <summary>Adds the supporting collections, generation cell, and registered operations.</summary>
    public static HPDBaseBuilder AddPaymentsSupportingPersistence(this HPDBaseBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddCollection(PaymentsRelationRecord.Collection).AddCollection(PaymentsContinuationRecord.Collection)
            .AddCollection(PaymentsCustodyRecord.Collection).AddModuleGenerationCell(PaymentsSupportingPersistenceMutations.CustodyCell)
            .AddModuleMutation(PaymentsSupportingPersistenceMutations.Relation, PaymentsRelationMutation.Identity)
            .AddModuleMutation(PaymentsSupportingPersistenceMutations.Continuation, PaymentsContinuationMutation.Identity)
            .AddModuleMutation(PaymentsSupportingPersistenceMutations.Custody, PaymentsCustodyMutation.Identity);
    }
}

[JsonSerializable(typeof(PaymentsRelationRecord))]
[JsonSerializable(typeof(PaymentsContinuationRecord))]
[JsonSerializable(typeof(PaymentsCustodyRecord))]
[JsonSerializable(typeof(PersistRelationRequest))]
[JsonSerializable(typeof(PersistContinuationRequest))]
[JsonSerializable(typeof(PersistCustodyRequest))]
[JsonSerializable(typeof(PaymentsPersistenceResult))]
internal sealed partial class PaymentsSupportingJsonContext : JsonSerializerContext;
