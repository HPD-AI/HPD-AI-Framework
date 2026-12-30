using HPD.Base;
using HPD.Base.Sqlite;
using HPD.Base.Sqlite.AotSmoke;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;

string temporaryDirectory = Path.GetFullPath(Path.GetTempPath());
if (OperatingSystem.IsMacOS() && temporaryDirectory.StartsWith("/var/", StringComparison.Ordinal))
    temporaryDirectory = "/private" + temporaryDirectory;
var dataSource = Path.Combine(temporaryDirectory, "hpd-base-sqlite-aot-" + Guid.NewGuid().ToString("N") + ".db");
try
{
    BaseCollection<SmokeRecord> items = SmokeRecord.Collection;
    BaseCollection<SmokePrivateSubjectRecord> privateSubjects = SmokePrivateSubjectRecord.Collection;
    var lifecycleConsumer = new BaseSubjectLifecycleConsumerDefinition
    {
        Id = "hpd.base.sqlite.aot.subject.lifecycle", Version = 1,
        OwningModuleId = "hpd.base.sqlite.aot.consumer", Audience = BaseSubjectLifecycleConsumerAudience.Service,
        ContractId = "hpd.base.sqlite.aot.subject", ContractVersion = 1,
        ObservedStates = [BaseSubjectLifecycleState.Active, BaseSubjectLifecycleState.Inactive],
        DeliveryGrantId = "hpd.base.sqlite.aot.subject.lifecycle.read",
        Limits = new BaseSubjectLifecycleConsumerLimits
        {
            MaximumFactsPerPage = 64, MaximumResultBytes = 131_072,
            MaximumCheckpointLag = TimeSpan.FromDays(1), ReadTimeout = TimeSpan.FromSeconds(5),
        },
    };
    BaseCollection<JsonElement>[] authorityCollections =
    [
        AuthorityCollection("authority.revisions", BaseCollectionMutationMode.AppendOnlyWithAdministrativePurge),
        AuthorityCollection("authority.validations", BaseCollectionMutationMode.AppendOnly),
        AuthorityCollection("authority.audit", BaseCollectionMutationMode.AppendOnlyWithAdministrativePurge),
        AuthorityCollection("authority.intents", BaseCollectionMutationMode.AppendOnly),
        AuthorityCollection("authority.desired", BaseCollectionMutationMode.Mutable),
        AuthorityCollection("authority.outbox", BaseCollectionMutationMode.AppendOnly),
    ];
    var services = new ServiceCollection();
    services.AddLogging(static logging => logging.AddProvider(new StandardErrorLogger()));
    services.AddSingleton<TimeProvider>(TimeProvider.System);
    services.AddHPDBase(builder =>
    {
        builder.ConfigureSchema(options =>
        {
            options.ApplicationId = "hpd.base.sqlite.aot";
            options.PlanProtectionKey = Enumerable.Repeat((byte)0x61, 32).ToArray();
        });
        builder.ConfigureTokenProtection(options => options.ActiveKey = new BaseOpaqueTokenKey
        {
            Id = 1,
            Key = Enumerable.Repeat((byte)0x62, 32).ToArray(),
            IssueNotBefore = DateTimeOffset.UnixEpoch,
        });
        builder.UseStore(SqliteStore.Configure(options =>
        {
            options.StoreId = "smoke.sqlite";
            options.DataSource = dataSource;
            options.AdministrationEnabled = true;
        }));
        builder.AddCollection(items);
        builder.AddCollection(privateSubjects);
        builder.AddCollection(SmokeSubjectConsumerRecord.Collection);
        builder.AddCollection(SqliteAotModuleRecord.Collection);
        builder.AddExportedSubject(SmokeSubject.HPDBaseSubjectRegistration);
        builder.AddSubjectLifecycleConsumer(lifecycleConsumer);
        builder.AddRead(SmokeAcquireSubject.Definition);
        builder.AddRead(SmokeBinaryRead.Definition);
        builder.AddSubjectAcquisition(new BaseSubjectAcquisitionDefinition
        {
            Id = "hpd.base.sqlite.aot.subject.acquire.v1",
            Version = 1,
            ContractId = "hpd.base.sqlite.aot.subject",
            ContractVersion = 1,
            RegisteredReadId = "hpd.base.sqlite.aot.subject.acquire",
            RequiredGrantId = "hpd.base.sqlite.aot.subject.acquire",
            Audience = HPDBaseEndpointAudience.Application,
            MaximumResults = 1,
        });
        foreach (BaseCollection<JsonElement> collection in authorityCollections)
            builder.AddCollection(collection);
        builder.AddPolicyAuthority<SmokePolicyEvaluator>(new BasePolicyAuthorityDefinition
        {
            Id = "hpd.base.sqlite.aot.allow", Version = 1, OwningModuleId = "hpd.base.sqlite.aot",
            EvaluatorContractId = "hpd.base.sqlite.aot.policy", EvaluatorContractVersion = 1, CompositionOrder = 0,
        });
        foreach (string grantId in new[] { "hpd.base.sqlite.aot.subject.private", "hpd.base.sqlite.aot.subject.acquire", "hpd.base.sqlite.aot.subject.validate", "hpd.base.sqlite.aot.subject.rotate", "hpd.base.sqlite.aot.subject.lifecycle.read", "base.subjectLifecycle.feed.read", "base.subjectLifecycle.feed.checkpoint", "hpd.base.sqlite.aot.module.increment", "hpd.base.sqlite.aot.module.records.source", "hpd.base.sqlite.aot.subject.verify", "hpd.base.sqlite.aot.semantic.ensure-operation", "hpd.base.sqlite.aot.semantic.retire-operation", SemanticActivationSmoke.EnsureGrant, SemanticActivationSmoke.RetireGrant, SemanticActivationSmoke.MaintainGrant }.Concat(ActivationSmoke.GrantIds))
            builder.AddStaticGrantAuthority(GrantDefinition(grantId, "hpd.base.sqlite.aot"), Grant(grantId, "sqlite-aot-service"));
        builder.AddActivation(ActivationSmoke.Registration);
        builder.AddActivation(ActivationSmoke.MigrationTargetRegistration);
        builder.AddActivationMigration(ActivationSmoke.Migration);
        builder.AddModuleGenerationCell(ModuleMutationSmoke.Cell);
        builder.AddModuleGenerationCell(ModuleMutationSmoke.HostileCell);
        builder.AddModuleMutation(ModuleMutationSmoke.Definition, ModuleMutationSmoke.Identity);
        builder.AddModuleMutation(SubjectModuleMutationSmoke.Definition, SubjectModuleMutationSmoke.Identity);
        builder.AddModuleMutation(SemanticEnsureMutationSmoke.Definition, SemanticEnsureMutationSmoke.Identity);
        builder.AddModuleMutation(SemanticRetirementMutationSmoke.Definition, SemanticRetirementMutationSmoke.Identity);
        builder.AddSemanticActivation(SemanticActivationSmoke.Registration);
        builder.SetSemanticActivationRestoreSelection(new BaseSemanticActivationRestoreSelection
        {
            LogicalStoreId = "smoke.sqlite", EnabledRestoreMode = BaseActivationRestoreMode.InPlaceRecovery,
            SelectionGeneration = 1,
            Identity = BaseMutationRequestIdentity.Create("sqlite-aot", "semantic-restore-selection", "semantic-restore-selection-1",
                BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-semantic-restore-selection"u8))),
            Checksum = [],
        });
    });

    await using var provider = services.BuildServiceProvider();
    IBaseSchemaManager schemas = provider.GetRequiredService<IBaseSchemaManager>();
    BaseSchemaPlan plan = (await schemas.PlanAsync(new BaseSchemaPlanRequest { StoreId = "smoke.sqlite" })).Value!;
    Require((await schemas.ApplyAsync(new BaseSchemaApplyRequest { ProtectedArtifact = plan.ProtectedArtifact })).IsSuccess(), "Schema apply failed.");
    OperationResult<BaseApplicationReadiness> readiness = await provider.GetRequiredService<IHPDBaseApplication>().InitializeAsync();
    Require(readiness.IsSuccess(), "Application initialization failed: " + readiness.Error?.Code);

    var runtime = provider.GetRequiredService<IBaseRecordRuntime>();
    var principal = new PrincipalContext
    {
        AuthenticationState = PrincipalAuthenticationState.Service,
        SubjectKind = AccessSubjectKind.ServicePrincipal,
        SubjectId = "sqlite-aot-service",
        CurrentTenantId = "tenant-a",
    };
    var create = await runtime.CreateAsync("items", new RecordCreateRequest { Payload = Payload("hello") }, principal, Operation(BaseOperationKind.Create));
    Require(create.Status == OperationStatus.Created, "Create failed.");
    var journal = (ITransactionalMutationJournalStore)provider
        .GetRequiredService<IRecordStoreRegistry>()
        .GetStoreForCollection("items")!;
    var journalPage = await journal.ReadMutationJournalAsync(
        new BaseMutationJournalReadRequest { Limit = 10 });
    Require(
        journalPage.Entries.Count(static entry => entry.Kind == BaseMutationJournalEntryKind.RecordMutation) == 1
        && journalPage.Entries.Count(static entry => entry.Kind == BaseMutationJournalEntryKind.SubjectAuthorityPublication) == 1,
        "Shared record/control mutation journal append/read failed.");
    _ = JsonSerializer.Serialize(
        journalPage,
        HPD.Base.HPDBaseJsonSerializerContext.Default.BaseMutationJournalPage);

    var list = await runtime.ListAsync("items", new RecordQuery { Count = QueryCountMode.Exact }, principal, Operation(BaseOperationKind.List));
    Require(list.Status == OperationStatus.Ok && list.Value!.Count!.Total == 1, "List/count failed.");

    BaseSession session = provider.GetRequiredService<IBaseSessionFactory>().For(principal);
    BaseInstalledActivationHandle<ActivationSmokeInput, ActivationSmokeResult> semanticActivation =
        session.Activations.Get(ActivationSmoke.Registration.Identity);
    BaseInstalledActivationWorkerHandle<ActivationSmokeInput, ActivationSmokeResult> semanticWorker =
        session.Activations.GetWorker(ActivationSmoke.Registration.Identity);
    OperationResult<BaseActivationEnqueueResult> migrationEnqueue = await semanticActivation.EnqueueAsync(
        new ActivationSmokeInput { Value = "sqlite-native-aot-migration" },
        BaseMutationRequestIdentity.Create("sqlite-aot", "activation-enqueue", "activation-migration-source-1",
            BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-activation-migration-source"u8))));
    Require(migrationEnqueue.IsSuccess() && migrationEnqueue.Value is not null,
        "SQLite Native AOT migration source enqueue failed: " + migrationEnqueue.Error?.Code);
    BaseActivationEnqueueResult migrationCreated = migrationEnqueue.Value!;
    BaseResult<BaseActivationMigrationResult> activationMigration = await provider
        .GetRequiredService<IHPDBaseAdministration>()
        .MigrateActivationAsync(new BaseActivationAdministrationMigrationRequest
        {
            StoreId = "smoke.sqlite",
            Principal = new PrincipalContext
            {
                AuthenticationState = PrincipalAuthenticationState.Service,
                SubjectKind = AccessSubjectKind.ServicePrincipal,
                SubjectId = "sqlite-aot-service",
                CurrentTenantId = "tenant-a",
            },
            Scope = new BaseOwnedSubjectScopeEvidence { Kind = BaseSubjectScopeKind.Tenant, Value = "tenant-a" },
            MigrationId = ActivationSmoke.Migration.Definition.Id,
            MigrationVersion = ActivationSmoke.Migration.Definition.Version,
            ActivationId = migrationCreated.ActivationId,
            ExpectedGeneration = 1,
            Identity = BaseMutationRequestIdentity.Create("sqlite-aot", "activation-migrate", "activation-migrate-1",
                BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-activation-migrate"u8))),
        });
    Require(activationMigration is BaseSuccess<BaseActivationMigrationResult> migrationSuccess
            && migrationSuccess.Value.SourceActivationId == migrationCreated.ActivationId
            && migrationSuccess.Value.SourceGeneration == 2
            && migrationSuccess.Value.ReplacementGeneration == 1,
        "SQLite Native AOT generated activation migration failed: "
            + (activationMigration as BaseFailure<BaseActivationMigrationResult>)?.Error.Code);
    async ValueTask EnqueueSemanticParent(string value, string requestId)
    {
        OperationResult<BaseActivationEnqueueResult> enqueued = await semanticActivation.EnqueueAsync(
            new ActivationSmokeInput { Value = value },
            BaseMutationRequestIdentity.Create("sqlite-aot-semantic-parent", "enqueue", requestId,
                BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(requestId)))));
        Require(enqueued.IsSuccess(), "SQLite Native AOT semantic parent enqueue failed: " + enqueued.Error?.Code);
    }
    await EnqueueSemanticParent("ensure:logical-subject", "ensure-parent-1");
    await EnqueueSemanticParent("ensure:logical-subject", "ensure-parent-2");
    foreach (string phase in new[] { "first ensure parent", "second ensure parent", "semantic child" })
    {
        OperationResult<BaseActivationDispatchResult> dispatched = await semanticWorker.RunOneAsync();
        Require(dispatched.IsSuccess() && dispatched.Value is { Empty: false, State: BaseActivationState.Succeeded },
            $"SQLite Native AOT {phase} failed: {dispatched.Error?.Code}");
    }
    BaseMutationRequestIdentity moduleIdentity = BaseMutationRequestIdentity.Create(
        "aot", "module-increment", "module-request-1",
        BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-module-request"u8)));
    BaseInstalledModuleMutationHandle<ModuleMutationSmokeRequest, ModuleMutationSmokeResult> module =
        session.ModuleMutations.Get(ModuleMutationSmoke.Identity);
    Guid moduleGuid = Guid.Parse("0f9a4bc4-f95f-4d9e-840c-35d6d81bed52");
    Guid moduleCreateGuid = Guid.Parse("1f9a4bc4-f95f-4d9e-840c-35d6d81bed52");
    Guid moduleDeleteGuid = Guid.Parse("2f9a4bc4-f95f-4d9e-840c-35d6d81bed52");
    BaseCollectionSession<SqliteAotModuleRecord> moduleRecords = session.Collection(SqliteAotModuleRecord.Collection);
    _ = (await moduleRecords.CreateAsync(RecordId.Create(moduleGuid.ToString("D")),
        new SqliteAotModuleRecord { Name = "module", Status = "pending" })).RequireValue();
    _ = (await moduleRecords.CreateAsync(RecordId.Create(moduleDeleteGuid.ToString("D")),
        new SqliteAotModuleRecord { Name = "delete", Status = "pending" })).RequireValue();
    BaseBinary modulePayload = BaseBinary.From([1, 2, 3, 4]);
    BaseCanonicalJson moduleMetadata = BaseCanonicalJson.ParseAndValidate("{\"a\":1}"u8, new BaseCanonicalJsonLimits
    { MaximumCanonicalBytes = 256, MaximumDepth = 4, MaximumArrayItemsPerContainer = 8, MaximumObjectPropertiesPerContainer = 8, MaximumTotalNodes = 16, MaximumTotalStringUtf8Bytes = 64, MaximumTotalNameUtf8Bytes = 64 });
    BaseModuleMutationExecutionResult<ModuleMutationSmokeResult> moduleCommitted =
        (await module.ExecuteAsync(new ModuleMutationSmokeRequest { EventAt = DateTimeOffset.UnixEpoch, Id = moduleGuid, CreateId = moduleCreateGuid, DeleteId = moduleDeleteGuid, Payload = modulePayload, Metadata = moduleMetadata, Mode = AotModuleMode.Ready, EnableHostile = false, HostileId = " " }, moduleIdentity)).RequireValue();
    BaseModuleMutationExecutionResult<ModuleMutationSmokeResult> moduleDuplicate =
        (await module.ExecuteAsync(new ModuleMutationSmokeRequest { EventAt = DateTimeOffset.UnixEpoch, Id = moduleGuid, CreateId = moduleCreateGuid, DeleteId = moduleDeleteGuid, Payload = modulePayload, Metadata = moduleMetadata, Mode = AotModuleMode.Ready, EnableHostile = false, HostileId = " " }, moduleIdentity)).RequireValue();
    Require(moduleCommitted.Result.Generation.ToCanonicalString() == "1" && moduleCommitted.Result.Id == moduleGuid
        && moduleCommitted.Result.Mode == AotModuleMode.Ready && moduleCommitted.Result.Payload.Equals(modulePayload)
        && moduleCommitted.Disposition == BaseMutationRequestDisposition.Committed
        && moduleDuplicate.Result.Generation.ToCanonicalString() == "1" && moduleDuplicate.Disposition == BaseMutationRequestDisposition.Duplicate,
        "SQLite L50 generation commit or receipt replay failed.");
    SqliteAotModuleRecord moduleRecord = (await moduleRecords.GetAsync(RecordId.Create(moduleGuid.ToString("D")))).RequireValue().Value;
    Require(moduleRecord.Status is null && moduleRecord.ProcessedAt == DateTimeOffset.UnixEpoch,
        "SQLite L50 optional-field removal or L69 value lift did not persist.");
    Guid optionalModuleGuid = Guid.Parse("3f9a4bc4-f95f-4d9e-840c-35d6d81bed52");
    Guid optionalCreateGuid = Guid.Parse("4f9a4bc4-f95f-4d9e-840c-35d6d81bed52");
    Guid optionalDeleteGuid = Guid.Parse("5f9a4bc4-f95f-4d9e-840c-35d6d81bed52");
    _ = (await moduleRecords.CreateAsync(RecordId.Create(optionalModuleGuid.ToString("D")),
        new SqliteAotModuleRecord { Name = "module-present", Status = "pending" })).RequireValue();
    _ = (await moduleRecords.CreateAsync(RecordId.Create(optionalDeleteGuid.ToString("D")),
        new SqliteAotModuleRecord { Name = "delete-present", Status = "pending" })).RequireValue();
    BaseMutationRequestIdentity optionalModuleIdentity = BaseMutationRequestIdentity.Create(
        "aot", "module-increment", "module-request-present-1",
        BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-module-request-present"u8)));
    BaseModuleMutationExecutionResult<ModuleMutationSmokeResult> optionalModuleCommitted =
        (await module.ExecuteAsync(new ModuleMutationSmokeRequest
        {
            EventAt = DateTimeOffset.UnixEpoch, Id = optionalModuleGuid, CreateId = optionalCreateGuid, DeleteId = optionalDeleteGuid,
            Payload = modulePayload, Metadata = moduleMetadata, Mode = AotModuleMode.Ready,
            EnableHostile = false, HostileId = " ", OptionalAt = DateTimeOffset.UnixEpoch,
            OptionalTarget = BaseRecordId<SqliteAotModuleRecord>.Create(optionalModuleGuid.ToString("D")),
        }, optionalModuleIdentity)).RequireValue();
    Require(optionalModuleCommitted.Disposition == BaseMutationRequestDisposition.Committed,
        "SQLite L68 present optional-value execution failed.");
    if (string.Equals(Environment.GetEnvironmentVariable("HPD_BASE_L68_ONLY"), "1", StringComparison.Ordinal))
    {
        Require(!JsonSerializer.IsReflectionEnabledByDefault, "L68 Native AOT proof enabled JSON reflection fallback.");
        return;
    }
    BaseResult<BaseRecord<SqliteAotModuleRecord>> moduleCreatedRecord = await moduleRecords.GetAsync(RecordId.Create(moduleCreateGuid.ToString("D")));
    BaseResult<BaseRecord<SqliteAotModuleRecord>> moduleDeletedRecord = await moduleRecords.GetAsync(RecordId.Create(moduleDeleteGuid.ToString("D")));
    Require(moduleCreatedRecord.RequireValue().Value.Name == "created" && moduleDeletedRecord is not BaseSuccess<BaseRecord<SqliteAotModuleRecord>>,
        "SQLite typed record-ID create/delete did not persist.");
    BaseMutationRequestIdentity identity = BaseMutationRequestIdentity.Create(
        "aot", "create-item", "request-1",
        BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("aot-request"u8)));
    BaseBatchBuilder firstRequest = session.Atomic(identity);
    firstRequest.Create(items, RecordId.Create("receipt-item"), new SmokeRecord("receipt"));
    BaseBatchBuilder duplicateRequest = session.Atomic(identity);
    duplicateRequest.Create(items, RecordId.Create("receipt-item"), new SmokeRecord("receipt"));
    BaseResult<BaseBatchResult> committedResult = await firstRequest.CommitAsync();
    BaseResult<BaseBatchResult> duplicateResult = await duplicateRequest.CommitAsync();
    Require(committedResult is BaseSuccess<BaseBatchResult>,
        "Identified request failed: " + (committedResult as BaseFailure<BaseBatchResult>)?.Error.Code);
    Require(duplicateResult is BaseSuccess<BaseBatchResult>,
        "Duplicate request failed: " + (duplicateResult as BaseFailure<BaseBatchResult>)?.Error.Code);
    BaseSuccess<BaseBatchResult> committed = (BaseSuccess<BaseBatchResult>)committedResult;
    BaseSuccess<BaseBatchResult> duplicate = (BaseSuccess<BaseBatchResult>)duplicateResult;
    Require(committed.Value.RequestDisposition == BaseMutationRequestDisposition.Committed, "Identified request did not commit.");
    Require(duplicate.Value.RequestDisposition == BaseMutationRequestDisposition.Duplicate, "Identified request did not replay its receipt.");

    OperationResult<RecordEnvelope> createdSubject = await runtime.CreateAsync(
        privateSubjects.Id,
        new RecordCreateRequest
        {
            RequestedId = RecordId.Create("subject-1"),
            Payload = JsonObjectPayload(("active", "true"), ("tombstoned", "false"), ("tenant", "\"tenant-a\""), ("nonce", "\"AQIDBA==\"")),
        },
        principal,
        Operation(BaseOperationKind.Create, privateSubjects.Id));
    Require(createdSubject.IsSuccess(), "Exported subject creation failed: " + createdSubject.Error?.Code);

    BaseResult<SmokeBinaryRead.Row[]> binaryRead = await session.Reads.ToArrayAsync(
        SmokeBinaryRead.Handle, new SmokeBinaryRead { Nonce = BaseBinary.From([1, 2, 3, 4]) });
    Require(binaryRead.RequireValue().Single().Nonce.Equals(BaseBinary.From([1, 2, 3, 4])),
        "SQLite bounded binary registered read failed.");
    BaseResult<SmokeAcquireSubject.Row[]> acquiredSubject = await session.Reads.ToArrayAsync(
        SmokeAcquireSubject.Handle,
        new SmokeAcquireSubject { SubjectId = BaseRecordId<SmokePrivateSubjectRecord>.Create("subject-1") });
    BaseSubjectReference<SmokeSubject> subjectReference = acquiredSubject.RequireValue().Single().Reference;
    OperationResult<RecordEnvelope> acceptedReference = await runtime.CreateAsync(
        SmokeSubjectConsumerRecord.Collection.Id,
        new RecordCreateRequest
        {
            RequestedId = RecordId.Create("consumer-1"),
            Payload = new RecordPayload
            {
                Kind = RecordPayloadKind.Json,
                Json = JsonSerializer.SerializeToElement(
                    new SmokeSubjectConsumerRecord { Subject = subjectReference },
                    SmokeSubjectJsonContext.Default.SmokeSubjectConsumerRecord),
            },
        },
        principal,
        Operation(BaseOperationKind.Create, SmokeSubjectConsumerRecord.Collection.Id));
    Require(acceptedReference.IsSuccess(), "Validated subject reference mutation failed: " + acceptedReference.Error?.Code);

    BaseInstalledModuleMutationHandle<SubjectModuleMutationSmokeRequest, SubjectModuleMutationSmokeResult> subjectOperation =
        session.ModuleMutations.Get(SubjectModuleMutationSmoke.Identity);
    BaseModuleMutationExecutionResult<SubjectModuleMutationSmokeResult> subjectOperationResult =
        (await subjectOperation.ExecuteAsync(
            new SubjectModuleMutationSmokeRequest { Subject = subjectReference },
            BaseMutationRequestIdentity.Create("sqlite-aot", "subject-verify", "subject-verify-active",
                BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-subject-verify-active"u8))))).RequireValue();
    BaseMutationRequestIdentity activeSubjectIdentity = BaseMutationRequestIdentity.Create(
        "sqlite-aot", "subject-verify", "subject-verify-replay",
        BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-subject-verify-replay"u8)));
    BaseModuleMutationExecutionResult<SubjectModuleMutationSmokeResult> replayCommitted =
        (await subjectOperation.ExecuteAsync(new SubjectModuleMutationSmokeRequest { Subject = subjectReference }, activeSubjectIdentity)).RequireValue();
    BaseModuleMutationExecutionResult<SubjectModuleMutationSmokeResult> replayDuplicate =
        (await subjectOperation.ExecuteAsync(new SubjectModuleMutationSmokeRequest { Subject = subjectReference }, activeSubjectIdentity)).RequireValue();
    BaseModuleMutationExecutionResult<SubjectModuleMutationSmokeResult> replayResolved =
        (await subjectOperation.ResolveAsync(activeSubjectIdentity)).RequireValue();
    Require(subjectOperationResult.Result.Subject.Equals(subjectReference)
        && replayCommitted.Disposition == BaseMutationRequestDisposition.Committed
        && replayDuplicate.Disposition == BaseMutationRequestDisposition.Duplicate
        && replayResolved.Disposition == BaseMutationRequestDisposition.Duplicate,
        "SQLite subject-only L50 authority or receipt replay failed.");

    OperationResult<RecordEnvelope> deactivatedSubject = await runtime.PatchAsync(
        privateSubjects.Id,
        RecordId.Create("subject-1"),
        new RecordPatchRequest { Patch = FieldPatch("active", false), RemovedFieldIds = [] },
        principal,
        Operation(BaseOperationKind.Patch, privateSubjects.Id));
    Require(deactivatedSubject.IsSuccess(), "Subject deactivation failed: " + deactivatedSubject.Error?.Code);
    BaseResult<BaseModuleMutationExecutionResult<SubjectModuleMutationSmokeResult>> inactiveSubjectOperation =
        await subjectOperation.ExecuteAsync(
            new SubjectModuleMutationSmokeRequest { Subject = subjectReference },
            BaseMutationRequestIdentity.Create("sqlite-aot", "subject-verify", "subject-verify-inactive",
                BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("sqlite-aot-subject-verify-inactive"u8))));
    Require(inactiveSubjectOperation is not BaseSuccess<BaseModuleMutationExecutionResult<SubjectModuleMutationSmokeResult>>,
        "SQLite subject-only L50 accepted inactive authority.");
    BaseGeneratedSubjectLifecycleConsumerIdentity<SmokeSubject> lifecycleIdentity =
        BaseGeneratedSubjectLifecycleConsumers.Register<SmokeSubject>(lifecycleConsumer, SmokeSubject.HPDBaseSubjectRegistration);
    BaseInstalledSubjectLifecycleConsumer<SmokeSubject> lifecycle = session.SubjectLifecycle.Get(lifecycleIdentity);
    var lifecycleDeliveries = new List<BaseSubjectLifecycleDelivery<SmokeSubject>>();
    await foreach (BaseSubjectLifecycleDelivery<SmokeSubject> delivery in lifecycle.ReadAsync(CancellationToken.None))
        lifecycleDeliveries.Add(delivery);
    Require(lifecycleDeliveries.Select(static delivery => delivery.Fact.Fact.Kind).ToArray()
            is [BaseSubjectLifecycleFactKind.Created, BaseSubjectLifecycleFactKind.Transitioned]
        && lifecycleDeliveries[^1].Fact.Fact.Transitioned?.CurrentState == BaseSubjectLifecycleState.Inactive,
        "SQLite Native AOT lifecycle delivery did not preserve canonical state ordering.");
    BaseSubjectLifecycleDelivery<SmokeSubject> lifecycleThrough = lifecycleDeliveries[^1];
    BaseSubjectLifecycleCheckpointResult lifecycleAdvanced =
        (await lifecycle.AdvanceAsync(lifecycleThrough.Checkpoint, lifecycleThrough.AdvanceIdentity)).RequireValue();
    Require(lifecycleAdvanced.CheckpointGeneration == 1 && !lifecycleAdvanced.Duplicate,
        "SQLite Native AOT lifecycle checkpoint did not advance exactly once.");
    OperationResult<RecordEnvelope> rejectedReference = await runtime.CreateAsync(
        SmokeSubjectConsumerRecord.Collection.Id,
        new RecordCreateRequest
        {
            RequestedId = RecordId.Create("consumer-2"),
            Payload = new RecordPayload
            {
                Kind = RecordPayloadKind.Json,
                Json = JsonSerializer.SerializeToElement(
                    new SmokeSubjectConsumerRecord { Subject = subjectReference },
                    SmokeSubjectJsonContext.Default.SmokeSubjectConsumerRecord),
            },
        },
        principal,
        Operation(BaseOperationKind.Create, SmokeSubjectConsumerRecord.Collection.Id));
    Require(
        rejectedReference.Error?.Code == BaseSubjectErrorCodes.ReferenceInvalid,
        "Inactive subject reference was not rejected through the production SQLite transaction path.");

    IHPDBaseAdministration subjectAdministration = provider.GetRequiredService<IHPDBaseAdministration>();
    BaseResult<BaseSubjectEpochRotationResult> deniedRotation = await subjectAdministration
        .RotateSubjectEpochAsync(
            "smoke.sqlite",
            principal with { SubjectId = "sqlite-aot-no-rotate" },
            new BaseSubjectEpochRotationRequest
            {
                ContractId = "hpd.base.sqlite.aot.subject",
                ContractVersion = 1,
                ExpectedStateGeneration = 1,
                DestructiveIntent = "rotate-subject-authority-epoch",
            });
    Require(
        deniedRotation is BaseFailure<BaseSubjectEpochRotationResult> denied
        && denied.Status == OperationStatus.PolicyDenied
        && denied.Error.Code == BaseAdministrationErrorCodes.Unauthorized,
        "Subject rotation without the exact administration grant was not denied.");

    BaseResult<BaseSubjectEpochRotationResult> rotation = await subjectAdministration
        .RotateSubjectEpochAsync(
            "smoke.sqlite",
            principal,
            new BaseSubjectEpochRotationRequest
            {
                ContractId = "hpd.base.sqlite.aot.subject",
                ContractVersion = 1,
                ExpectedStateGeneration = 1,
                DestructiveIntent = "rotate-subject-authority-epoch",
            });
    BaseSubjectEpochRotationResult rotated = rotation.RequireValue();
    Require(
        rotated.PreviousStateGeneration == 1
        && rotated.PublishedStateGeneration == 2
        && rotated.RewrittenReferences == 1,
        "Exported subject authority rotation did not publish and rewrite through the exact administration grant.");

    OperationResult<RecordEnvelope> desired = await runtime.CreateAsync(
        "authority.desired",
        new RecordCreateRequest { RequestedId = RecordId.Create("desired"), Payload = JsonPayload("generation", "1") },
        principal,
        Operation(BaseOperationKind.Create, "authority.desired"));
    Require(desired.Status == OperationStatus.Created, "Authority desired-state seed failed.");
    BaseMutationRequestIdentity authorityIdentity = BaseMutationRequestIdentity.Create(
        "aot", "authority-accept", "authority-request-1",
        BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData("authority-request"u8)));
    BaseRecordBatchRequest authorityRequest = AuthorityRequest(authorityIdentity, desired.Value!.Metadata.Revision!.Value);
    OperationResult<BaseRecordBatchResult> authorityCommit = await runtime.BatchAsync(
        authorityRequest,
        principal,
        Operation(BaseOperationKind.Batch, "authority.revisions"));
    OperationResult<BaseRecordBatchResult> authorityDuplicate = await runtime.BatchAsync(
        authorityRequest,
        principal,
        Operation(BaseOperationKind.Batch, "authority.revisions"));
    Require(
        authorityCommit.Value?.RequestDisposition == BaseMutationRequestDisposition.Committed
        && authorityCommit.Value.Items.Length == 6,
        "Complete authority graph did not commit atomically.");
    Require(
        authorityDuplicate.Value?.RequestDisposition == BaseMutationRequestDisposition.Duplicate,
        "Complete authority graph receipt did not replay.");

    var cursorQuery = new RecordQuery
    {
        Sort = [new QuerySort("item.title", QuerySortDirection.Asc)],
        Page = new QueryPage { Mode = QueryPaginationMode.Cursor, Limit = 1 },
    };
    OperationResult<RecordPage> cursorPage = await runtime.ListAsync("items", cursorQuery, principal, Operation(BaseOperationKind.List));
    Require(cursorPage.Value?.Page.NextCursor is not null, "SQLite cursor continuation was not produced.");

    IHPDBaseApplication application = provider.GetRequiredService<IHPDBaseApplication>();
    var artifact = new MemoryStream();
    BaseBackupManifest manifest = (await application.Administration.CreateBackupAsync(
        artifact,
        new BaseBackupRequest { StoreId = "smoke.sqlite", Principal = principal })).RequireValue();
    Require(manifest.NativeSqliteVersion == "3.53.4", "Unexpected native SQLite dependency graph.");
    await EnqueueSemanticParent("retire:logical-subject", "retire-parent-1");
    OperationResult<BaseActivationDispatchResult> retiredSemantic = await semanticWorker.RunOneAsync();
    Require(retiredSemantic.IsSuccess() && retiredSemantic.Value is { Empty: false, State: BaseActivationState.Succeeded },
        "SQLite Native AOT semantic retirement failed: " + retiredSemantic.Error?.Code);
    artifact.Position = 0;
    Require((await application.Administration.ValidateBackupAsync(
        artifact,
        new BaseBackupValidationRequest
        {
            StoreId = "smoke.sqlite",
            Principal = principal,
            ExpectedArtifactStoreIdentityDigest = manifest.StoreIdentityDigest,
        })) is BaseSuccess<BaseBackupManifest>, "Backup validation failed.");
    artifact.Position = 0;
    BaseRestoreResult restored = (await application.Administration.RestoreAsync(
        artifact,
        new BaseRestoreRequest
        {
            StoreId = "smoke.sqlite",
            Principal = principal,
            ExpectedCurrentStoreIdentityDigest = manifest.StoreIdentityDigest,
            ExpectedArtifactStoreIdentityDigest = manifest.StoreIdentityDigest,
            IdentityMode = BaseRestoreIdentityMode.RequireCurrentStoreIdentity,
            RecoveryImageRetention = BaseRecoveryImageRetention.DeleteAfterSuccessfulRestore,
            ConfirmDestructiveReplacement = true,
                ScheduleRestoreDomain = BaseScheduleRestoreDomain.InPlaceRecovery,
        })).RequireValue();
    Require(restored.RestoreEpoch == manifest.RestoreEpoch + 1, "Restore epoch did not advance.");
    BaseBatchBuilder postRestoreRetry = session.Atomic(identity);
    postRestoreRetry.Create(items, RecordId.Create("receipt-item"), new SmokeRecord("receipt"));
    BaseResult<BaseBatchResult> restoredReceipt = await postRestoreRetry.CommitAsync();
    Require(
        restoredReceipt is BaseSuccess<BaseBatchResult> restoredDuplicate
        && restoredDuplicate.Value.RequestDisposition == BaseMutationRequestDisposition.Duplicate,
        "Restore did not preserve the durable atomic receipt.");
    await EnqueueSemanticParent("ensure:logical-subject", "ensure-after-restore");
    OperationResult<BaseActivationDispatchResult> postRestoreEnsure = await semanticWorker.RunOneAsync();
    OperationResult<BaseActivationDispatchResult> noRematerializedChild = await semanticWorker.RunOneAsync();
    Require(postRestoreEnsure.IsSuccess() && postRestoreEnsure.Value is { Empty: false, State: BaseActivationState.Succeeded }
        && noRematerializedChild.IsSuccess() && noRematerializedChild.Value is { Empty: true },
        $"SQLite restore rematerialized a retired semantic activation: parent={postRestoreEnsure.Status}/{postRestoreEnsure.Value?.State}/{postRestoreEnsure.Value?.Empty}, next={noRematerializedChild.Status}/{noRematerializedChild.Value?.State}/{noRematerializedChild.Value?.Empty}.");

    var relational = provider.GetRequiredService<IRelationalMetadataProvider>();
    var descriptor = await relational.GetStoreAsync(Operation(BaseOperationKind.List), VisibilityLevel.Admin);
    Require(descriptor.Status == OperationStatus.Ok && descriptor.Value is not null, "Relational descriptor failed.");
    _ = JsonSerializer.Serialize(descriptor.Value, HPDBaseSqliteJsonSerializerContext.Default.RelationalStoreDescriptor);
    _ = JsonSerializer.Serialize(
        new HPD.Base.Sqlite.HPDBaseSqliteOptions
        {
            StoreId = "serialized",
            Collections = [new CollectionDefinition
            {
                Id = "items", Name = "items", Kind = BaseCollectionKinds.Document,
                SchemaMode = SchemaMode.Loose, UnknownFields = UnknownFieldPolicy.Preserve
            }]
        },
        HPDBaseSqliteJsonSerializerContext.Default.HPDBaseSqliteOptions);

    var delete = await runtime.DeleteAsync("items", create.Value!.Id, new RecordDeleteRequest { ExpectedRevision = create.Value.Metadata.Revision, ReturnPrevious = true }, principal, Operation(BaseOperationKind.Delete));
    Require(delete.Status == OperationStatus.Deleted && delete.Value!.Previous is not null, "Delete failed.");
    Require(!JsonSerializer.IsReflectionEnabledByDefault, "JSON reflection fallback must be disabled.");
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    foreach (var candidate in new[] { dataSource, dataSource + "-wal", dataSource + "-shm" })
    {
        if (File.Exists(candidate)) File.Delete(candidate);
    }
}

static OperationContext Operation(BaseOperationKind kind, string collectionId = "items") => new() { Operation = kind, CollectionId = collectionId, Now = DateTimeOffset.UtcNow };
static BaseGrantAuthorityDefinition GrantDefinition(string id, string owner) => new()
{
    Id = id, Version = 1, OwningModuleId = owner,
    SourceContractId = owner + ".static-grant", SourceContractVersion = 1,
};
static AccessGrant Grant(string id, string subjectId) => new()
{
    Id = id, ApplicationId = "hpd.base.sqlite.aot", ModuleId = id is "hpd.base.sqlite.aot.module.increment" or "hpd.base.sqlite.aot.module.records.source" ? "hpd.base.sqlite.aot.module" : id.Contains("subjectLifecycle", StringComparison.Ordinal) || id.Contains("subject.lifecycle", StringComparison.Ordinal) ? "hpd.base.sqlite.aot.consumer" : "hpd.base.sqlite.aot",
    Audience = id == "hpd.base.sqlite.aot.activation.migrate"
        ? HPDBaseEndpointAudience.ControlPlane
        : HPDBaseEndpointAudience.Application,
    Subject = new AccessSubject { Kind = AccessSubjectKind.ServicePrincipal, Id = subjectId, TenantId = "tenant-a" },
    Action = id == "hpd.base.sqlite.aot.module.records.source" ? "hpd.base.sqlite.aot.module.records"
        : id is SemanticActivationSmoke.EnsureGrant or SemanticActivationSmoke.RetireGrant or SemanticActivationSmoke.MaintainGrant
        ? SemanticActivationSmoke.DefinitionId
        : id.StartsWith("hpd.base.sqlite.aot.activation.", StringComparison.Ordinal)
        ? "hpd.base.sqlite.aot.activation"
        : id == "hpd.base.sqlite.aot.subject.lifecycle.read" ? "hpd.base.sqlite.aot.subject.lifecycle" : id,
    Scope = id == "hpd.base.sqlite.aot.module.records.source"
        ? new ResourceScope { Kind = ResourceScopeKind.Collection, CollectionId = "hpd.base.sqlite.aot.module.records", TenantId = "tenant-a" }
        : id.Contains("subjectLifecycle", StringComparison.Ordinal) || id.Contains("subject.lifecycle", StringComparison.Ordinal)
        ? new ResourceScope { Kind = ResourceScopeKind.SubjectContract, SubjectContractId = "hpd.base.sqlite.aot.subject", SubjectContractVersion = 1, TenantId = "tenant-a" }
        : new ResourceScope { Kind = ResourceScopeKind.Runtime, TenantId = "tenant-a" },
};

static BaseCollection<JsonElement> AuthorityCollection(string id, BaseCollectionMutationMode mode) =>
    BaseCollection<JsonElement>.Create(
        new CollectionDefinition
        {
            Id = id,
            Name = id,
            Kind = BaseCollectionKinds.Document,
            SchemaMode = SchemaMode.Loose,
            UnknownFields = UnknownFieldPolicy.Preserve,
            MutationMode = mode,
        },
        HPDBaseJsonSerializerContext.Default.JsonElement,
        static _ => { });

static BaseRecordBatchRequest AuthorityRequest(
    BaseMutationRequestIdentity identity,
    RevisionToken desiredRevision) => new()
    {
        Mode = BaseRecordBatchExecutionMode.Atomic,
        RequestIdentity = identity,
        Operations =
        [
            AuthorityCreate("revision", "authority.revisions", "revision-1", JsonPayload("kind", "\"accepted\"")),
            AuthorityCreate("validation", "authority.validations", "validation-1", JsonPayload("valid", "true")),
            AuthorityCreate("audit", "authority.audit", "audit-1", JsonPayload("action", "\"accepted\"")),
            AuthorityCreate("intent", "authority.intents", "intent-1", JsonPayload("state", "\"pending\"")),
            new BaseRecordBatchItem
            {
                ItemId = "desired",
                CollectionId = "authority.desired",
                Kind = BaseRecordMutationKind.Replace,
                RecordId = RecordId.Create("desired"),
                Replace = new RecordReplaceRequest
                {
                    ExpectedRevision = desiredRevision,
                    Payload = JsonPayload("generation", "2"),
                },
            },
            AuthorityCreate("outbox", "authority.outbox", "outbox-1", JsonPayload("delivery", "\"pending\"")),
        ],
    };

static BaseRecordBatchItem AuthorityCreate(
    string itemId,
    string collectionId,
    string recordId,
    RecordPayload payload) => new()
    {
        ItemId = itemId,
        CollectionId = collectionId,
        Kind = BaseRecordMutationKind.Create,
        Create = new RecordCreateRequest { RequestedId = RecordId.Create(recordId), Payload = payload },
    };

static RecordPayload JsonPayload(string name, string jsonValue)
{
    using JsonDocument document = JsonDocument.Parse($$"""{"{{name}}":{{jsonValue}}}""");
    return new RecordPayload { Kind = RecordPayloadKind.Json, Json = document.RootElement.Clone() };
}

static RecordPayload JsonObjectPayload(params (string Name, string JsonValue)[] fields)
{
    string body = string.Join(',', fields.Select(static field => $"\"{field.Name}\":{field.JsonValue}"));
    using JsonDocument document = JsonDocument.Parse("{" + body + "}");
    return new RecordPayload { Kind = RecordPayloadKind.Json, Json = document.RootElement.Clone() };
}

static RecordPayload FieldPatch(string name, bool value)
{
    using JsonDocument document = JsonDocument.Parse(value ? "true" : "false");
    return new RecordPayload
    {
        Kind = RecordPayloadKind.FieldMap,
        Fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [name] = document.RootElement.Clone(),
        },
    };
}

static RecordPayload Payload(string title)
{
    using var document = JsonDocument.Parse($$"""{"title":"{{title}}"}""");
    return new RecordPayload { Kind = RecordPayloadKind.Json, Json = document.RootElement.Clone() };
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

internal sealed class SmokePolicyEvaluator : IPolicyEvaluator
{
    public SmokePolicyEvaluator() { }

    public ValueTask<PolicyDecision> EvaluateAsync(PolicyEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool mayRotate = !string.Equals(request.Principal.SubjectId, "sqlite-aot-no-rotate", StringComparison.Ordinal);
        if (!mayRotate)
            return ValueTask.FromResult(new PolicyDecision { Effect = PolicyEffect.Deny, Outcome = PolicyOutcome.Denied });
        return ValueTask.FromResult(new PolicyDecision
        {
            Effect = PolicyEffect.Allow,
            Outcome = PolicyOutcome.Allowed,
            Audit = new PolicyAuditInfo
            {
                MatchedGrantIds = mayRotate
                    ?
                    [
                        "hpd.base.sqlite.aot.subject.private",
                        "hpd.base.sqlite.aot.subject.acquire",
                        "hpd.base.sqlite.aot.subject.validate",
                        "hpd.base.sqlite.aot.subject.rotate",
                    ]
                    :
                    [
                        "hpd.base.sqlite.aot.subject.private",
                        "hpd.base.sqlite.aot.subject.acquire",
                        "hpd.base.sqlite.aot.subject.validate",
                    ],
            },
        });
    }
}

[BaseCollection("items", typeof(SmokeJsonContext))]
internal sealed partial record SmokeRecord
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    internal SmokeRecord(string title) => Title = title;

    [BaseField("item.title")]
    public required string Title { get; init; }
}

[BaseCollection("subject.private", typeof(SmokeSubjectJsonContext),
    SystemOwnerModuleId = "hpd.base.sqlite.aot.subjects")]
internal sealed partial record SmokePrivateSubjectRecord
{
    [BaseField("subject.active")]
    public required bool Active { get; init; }

    [BaseField("subject.tombstoned")]
    public required bool Tombstoned { get; init; }

    [BaseField("subject.tenant")]
    public required string Tenant { get; init; }

    [BaseField("subject.nonce", MinimumBytes = 4, MaximumBytes = 4)]
    public required BaseBinary Nonce { get; init; }
}

[BaseRead("hpd.base.sqlite.aot.binary", typeof(SmokeSubjectJsonContext),
    SourceAuthority = BaseRegisteredReadSourceAuthority.System,
    Disclosure = BaseRegisteredReadDisclosure.ConfidentialProjection,
    RequiredGrantId = "hpd.base.sqlite.aot.subject.acquire",
    ConfidentialOutputFieldIds = ["hpd.base.sqlite.aot.binary.nonce"],
    SystemSourceIds = ["subject.private"])]
internal sealed partial record SmokeBinaryRead
{
    [BaseReadParameter("hpd.base.sqlite.aot.binary.nonce", MinimumBytes = 4, MaximumBytes = 4)]
    public required BaseBinary Nonce { get; init; }

    public sealed partial record Row
    {
        [BaseReadField("hpd.base.sqlite.aot.binary.nonce", MinimumBytes = 4, MaximumBytes = 4)]
        public required BaseBinary Nonce { get; init; }
    }

    public static void Configure(BaseReadDefinitionBuilder<SmokeBinaryRead, Row> read) => read
        .From(SmokePrivateSubjectRecord.Collection, "subjects", out BaseReadSource<SmokePrivateSubjectRecord> subject)
        .Where(subject.Field(SmokePrivateSubjectRecord.Fields.Nonce).Equal(read.Parameter(Parameters.Nonce)))
        .Project(Row.Fields.Nonce, subject.Field(SmokePrivateSubjectRecord.Fields.Nonce));
}

[BaseExportedSubject("hpd.base.sqlite.aot.subject",
    OwningModuleId = "hpd.base.sqlite.aot.subjects",
    PrivateRecordType = typeof(SmokePrivateSubjectRecord),
    AcquisitionGrantId = "hpd.base.sqlite.aot.subject.acquire",
    ValidationGrantId = "hpd.base.sqlite.aot.subject.validate",
    AdministrationGrantId = "hpd.base.sqlite.aot.subject.rotate",
    ValidationPlanId = "hpd.base.sqlite.aot.subject.validate.v1",
    Scope = BaseSubjectScopeKind.Tenant,
    ActiveFieldId = "subject.active",
    TombstoneFieldId = "subject.tombstoned",
    ScopeFieldId = "subject.tenant")]
internal sealed partial class SmokeSubject;

[BaseCollection("subject.consumers", typeof(SmokeSubjectJsonContext))]
internal sealed partial record SmokeSubjectConsumerRecord
{
    [BaseField("consumer.subject")]
    [BaseSubjectReference(typeof(SmokeSubject), Requirement = BaseSubjectReferenceRequirement.Active)]
    public required BaseSubjectReference<SmokeSubject> Subject { get; init; }
}

[BaseRead("hpd.base.sqlite.aot.subject.acquire", typeof(SmokeSubjectJsonContext),
    SourceAuthority = BaseRegisteredReadSourceAuthority.System,
    Disclosure = BaseRegisteredReadDisclosure.ConfidentialProjection,
    RequiredGrantId = "hpd.base.sqlite.aot.subject.acquire",
    SystemSourceIds = ["subject.private"])]
internal sealed partial record SmokeAcquireSubject
{
    [BaseReadParameter("hpd.base.sqlite.aot.subject.acquire.id")]
    public required BaseRecordId<SmokePrivateSubjectRecord> SubjectId { get; init; }

    public sealed partial record Row
    {
        [BaseReadField("hpd.base.sqlite.aot.subject.acquire.reference")]
        public required BaseSubjectReference<SmokeSubject> Reference { get; init; }
    }

    public static void Configure(BaseReadDefinitionBuilder<SmokeAcquireSubject, Row> read)
    {
        read.From(SmokePrivateSubjectRecord.Collection, "subjects", out BaseReadSource<SmokePrivateSubjectRecord> subject)
            .Where(subject.RecordId.Equal(read.Parameter(Parameters.SubjectId)))
            .ProjectSubjectReference(Row.Fields.Reference, subject, SmokeSubject.HPDBaseSubjectRegistration);
    }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokePrivateSubjectRecord))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokeSubjectConsumerRecord))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokeAcquireSubject))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokeAcquireSubject.Row), TypeInfoPropertyName = "SmokeAcquireSubjectRow")]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokeBinaryRead))]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokeBinaryRead.Row), TypeInfoPropertyName = "SmokeBinaryReadRow")]
internal sealed partial class SmokeSubjectJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(SmokeRecord))]
internal sealed partial class SmokeJsonContext : System.Text.Json.Serialization.JsonSerializerContext;

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(ActivationSmokeInput))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ActivationSmokeResult))]
[System.Text.Json.Serialization.JsonSerializable(typeof(ActivationMigrationTargetInput))]
internal sealed partial class SemanticSmokeJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
