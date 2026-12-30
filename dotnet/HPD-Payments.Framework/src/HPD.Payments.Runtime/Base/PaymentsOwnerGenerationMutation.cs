using System.Collections.Immutable;
using System.Text.Json.Serialization;
using HPD.Base;
using Node = HPD.Base.BaseModuleMutationTemplateBuilder;

namespace HPD.Payments.Runtime.Base;

/// <summary>Private Payments aggregate state guarded by the registered BASE operation.</summary>
[BaseCollection("hpd.payments.owner-state", typeof(PaymentsBaseJsonContext), SystemOwnerModuleId = "hpd.payments")]
public sealed partial record PaymentsOwnerState
{
    /// <summary>Gets the canonical Payments owner identity.</summary>
    [BaseField("hpd.payments.owner-state.owner-id", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)]
    public required string OwnerId { get; init; }

    /// <summary>Gets the last identified operation applied to this owner.</summary>
    [BaseField("hpd.payments.owner-state.last-operation")]
    public required string LastOperation { get; init; }
}

/// <summary>Private Payments ledger-head state guarded by the registered BASE operation.</summary>
[BaseCollection("hpd.payments.ledger-head", typeof(PaymentsBaseJsonContext), SystemOwnerModuleId = "hpd.payments")]
public sealed partial record PaymentsLedgerHead
{
    /// <summary>Gets the canonical Payments owner identity.</summary>
    [BaseField("hpd.payments.ledger-head.owner-id", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)]
    public required string OwnerId { get; init; }

    /// <summary>Gets the last identified operation applied to this ledger head.</summary>
    [BaseField("hpd.payments.ledger-head.last-operation")]
    public required string LastOperation { get; init; }
}

/// <summary>Atomically compare-binds both Payments aggregate generations and private records.</summary>
[BaseRegisteredModuleMutation(
    "hpd.payments.owner-ledger.advance",
    typeof(PaymentsBaseJsonContext),
    typeof(AdvanceOwnerGenerationRequest),
    typeof(AdvanceOwnerGenerationResult),
    Version = 1,
    OwningModuleId = "hpd.payments",
    GrantId = "hpd.payments.owner-ledger.advance")]
public static partial class PaymentsOwnerGenerationMutation
{
    private const string OwnerCellId = "hpd.payments.owner-generation";
    private const string LedgerCellId = "hpd.payments.ledger-generation";

    /// <summary>Gets the immutable operation definition installed by a Payments host.</summary>
    public static BaseRegisteredModuleMutationDefinition Definition { get; } = BaseModuleMutationContract.Seal(new()
    {
        Id = "hpd.payments.owner-ledger.advance",
        Version = 1,
        OwningModuleId = "hpd.payments",
        GrantId = "hpd.payments.owner-ledger.advance",
        Audience = BaseModuleMutationAudience.Service,
        RequestTypeId = "hpd.payments.owner-ledger.advance.request",
        ResultTypeId = "hpd.payments.owner-ledger.advance.result",
        SystemCollectionIds = [PaymentsLedgerHead.Collection.Id, PaymentsOwnerState.Collection.Id],
        SystemSourceGrants =
        [
            new() { CollectionId = PaymentsLedgerHead.Collection.Id, GrantId = "hpd.payments.ledger-head.source" },
            new() { CollectionId = PaymentsOwnerState.Collection.Id, GrantId = "hpd.payments.owner-state.source" },
        ],
        GenerationCellIds = [LedgerCellId, OwnerCellId],
        ImportedSubjectContractIds = [],
        Template = Template(),
        Limits = Limits(),
        ReceiptPolicy = new BaseModuleMutationReceiptPolicy { FormatVersion = 1, Lifetime = TimeSpan.FromDays(30) },
        Checksum = BaseModuleMutationChecksum.Create(new byte[BaseModuleMutationChecksum.Length]),
    });

    /// <summary>Gets the provider-owned owner-generation cell installed by a Payments host.</summary>
    public static BaseModuleGenerationCellDefinition OwnerCell { get; } = Cell(OwnerCellId);

    /// <summary>Gets the provider-owned ledger-generation cell installed by a Payments host.</summary>
    public static BaseModuleGenerationCellDefinition LedgerCell { get; } = Cell(LedgerCellId);

    private static BaseModuleGenerationCellDefinition Cell(string id) => new()
    {
        Id = id, Version = 1, OwningModuleId = "hpd.payments",
        Scope = BaseModuleGenerationScope.TenantAndKey, MaximumKeyUtf8Bytes = 128, MaximumCellsPerOperation = 2,
    };

