using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Base;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Invocation;
using HPD.Graph.Abstractions.Registry;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;

namespace HPD.Graph.Base;

/// <summary>Contains one closed durable graph-execution activation input.</summary>
public sealed record BaseGraphActivationInput
{
    /// <summary>Gets the exact graph definition identity.</summary>
    [BaseField("hpd.graph.activation.input.graphId", MaximumUtf8Bytes = 256), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required string GraphId { get; init; }
    /// <summary>Gets the exact graph semantic version.</summary>
    [BaseField("hpd.graph.activation.input.graphVersion", MaximumUtf8Bytes = 256), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required string GraphVersion { get; init; }
    /// <summary>Gets the SHA-256 checksum of the installed graph definition.</summary>
    [BaseField("hpd.graph.activation.input.graphChecksum", MinimumBytes = 32, MaximumBytes = 32), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required BaseBinary GraphChecksum { get; init; }
    /// <summary>Gets the stable logical execution identity.</summary>
    [BaseField("hpd.graph.activation.input.executionId", MaximumUtf8Bytes = 256), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required string ExecutionId { get; init; }
    /// <summary>Gets canonical graph input encoded as UTF-8 JSON.</summary>
    [BaseField("hpd.graph.activation.input.canonicalInput", MaximumCanonicalJsonBytes = 1_048_576, JsonShape = BaseJsonShape.ObjectOrArray,
        MaximumJsonDepth = 64, MaximumJsonArrayItems = 16_384, MaximumJsonObjectProperties = 16_384,
        MaximumJsonTotalNodes = 65_536, MaximumJsonTotalStringUtf8Bytes = 1_048_576, MaximumJsonTotalNameUtf8Bytes = 1_048_576)]
    [BaseFieldConfidentiality(BaseFieldConfidentiality.Confidential)]
    [BaseFieldDisclosure(RecordRead = BaseRecordDisclosure.Omit, Event = BaseProjectionDisclosure.Omit,
        Realtime = BaseProjectionDisclosure.Omit, Diagnostic = BaseProjectionDisclosure.Omit,
        AdministrativeDataExport = BaseProjectionDisclosure.Omit, OrdinaryDataExport = BaseProjectionDisclosure.Omit,
        Indexing = BaseIndexDisclosure.Forbidden)]
    public required BaseCanonicalJson CanonicalInput { get; init; }
    /// <summary>Gets the optional logical interval start as Unix milliseconds.</summary>
    [BaseField("hpd.graph.activation.input.logicalIntervalStart", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public long? LogicalIntervalStart { get; init; }
    /// <summary>Gets the optional logical interval end as Unix milliseconds.</summary>
    [BaseField("hpd.graph.activation.input.logicalIntervalEnd", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public long? LogicalIntervalEnd { get; init; }
    /// <summary>Gets what the execution belongs to, such as a session; deleting the owner's executions removes it too.</summary>
    [BaseField("hpd.graph.activation.input.ownerKey", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable, MaximumUtf8Bytes = 512), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public string? OwnerKey { get; init; }
    /// <summary>
    /// Gets, for a continuation, the number of entries the execution's journal held when the continuation was
    /// scheduled. A continuation resumes from the journal store, which must hold at least this many entries.
    /// </summary>
    [BaseField("hpd.graph.activation.input.journalLength", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public long? JournalLength { get; init; }
}

/// <summary>Contains one closed durable graph-execution activation result.</summary>
public sealed record BaseGraphActivationResult
{
    /// <summary>Gets the stable logical execution identity.</summary>
    [BaseField("hpd.graph.activation.result.executionId", MaximumUtf8Bytes = 256), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required string ExecutionId { get; init; }
    /// <summary>Gets the terminal graph execution state.</summary>
    [BaseField("hpd.graph.activation.result.outcome", AllowedEnumLiterals = ["succeeded", "suspended"]), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required BaseGraphActivationOutcome Outcome { get; init; }
    /// <summary>Gets the canonical checksum of completed node identities.</summary>
    [BaseField("hpd.graph.activation.result.completedNodesChecksum", MinimumBytes = 32, MaximumBytes = 32), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required BaseBinary CompletedNodesChecksum { get; init; }
    /// <summary>Gets the number of entries the execution's journal held when the activation returned.</summary>
    [BaseField("hpd.graph.activation.result.journalLength"), BaseFieldConfidentiality(BaseFieldConfidentiality.Internal)]
    public required long JournalLength { get; init; }
}

/// <summary>Defines the terminal outcome of one graph activation.</summary>
[JsonConverter(typeof(BaseClosedEnumJsonConverter<BaseGraphActivationOutcome>))]
public enum BaseGraphActivationOutcome
{
    /// <summary>The graph completed successfully.</summary>
    [JsonStringEnumMemberName("succeeded")] Succeeded = 0,
    /// <summary>
    /// The execution suspended. Its journal holds everything it did, and a continuation was scheduled atomically.
    /// </summary>
    [JsonStringEnumMemberName("suspended")] Suspended = 1,
}

[BaseActivationDtoAuthority(
    "hpd.graph.activation.dto.v2", 2, "hpd.graph",
    "hpd.graph.type.activation-input.v2", "hpd.graph.type.activation-result.v2",
    typeof(BaseGraphActivationJsonContext), typeof(BaseGraphActivationInput), typeof(BaseGraphActivationResult))]
internal static partial class BaseGraphActivationDtos;

/// <summary>Contains one sealed graph activation registration and its input authority.</summary>
public sealed class BaseGraphActivationDefinition
{
    internal BaseGraphActivationDefinition(
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> initial,
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> resume,
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> pollingResume,
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> operatorResume,
        byte[] graphChecksum,
        string graphId,
        string graphVersion)
    {
        Registration = initial;
        ResumeRegistration = resume;
        PollingResumeRegistration = pollingResume;
        OperatorResumeRegistration = operatorResume;
        GraphChecksum = graphChecksum.ToArray();
        GraphId = new string(graphId.AsSpan());
        GraphVersion = new string(graphVersion.AsSpan());
    }

    /// <summary>Gets the graph-owned activation registration installed into HPD.Base.</summary>
    public BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> Registration { get; }
    /// <summary>Gets the ordinary continuation registration, which resumes an execution from its journal.</summary>
    public BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> ResumeRegistration { get; }
    /// <summary>Gets the polling continuation registration, which resumes an execution from its journal.</summary>
    public BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> PollingResumeRegistration { get; }
    /// <summary>Gets the operator continuation registration, which resumes an execution from its journal.</summary>
    public BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> OperatorResumeRegistration { get; }
    /// <summary>Gets the exact installed graph checksum.</summary>
    public ReadOnlyMemory<byte> GraphChecksum { get; }
    /// <summary>Gets the exact graph identity.</summary>
    public string GraphId { get; }
    /// <summary>Gets the exact graph semantic version.</summary>
    public string GraphVersion { get; }

    /// <summary>
    /// Creates one graph-bound activation input from canonical UTF-8 JSON. An activation starts the execution when its
    /// journal store holds none, and otherwise resumes it from there. A continuation
    /// (<see cref="ResumeRegistration"/> and the other resume roles) gives <paramref name="journalLength"/>: the number
    /// of entries the journal held when it was scheduled.
    /// </summary>
    public BaseGraphActivationInput CreateInput(
        string executionId,
        ReadOnlyMemory<byte> canonicalInput,
        long? logicalIntervalStart = null,
        long? logicalIntervalEnd = null,
        string? ownerKey = null,
        long? journalLength = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        byte[] normalized = BaseGraphActivationRegistration.CanonicalJson(canonicalInput.Span);
        if (!normalized.AsSpan().SequenceEqual(canonicalInput.Span))
            throw new InvalidOperationException("hpd.graph.activation.inputNotCanonical");
        if (logicalIntervalStart is < 0 || logicalIntervalEnd is < 0
            || logicalIntervalStart is not null && logicalIntervalEnd is not null
                && logicalIntervalStart > logicalIntervalEnd)
            throw new InvalidOperationException("hpd.graph.activation.intervalInvalid");
        if (journalLength is < 1)
            throw new InvalidOperationException("hpd.graph.activation.journalLengthInvalid");
        if (ownerKey is { Length: 0 })
            throw new InvalidOperationException("hpd.graph.activation.ownerKeyInvalid");
        return new BaseGraphActivationInput
        {
            GraphId = GraphId,
            GraphVersion = GraphVersion,
            GraphChecksum = BaseBinary.From(GraphChecksum.Span),
            ExecutionId = new string(executionId.AsSpan()),
            CanonicalInput = BaseCanonicalJson.ParseAndValidate(canonicalInput.Span, BaseGraphActivationRegistration.CanonicalJsonLimits),
            LogicalIntervalStart = logicalIntervalStart,
            LogicalIntervalEnd = logicalIntervalEnd,
            OwnerKey = ownerKey is null ? null : new string(ownerKey.AsSpan()),
            JournalLength = journalLength,
        };
    }

    /// <summary>Creates one durable Base schedule targeting this exact graph activation.</summary>
    public BaseGeneratedScheduleRegistration CreateSchedule(
        GraphScheduleConfig schedule,
        string scheduleId,
        int scheduleVersion,
        string manageGrantId,
        string materializeGrantId,
        int priority = 0,
        long maximumSplayMilliseconds = 0)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scheduleVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(manageGrantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(materializeGrantId);
        byte[] seedBytes = schedule.DefaultInput is { } seed
            ? Encoding.UTF8.GetBytes(seed.GetRawText())
            : "{}"u8.ToArray();
        byte[] canonicalSeed = BaseGraphActivationRegistration.CanonicalJson(seedBytes);
        BaseGraphActivationInput input = CreateInput($"schedule:{scheduleId}", canonicalSeed);
        BaseScheduleMisfirePolicy misfire = schedule.MisfirePolicy switch
        {
            ScheduleMisfirePolicyConfig.Skip => BaseScheduleMisfirePolicy.Skip,
            ScheduleMisfirePolicyConfig.RunOnce => BaseScheduleMisfirePolicy.RunLatest,
            ScheduleMisfirePolicyConfig.RunAllMissed => BaseScheduleMisfirePolicy.RunAll,
            _ => throw new InvalidOperationException("hpd.graph.activation.scheduleInvalid"),
        };
        BaseScheduleOverlapPolicy overlap = schedule.ConcurrencyPolicy switch
        {
            ScheduleConcurrencyPolicyConfig.AllowOverlap => BaseScheduleOverlapPolicy.Allow,
            ScheduleConcurrencyPolicyConfig.SkipIfRunning => BaseScheduleOverlapPolicy.SkipWhileActive,
            ScheduleConcurrencyPolicyConfig.Queue => BaseScheduleOverlapPolicy.Queue,
            ScheduleConcurrencyPolicyConfig.CancelPrevious => BaseScheduleOverlapPolicy.CancelPrevious,
            _ => throw new InvalidOperationException("hpd.graph.activation.scheduleInvalid"),
        };
        return BaseScheduleDefinitionBuilder.CreateGenerated(new BaseScheduleDefinitionDraft
        {
            Id = scheduleId,
            Version = scheduleVersion,
            OwningModuleId = "hpd.graph",
            ManageGrantId = manageGrantId,
            MaterializeGrantId = materializeGrantId,
            Expression = new BaseCronSchedule(schedule.CronExpression, schedule.TimeZoneId),
            GapPolicy = BaseTimeGapPolicy.NextValid,
            TimeOverlapPolicy = BaseTimeOverlapPolicy.Both,
            MisfirePolicy = misfire,
            ActivationOverlapPolicy = overlap,
            OverlapKeyKind = BaseScheduleOverlapKeyKind.Schedule,
            Priority = priority,
            MaximumSplayMilliseconds = maximumSplayMilliseconds,
        }, Registration, BaseGraphActivationDtos.HPDBaseActivationDtoAuthority, input);
    }
}

/// <summary>Builds exact HPD-Graph activation registrations for HPD.Base.</summary>
public static class BaseGraphActivationRegistration
{
    internal static BaseCanonicalJsonLimits CanonicalJsonLimits { get; } = new()
    {
        MaximumCanonicalBytes = 1_048_576,
        MaximumDepth = 64,
        MaximumTotalNodes = 65_536,
        MaximumTotalStringUtf8Bytes = 1_048_576,
        MaximumTotalNameUtf8Bytes = 1_048_576,
        MaximumArrayItemsPerContainer = 16_384,
        MaximumObjectPropertiesPerContainer = 16_384,
    };

    /// <summary>Creates one graph-version-bound activation and Native-AOT-safe handler factory.</summary>
    public static BaseGraphActivationDefinition Create(
        GraphConfig graph,
        int definitionVersion,
        BaseActivationGrantSet grants,
        BaseActivationLimits limits,
        ImmutableArray<string> sourceGrantIds)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(definitionVersion);
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(limits);
        byte[] graphBytes = CanonicalGraphBytes(graph);
        byte[] graphChecksum = SHA256.HashData(graphBytes);
        GraphConfig retained = JsonSerializer.Deserialize(
            graphBytes, HPD.Graph.Abstractions.Serialization.GraphConfigJsonSerializerContext.Default.GraphConfig)
            ?? throw new InvalidOperationException("hpd.graph.activation.definitionInvalid");
        BaseActivationRegistrationIdentity<BaseGraphActivationInput, BaseGraphActivationResult>? resumeIdentity = null;

        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> Build(
            string role,
            bool continuation)
        {
            string definitionId = $"hpd.graph.{role}.{graph.GraphId}";
            var definition = new BaseActivationDefinitionDraft
            {
                Id = definitionId,
                Version = definitionVersion,
                OwningModuleId = "hpd.graph",
                ExecutionClass = BaseActivationExecutionClass.AtLeastOnceWorker,
                ReceiptRetention = new BaseActivationReceiptRetentionPolicy
                {
                    FormatVersion = 1,
                    DuplicateResolutionLifetime = TimeSpan.FromHours(24),
                    ProtectedBackupCoverage = BaseActivationProtectedBackupCoverage.NotRequired,
                },
                Grants = grants,
                SourceGrantIds = sourceGrantIds,
                Retry = new BaseActivationRetryProfile
                {
                    MaximumAttempts = limits.MaximumAttempts,
                    InitialDelayMilliseconds = 1_000,
                    MaximumDelayMilliseconds = 300_000,
                    MultiplierNumerator = 2,
                    MultiplierDenominator = 1,
                    JitterBasisPoints = 1_000,
                    RetryableFailureCodes =
                    [
                        "hpd.graph.execution.transient",
                        BaseGraphActivationFailures.Interrupted,
                        BaseGraphActivationFailures.Claimed,
                        BaseGraphActivationFailures.ContinuationFailed,
                    ],
                },
                Limits = limits,
                Handler = new BaseActivationHandlerDraft
                {
                    Id = $"hpd.graph.{role}-handler",
                    Version = 1,
                    FactoryId = $"hpd.graph.{role}-handler.{graph.GraphId}.{graph.GraphVersion}",
                    WorkerSubjectKind = AccessSubjectKind.ServicePrincipal,
                    SemanticAuthority = BaseActivationHandlerSemanticAuthority.Create(
                        $"hpd.graph.{role}.graph-config", 1, graphBytes),
                },
            };
            return BaseActivationDefinitionBuilder.CreateGenerated(
                definition, BaseGraphActivationDtos.HPDBaseActivationDtoAuthority,
                services => new BaseGraphActivationHandler(services, retained, graphChecksum,
                    resumeIdentity ?? throw new InvalidOperationException("hpd.graph.activation.definitionInvalid"),
                    continuation));
        }

        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> initial =
            Build("execute", continuation: false);
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> resume =
            Build("resume", continuation: true);
        resumeIdentity = resume.Identity;
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> pollingResume =
            Build("polling-resume", continuation: true);
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> operatorResume =
            Build("operator-resume", continuation: true);
        return new BaseGraphActivationDefinition(
            initial, resume, pollingResume, operatorResume,
            graphChecksum, graph.GraphId, graph.GraphVersion);
    }

    private static byte[] CanonicalGraphBytes(GraphConfig graph)
    {
        byte[] source = JsonSerializer.SerializeToUtf8Bytes(
            graph, HPD.Graph.Abstractions.Serialization.GraphConfigJsonSerializerContext.Default.GraphConfig);
        using JsonDocument document = JsonDocument.Parse(source);
        using var stream = new MemoryStream(source.Length);
        using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, document.RootElement);
        return stream.ToArray();
    }

    /// <summary>Normalizes one UTF-8 JSON value to Graph's canonical property ordering.</summary>
    public static byte[] CanonicalJson(ReadOnlySpan<byte> source)
    {
        using JsonDocument document = JsonDocument.Parse(source.ToArray());
        using var stream = new MemoryStream(source.Length);
        using (var writer = new Utf8JsonWriter(stream)) WriteCanonical(writer, document.RootElement);
        return stream.ToArray();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in value.EnumerateObject().OrderBy(static item => item.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: writer.WriteStringValue(value.GetString()); break;
            case JsonValueKind.Number: writer.WriteRawValue(value.GetRawText(), skipInputValidation: false); break;
            case JsonValueKind.True: writer.WriteBooleanValue(true); break;
            case JsonValueKind.False: writer.WriteBooleanValue(false); break;
            case JsonValueKind.Null: writer.WriteNullValue(); break;
            default: throw new JsonException("Unsupported graph definition token.");
        }
    }
}

/// <summary>The stable failure codes of graph activations.</summary>
public static class BaseGraphActivationFailures
{
    /// <summary>The input does not match the activation's graph or role.</summary>
    public const string ContractInvalid = "hpd.graph.execution.contractInvalid";

    /// <summary>A continuation names more journal entries than the journal store holds.</summary>
    public const string JournalMissing = "hpd.graph.execution.journalMissing";

    /// <summary>The execution failed; its journal ended.</summary>
    public const string Failed = "hpd.graph.execution.failed";

    /// <summary>The execution stopped before its journal ended. Retrying resumes it from the journal.</summary>
    public const string Interrupted = "hpd.graph.execution.interrupted";

    /// <summary>Another activation or process holds the claim on the execution. Retrying waits for it.</summary>
    public const string Claimed = "hpd.graph.execution.claimed";

    /// <summary>The journal cannot be resumed with this graph: <see cref="HPD.Graph.Abstractions.Journal.GraphResumeException"/>.</summary>
    public const string ResumeRefused = "hpd.graph.execution.resumeRefused";

    /// <summary>The execution suspended, and its continuation could not be scheduled. Retrying schedules it.</summary>
    public const string ContinuationFailed = "hpd.graph.execution.continuationFailed";
}

internal sealed class BaseGraphActivationHandler(
    IServiceProvider services,
    GraphConfig graph,
    byte[] graphChecksum,
    BaseActivationRegistrationIdentity<BaseGraphActivationInput, BaseGraphActivationResult> continuationIdentity,
    bool continuation)
    : IBaseActivationHandler<BaseGraphActivationInput, BaseGraphActivationResult>
{
    public async ValueTask<BaseActivationHandlerResult<BaseGraphActivationResult>> ExecuteAsync(
        BaseActivationContext context,
        BaseGraphActivationInput input,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(input.GraphId, graph.GraphId, StringComparison.Ordinal)
            || !string.Equals(input.GraphVersion, graph.GraphVersion, StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(input.GraphChecksum.ToArray(), graphChecksum)
            || string.IsNullOrWhiteSpace(input.ExecutionId)
            || !input.CanonicalInput.IsValid
            || continuation != (input.JournalLength is not null)
            || input.JournalLength is < 1
            || input.OwnerKey is { Length: 0 })
            return Failure(BaseGraphActivationFailures.ContractInvalid, retryable: false);

        // A scheduled occurrence is its own execution; a continuation carries the execution id it continues.
        string executionId = continuation ? input.ExecutionId : context.OccurrenceId ?? input.ExecutionId;
        var journal = new BaseGraphJournalStore(context);
        IReadOnlyList<GraphJournalEntry> recorded = await journal.ReadAsync(executionId, 0, cancellationToken)
            .ConfigureAwait(false);
        if (input.JournalLength is long expected && recorded.Count < expected)
            return Failure(BaseGraphActivationFailures.JournalMissing, retryable: false);
        if (recorded is [.., ExecutionEndedEntry ended])
        {
            // A retried or duplicate activation of an execution that has ended reports how it ended.
            return ended.Status == GraphExecutionStatus.Succeeded
                ? Result(executionId, CompletedFromJournal(recorded), BaseGraphActivationOutcome.Succeeded, recorded.Count)
                : Failure(BaseGraphActivationFailures.Failed, retryable: false);
        }

        var runtimeGraph = new GraphConfigCompiler().Compile(graph);
        var graphContext = new GraphContext(executionId, runtimeGraph, services, enableSharedData: true)
        {
            OwnerKey = input.OwnerKey,
        };
        SeedInput(graphContext, input.CanonicalInput.Utf8.Span);
        graphContext.SharedData?["base.activation.id"] = context.Claim.ActivationId;
        if (context.OccurrenceId is not null)
            graphContext.SharedData?["base.activation.occurrenceId"] = context.OccurrenceId;
        graphContext.SharedData?["base.activation.requestedDueAt"] = context.RequestedDueAt;
        graphContext.SharedData?["base.activation.effectiveDueAt"] = context.EffectiveDueAt;
        if (input.LogicalIntervalStart is long intervalStart)
            graphContext.SharedData?["base.activation.logicalIntervalStart"] = intervalStart;
        if (input.LogicalIntervalEnd is long intervalEnd)
            graphContext.SharedData?["base.activation.logicalIntervalEnd"] = intervalEnd;

        // Each attempt of an activation claims the execution as itself, so a stale attempt that is still running
        // keeps a later one out until its claim lapses.
        var orchestrator = new GraphOrchestrator<GraphContext>(
            services,
            artifactRegistry: services.GetService(typeof(IArtifactRegistry)) as IArtifactRegistry,
            graphRegistry: services.GetService(typeof(IGraphRegistry)) as IGraphRegistry,
            handlerRegistry: services.GetService(typeof(IGraphHandlerRegistry)) as IGraphHandlerRegistry,
            journalStore: journal,
            journalOptions: new GraphJournalOptions
            {
                Owner = ClaimOwner(context.Claim),
            });
        try
        {
            if (recorded.Count == 0)
                await orchestrator.ExecuteAsync(graphContext, cancellationToken).ConfigureAwait(false);
            else
                await orchestrator.ResumeAsync(graphContext, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (GraphExecutionClaimedException)
        {
            return Failure(BaseGraphActivationFailures.Claimed, retryable: true);
        }
        catch (GraphResumeException)
        {
            return Failure(BaseGraphActivationFailures.ResumeRefused, retryable: false);
        }
        catch (GraphSuspendedException)
        {
            long length = (await journal.ReadAsync(executionId, 0, CancellationToken.None).ConfigureAwait(false)).Count;
            return await ScheduleContinuationAsync(context, input, executionId, length, graphContext, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            IReadOnlyList<GraphJournalEntry> after = await journal.ReadAsync(executionId, 0, CancellationToken.None)
                .ConfigureAwait(false);
            return after is [.., ExecutionEndedEntry]
                ? Failure(BaseGraphActivationFailures.Failed, retryable: false)
                : Failure(BaseGraphActivationFailures.Interrupted, retryable: true);
        }

        long finished = (await journal.ReadAsync(executionId, 0, CancellationToken.None).ConfigureAwait(false)).Count;
        return Result(executionId, graphContext.CompletedNodes, BaseGraphActivationOutcome.Succeeded, finished);
    }

    /// <summary>The owner an activation attempt claims executions as.</summary>
    internal static string ClaimOwner(BaseActivationClaimAuthority claim) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"hpd.base.activation:{claim.ActivationId}:{claim.ClaimEpoch}");

    // The journal is durable already; this only schedules the continuation, fenced to this activation's claim and
    // atomic with recording it, so a retried activation schedules it once.
    private async ValueTask<BaseActivationHandlerResult<BaseGraphActivationResult>> ScheduleContinuationAsync(
        BaseActivationContext context,
        BaseGraphActivationInput input,
        string executionId,
        long journalLength,
        GraphContext graphContext,
        CancellationToken cancellationToken)
    {
        string continuationId = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"continuation_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(executionId)))}_{journalLength}");
        BaseMutationRequestFingerprint fingerprint = BaseMutationRequestFingerprint.Create(
            SHA256.HashData(Encoding.UTF8.GetBytes(continuationId)));
        BaseGraphActivationInput resumeInput = new()
        {
            GraphId = input.GraphId,
            GraphVersion = input.GraphVersion,
            GraphChecksum = BaseBinary.From(input.GraphChecksum.ToArray()),
            ExecutionId = executionId,
            CanonicalInput = input.CanonicalInput,
            LogicalIntervalStart = input.LogicalIntervalStart,
            LogicalIntervalEnd = input.LogicalIntervalEnd,
            OwnerKey = input.OwnerKey,
            JournalLength = journalLength,
        };
        BaseModuleMutationExecutionOptions options = context.GuardModuleMutationAndCreateActivation(
            "graph-continuation", 1, fingerprint,
            continuationIdentity,
            resumeInput,
            checked(context.EffectiveDueAt + 60_000), "graph-resume", 2);
        BaseMutationRequestIdentity identity = context.DeriveChildIdentity("graph-continuation", 1, fingerprint);
        BaseResult<BaseModuleMutationExecutionResult<BaseGraphContinuationResult>> scheduled =
            await context.ExecuteModuleMutationAsync(
                BaseGraphContinuationMutation.Identity,
                new BaseGraphContinuationRequest
                {
                    ContinuationId = continuationId,
                    ExecutionId = executionId,
                    GraphId = input.GraphId,
                    GraphVersion = input.GraphVersion,
                    GraphChecksum = Convert.ToHexStringLower(graphChecksum),
                },
                identity,
                options,
                cancellationToken).ConfigureAwait(false);
        return scheduled is BaseSuccess<BaseModuleMutationExecutionResult<BaseGraphContinuationResult>>
            ? Result(executionId, graphContext.CompletedNodes, BaseGraphActivationOutcome.Suspended, journalLength)
            : Failure(BaseGraphActivationFailures.ContinuationFailed, retryable: true);
    }

    private static BaseActivationHandlerResult<BaseGraphActivationResult> Failure(string code, bool retryable) =>
        new BaseActivationFailed<BaseGraphActivationResult> { FailureCode = code, Retryable = retryable };

    // The top-level nodes the journal's commits completed, for an execution that ended before this activation.
    private static IEnumerable<string> CompletedFromJournal(IReadOnlyList<GraphJournalEntry> entries)
    {
        var completed = new HashSet<string>(StringComparer.Ordinal);
        if (entries is [ExecutionStartedEntry { UnchangedNodes: { } unchanged }, ..])
            completed.UnionWith(unchanged);
        foreach (NodeSettledEntry settled in entries.OfType<NodeSettledEntry>())
        {
            if (!settled.NodePath.Contains('/', StringComparison.Ordinal))
                completed.UnionWith(settled.Commit.Completed);
        }
        return completed;
    }

    private static BaseActivationHandlerResult<BaseGraphActivationResult> Result(
        string executionId,
        IEnumerable<string> completedNodes,
        BaseGraphActivationOutcome outcome,
        long journalLength)
    {
        byte[] completed = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
            '\n', completedNodes.Order(StringComparer.Ordinal))));
        return new BaseActivationSucceeded<BaseGraphActivationResult>
        {
            Result = new BaseGraphActivationResult
            {
                ExecutionId = executionId,
                Outcome = outcome,
                CompletedNodesChecksum = BaseBinary.From(completed),
                JournalLength = journalLength,
            },
        };
    }

    private static void SeedInput(GraphContext context, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return;
        using JsonDocument document = JsonDocument.Parse(bytes.ToArray());
        object value = ConvertJson(document.RootElement);
        context.Channels["input:workflow"].Set(value);
        context.SharedData?["input"] = value;
        if (document.RootElement.ValueKind != JsonValueKind.Object) return;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            object propertyValue = ConvertJson(property.Value);
            context.Channels[$"input:{property.Name}"].Set(propertyValue);
            context.SharedData?[property.Name] = propertyValue;
        }
    }

    private static object ConvertJson(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(
            static property => property.Name, static property => ConvertJson(property.Value), StringComparer.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Select(ConvertJson).ToArray(),
        JsonValueKind.String => element.GetString() ?? string.Empty,
        JsonValueKind.Number when element.TryGetInt64(out long integer) => integer,
        JsonValueKind.Number when element.TryGetDecimal(out decimal number) => number,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null!,
        _ => throw new JsonException("Unsupported canonical graph input token."),
    };
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(BaseGraphActivationInput))]
[JsonSerializable(typeof(BaseGraphActivationResult))]
[JsonSerializable(typeof(BaseGraphJournalRecord))]
[JsonSerializable(typeof(BaseGraphJournalBlockRecord))]
[JsonSerializable(typeof(BaseNodeResultRecord))]
[JsonSerializable(typeof(BaseArtifactRecord))]
[JsonSerializable(typeof(BaseArtifactVersionRecord))]
[JsonSerializable(typeof(BaseGraphSnapshotRecord))]
[JsonSerializable(typeof(BaseGraphContinuationRecord))]
[JsonSerializable(typeof(BaseGraphContinuationRequest))]
[JsonSerializable(typeof(BaseGraphContinuationResult))]
public partial class BaseGraphActivationJsonContext : JsonSerializerContext;

internal static class BaseGraphActivationSerializer
{
    internal static BaseGraphActivationJsonContext Context { get; } = new(
        BaseSerializerGeneratedContract.CreateOptions(JsonNamingPolicy.CamelCase, JsonIgnoreCondition.WhenWritingNull));
}