    private static BaseModuleMutationTemplate Template() => new()
    {
        Preconditions = [],
        Captures =
        [
            Node.CaptureGeneration("ledger-generation", LedgerCellId, Request("capture.ledger-generation", RequestProperties.OwnerId), BaseModuleGenerationAbsenceBehavior.AllowEither),
            Node.CaptureRecord("ledger-record", LedgerId("capture.ledger-record"), BaseModuleCapturePresence.AllowEither),
            Node.CaptureGeneration("owner-generation", OwnerCellId, Request("capture.owner-generation", RequestProperties.OwnerId), BaseModuleGenerationAbsenceBehavior.AllowEither),
            Node.CaptureRecord("owner-record", OwnerId("capture.owner-record"), BaseModuleCapturePresence.AllowEither),
        ],
        Guards =
        [
            Node.Or("ledger-admitted", "ledger-missing", "ledger-equal"),
            Node.Generation("ledger-equal", "ledger-generation", BaseModuleGenerationComparisonKind.MustEqual, Request("guard.ledger.expected", RequestProperties.ExpectedLedgerGeneration)!),
            Node.Generation("ledger-missing", "ledger-generation", BaseModuleGenerationComparisonKind.MustBeMissing),
            Node.Or("owner-admitted", "owner-missing", "owner-equal"),
            Node.Generation("owner-equal", "owner-generation", BaseModuleGenerationComparisonKind.MustEqual, Request("guard.owner.expected", RequestProperties.ExpectedOwnerGeneration)!),
            Node.Generation("owner-missing", "owner-generation", BaseModuleGenerationComparisonKind.MustBeMissing),
        ],
        Body = Node.Block(
            Node.Require("require-owner", "owner-admitted", "hpd.payments.owner-generation.conflict"),
            Node.Require("require-ledger", "ledger-admitted", "hpd.payments.ledger-generation.conflict"),
            Node.Upsert("write-owner", OwnerId("write.owner.id"), Owner("owner.create"), Owner("owner.update"), RecordUpsertUpdateMode.Replace),
            Node.Upsert("write-ledger", LedgerId("write.ledger.id"), Ledger("ledger.create"), Ledger("ledger.update"), RecordUpsertUpdateMode.Replace),
            Node.IncrementGeneration("advance-owner", "owner-generation", createIfAbsent: true),
            Node.IncrementGeneration("advance-ledger", "ledger-generation", createIfAbsent: true)),
        Result = Node.Result(Node.ResultObject("result",
            Node.Property(ResultProperties.LedgerGeneration, Node.ResultingGeneration("result.ledger-generation", "ledger-generation")),
            Node.Property(ResultProperties.OwnerGeneration, Node.ResultingGeneration("result.owner-generation", "owner-generation")))),
    };

    private static BaseModuleRecordObject<PaymentsOwnerState> Owner(string id) => Node.Object(id,
        Node.Field(PaymentsOwnerState.Fields.LastOperation, Request(id + ".operation", RequestProperties.OperationId)),
        Node.Field(PaymentsOwnerState.Fields.OwnerId, Request(id + ".owner", RequestProperties.OwnerId)));

    private static BaseModuleRecordObject<PaymentsLedgerHead> Ledger(string id) => Node.Object(id,
        Node.Field(PaymentsLedgerHead.Fields.LastOperation, Request(id + ".operation", RequestProperties.OperationId)),
        Node.Field(PaymentsLedgerHead.Fields.OwnerId, Request(id + ".owner", RequestProperties.OwnerId)));

    private static BaseModuleValue<BaseRecordId<PaymentsOwnerState>> OwnerId(string id) =>
        Node.RecordIdFromString<PaymentsOwnerState>(id, Request(id + ".source", RequestProperties.OwnerId));

    private static BaseModuleValue<BaseRecordId<PaymentsLedgerHead>> LedgerId(string id) =>
        Node.RecordIdFromString<PaymentsLedgerHead>(id, Request(id + ".source", RequestProperties.OwnerId));

    private static BaseModuleValue<TValue> Request<TValue>(string id, BaseModuleRequestProperty<AdvanceOwnerGenerationRequest, TValue> property) =>
        Node.Request(id, property);

    private static BaseModuleMutationLimits Limits() => new()
    {
        MaximumCaptures = 4, MaximumRecordCaptures = 2, MaximumRelationTargetCaptures = 1, MaximumGenerationCaptures = 2, MaximumRecordMutations = 2,
        MaximumGenerationReads = 2, MaximumGenerationComparisons = 4, MaximumGenerationIncrements = 2, MaximumGuardNodes = 8, MaximumGuardDepth = 4,
        MaximumStatements = 8, MaximumBranches = 2, MaximumExpressionNodes = 64, MaximumPreconditions = 0, MaximumRequestGuardEvaluations = 0, MaximumStaticSetMembers = 0, MaximumStaticSetComparisons = 0,
        MaximumDisabledCaptures = 0, MaximumRemovedFields = 0,
        MaximumReadIntervals = 8, MaximumSubjectValidations = 1,
        MaximumAuthorityReads = 16, MaximumRelationChecks = 1, MaximumUniqueConstraintChecks = 1, MaximumRequestBytes = 4096,
        MaximumSelectedBytes = 65_536, MaximumGenerationBytes = 4096, MaximumEvidenceBytes = 65_536, MaximumWrittenBytes = 65_536,
        MaximumFactBytes = 65_536, MaximumJournalBytes = 65_536, MaximumReceiptBytes = 65_536, MaximumResultBytes = 4096, MaximumTransientBytes = 262_144,
        Deadlines = new BaseAtomicMutationDeadlines
        {
            AcquisitionTimeout = TimeSpan.FromSeconds(5), TransactionTimeout = TimeSpan.FromSeconds(30),
            CommitObservationTimeout = TimeSpan.FromSeconds(30), ReceiptResolutionTimeout = TimeSpan.FromSeconds(30),
        },
    };
}

/// <summary>Installs the complete Payments BASE persistence graph.</summary>
public static class PaymentsBaseModuleExtensions
{
    /// <summary>Adds the private Payments collections, guarded cells, and generated operation.</summary>
    public static HPDBaseBuilder AddPaymentsModuleMutations(this HPDBaseBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder
            .AddCollection(PaymentsOwnerState.Collection)
            .AddCollection(PaymentsLedgerHead.Collection)
            .AddModuleGenerationCell(PaymentsOwnerGenerationMutation.OwnerCell)
            .AddModuleGenerationCell(PaymentsOwnerGenerationMutation.LedgerCell)
            .AddModuleMutation(PaymentsOwnerGenerationMutation.Definition, PaymentsOwnerGenerationMutation.Identity);
    }
}

/// <summary>Executes the installed Payments owner/ledger mutation through a principal-bound BASE session.</summary>
public sealed class PaymentsOwnerLedgerMutationClient
{
    /// <summary>Atomically updates both private records and compare-bound generations.</summary>
    public static ValueTask<BaseResult<BaseModuleMutationExecutionResult<AdvanceOwnerGenerationResult>>> ExecuteAsync(
        BaseSession session,
        AdvanceOwnerGenerationRequest request,
        BaseMutationRequestIdentity identity,
        BaseModuleMutationExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(identity);
        return session.ModuleMutations.Get(PaymentsOwnerGenerationMutation.Identity)
            .ExecuteAsync(request, identity, options, cancellationToken);
    }
}

/// <summary>Identifies one Payments aggregate mutation and its expected guarded generations.</summary>
public sealed record AdvanceOwnerGenerationRequest
{
    /// <summary>Gets the canonical Payments owner identity.</summary>
    [BaseField("hpd.payments.owner-ledger.owner-id", MinimumUtf8Bytes = 1, MaximumUtf8Bytes = 128)]
    public required string OwnerId { get; init; }

    /// <summary>Gets the module-owned semantic operation identity.</summary>
    [BaseField("hpd.payments.owner-ledger.operation-id")]
    public required string OperationId { get; init; }

    /// <summary>Gets the expected owner generation, or null for first creation.</summary>
    [BaseField("hpd.payments.owner-ledger.expected-owner-generation")]
    public BaseModuleGeneration? ExpectedOwnerGeneration { get; init; }

    /// <summary>Gets the expected ledger generation, or null for first creation.</summary>
    [BaseField("hpd.payments.owner-ledger.expected-ledger-generation")]
    public BaseModuleGeneration? ExpectedLedgerGeneration { get; init; }
}

/// <summary>Returns both newly committed opaque Payments generations.</summary>
public sealed record AdvanceOwnerGenerationResult
{
    /// <summary>Gets the newly committed owner generation.</summary>
    [BaseField("hpd.payments.owner-ledger.result.owner-generation")]
    public required BaseModuleGeneration OwnerGeneration { get; init; }

    /// <summary>Gets the newly committed ledger generation.</summary>
    [BaseField("hpd.payments.owner-ledger.result.ledger-generation")]
    public required BaseModuleGeneration LedgerGeneration { get; init; }
}

[JsonSerializable(typeof(PaymentsOwnerState))]
[JsonSerializable(typeof(PaymentsLedgerHead))]
[JsonSerializable(typeof(AdvanceOwnerGenerationRequest))]
[JsonSerializable(typeof(AdvanceOwnerGenerationResult))]
internal sealed partial class PaymentsBaseJsonContext : JsonSerializerContext;
