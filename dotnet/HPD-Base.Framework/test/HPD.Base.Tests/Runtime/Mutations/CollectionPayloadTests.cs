using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Base.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Base.Tests.Runtime.Mutations;

/// <summary>
/// A collection that declares a larger payload may be written up to it; no other collection is widened by that; and what
/// could be written can be read, changed and removed again.
/// </summary>
public sealed class CollectionPayloadTests
{
    private const int Mebibyte = 1_048_576;
    private const string StoreId = "payloads";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordAsLargeAsItsCollectionDeclaresCanBeReplacedPatchedAndDeleted(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        int size = 16 * Mebibyte - 8_192;
        BaseCollectionSession<PayloadLargeRecord> records = host.Session.Collection(PayloadLargeRecord.Collection);
        string[] ids = ["a", "b", "c"];
        foreach (string id in ids)
            (await records.CreateAsync(RecordId.Create(id), Large("one", 'a', size))).RequireValue();

        (await records.ReplaceAsync(RecordId.Create("a"), Large("two", 'b', size))).RequireValue();
        Committed(await host.BatchAsync(Patch(PayloadLargeRecord.Collection.Id, "a", ("body", new string('c', size)))));
        Committed(await host.BatchAsync(Patch(PayloadLargeRecord.Collection.Id, "b", ("title", "renamed"))));
        PayloadLargeRecord changed = (await records.GetAsync(RecordId.Create("a"))).RequireValue().Value;
        Assert.Equal("two", changed.Title);
        Assert.True(changed.Body == new string('c', size));

        Committed(await host.BatchAsync(ids.Select(id => Delete(PayloadLargeRecord.Collection.Id, id)).ToArray()));
        Assert.Equal(OperationStatus.NotFound, Status(await records.GetAsync(RecordId.Create("b"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoreRecordsThanOneBatchCanWorkOnAreRefusedClearly_AndCanBeDeletedInTurn(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        BaseCollectionSession<PayloadLargeRecord> records = host.Session.Collection(PayloadLargeRecord.Collection);
        string[] ids = [.. Enumerable.Range(0, 5).Select(static index => "r" + index)];
        foreach (string id in ids)
            (await records.CreateAsync(RecordId.Create(id), Large(id, 'a', 15 * Mebibyte))).RequireValue();

        OperationResult<BaseRecordBatchResult> refused =
            await host.BatchAsync(ids.Select(id => Delete(PayloadLargeRecord.Collection.Id, id)).ToArray());

        Refused(refused);
        Assert.Equal(ErrorCategory.Validation, (refused.Error ?? refused.Value?.Error)?.Category);
        foreach (string id in ids)
            (await records.DeleteAsync(RecordId.Create(id))).RequireValue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheCollectionThatDeclaresItIsWidened(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        string plain = PayloadPlainRecord.Collection.Id, large = PayloadLargeRecord.Collection.Id;

        Refused(await host.BatchAsync(Create(plain, "over", ("text", new string('a', Mebibyte)))));
        BaseResult<BaseRecord<PayloadPlainRecord>> alone = await host.Session.Collection(PayloadPlainRecord.Collection)
            .CreateAsync(RecordId.Create("over"), new PayloadPlainRecord { Text = new string('a', Mebibyte) });
        Assert.Equal(BaseMutationErrorCodes.BatchPayloadLimitExceeded, Assert.IsType<BaseFailure<BaseRecord<PayloadPlainRecord>>>(alone).Error.Code);
        // Together they are over the ordinary limit, though each is under it.
        Refused(await host.BatchAsync(
            Create(large, "l", ("title", "x"), ("body", "x")),
            Create(plain, "p1", ("text", new string('a', 600_000))),
            Create(plain, "p2", ("text", new string('a', 600_000)))));
        Refused(await host.BatchAsync(Create(large, "l", ("title", "x"), ("body", new string('a', 16 * Mebibyte)))));

        Committed(await host.BatchAsync(
            Create(large, "l", ("title", "x"), ("body", new string('a', 8 * Mebibyte))),
            Create(plain, "p1", ("text", new string('a', 900_000)))));
    }

    [Fact]
    public void ASubjectsLargestRecordFollowsTheNarrowerOfItsContractsLimits()
    {
        BaseSubjectValidationLimits limits = BaseSubjectValidationLimits.Default;
        Assert.Equal(100_000, BaseMutationRecordCapacity.RecordBytes(limits with { MaximumSelectedBytes = 200_000 }));
        Assert.Equal(65_536, BaseMutationRecordCapacity.RecordBytes(limits with { MaximumTransientBytes = 1_048_576 }));
        Assert.Equal(4 * Mebibyte, BaseMutationRecordCapacity.RecordBytes(
            limits with { MaximumSelectedBytes = 8 * Mebibyte, MaximumTransientBytes = 64 * Mebibyte }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectionsCarryTogetherNoMoreThanTheLargerOfTheirLimits(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        BaseRecordBatchItem[] Three(int plain, int medium) =>
        [
            Create(PayloadLargeRecord.Collection.Id, "l", ("title", "x"), ("body", new string('a', 8 * Mebibyte))),
            Create(PayloadPlainRecord.Collection.Id, "p", ("text", new string('a', plain))),
            Create(PayloadMediumRecord.Collection.Id, "m", ("name", "m"), ("text", new string('a', medium))),
        ];

        // Each is within its own limit, and the two smaller ones together are over two mebibytes.
        Refused(await host.BatchAsync(Three(900_000, 1_800_000)));
        Committed(await host.BatchAsync(Three(200_000, 1_800_000)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordWithARelationCanBePatched(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        string links = PayloadLink.Collection.Id, plain = PayloadPlainRecord.Collection.Id;
        Committed(await host.BatchAsync(Create(plain, "t", ("text", "x")), Create(plain, "other", ("text", "x"))));
        Committed(await host.BatchAsync(Create(links, "l", ("note", "a"), ("target", "t"))));

        Committed(await host.BatchAsync(Patch(links, "l", ("note", "b"))));
        Assert.Equal("base.relation.targetUnavailable", Code(await host.BatchAsync(Patch(links, "l", ("target", "missing")))));
        // The relation that was left alone still keeps its target.
        Assert.Equal("base.relation.deleteRestricted", Code(await host.BatchAsync(Delete(plain, "t"))));
        Committed(await host.BatchAsync(Patch(links, "l", ("target", "other"))));
        Committed(await host.BatchAsync(Delete(plain, "t")));

        PayloadLink link = (await host.Session.Collection(PayloadLink.Collection).GetAsync(RecordId.Create("l"))).RequireValue().Value;
        Assert.Equal(("b", "other"), (link.Note, link.Target.ToString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASelectionObeysTheCollectionsLimit_AndRefusesMoreThanItsProfileClearly(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        BaseCollectionSession<PayloadLargeRecord> large = host.Session.Collection(PayloadLargeRecord.Collection);
        BaseCollectionSession<PayloadMediumRecord> medium = host.Session.Collection(PayloadMediumRecord.Collection);
        foreach (int size in new[] { 3, 9 })
            (await large.CreateAsync(RecordId.Create("r" + size), Large("t" + size, 'a', size * Mebibyte))).RequireValue();
        Committed(await host.BatchAsync(Create(PayloadMediumRecord.Collection.Id, "m", ("name", "m"), ("text", new string('a', 1_500_000)))));

        async Task<BaseError?> RenameAsync(string title) => Failure(await large.Query()
            .Where(PayloadLargeRecord.Fields.Title.Equal(title)).OrderBy(PayloadLargeRecord.Fields.Title).ThenByRecordId().Take(5)
            .PatchSelectedAsync(large.GetMergePatchSelectionProfile(Host.LargeProfile),
                new RecordPatchRequest { Patch = Payload(("title", "new")), RemovedFieldIds = [] }, BasePreviousStateRequirement.None));
        BaseError? grown = Failure(await medium.Query()
            .Where(PayloadMediumRecord.Fields.Name.Equal("m")).OrderBy(PayloadMediumRecord.Fields.Name).ThenByRecordId().Take(5)
            .PatchSelectedAsync(medium.GetMergePatchSelectionProfile(Host.MediumProfile),
                new RecordPatchRequest { Patch = Payload(("more", new string('b', 700_000))), RemovedFieldIds = [] }, BasePreviousStateRequirement.None));

        Assert.Null(await RenameAsync("t3"));
        BaseError? over = await RenameAsync("t9");
        Assert.Equal((BaseSelectionErrorCodes.LimitExceeded, ErrorCategory.Validation), (over?.Code, over?.Category));
        Assert.Equal((BaseMutationErrorCodes.BatchPayloadLimitExceeded, ErrorCategory.Validation), (grown?.Code, grown?.Category));
        Committed(await host.BatchAsync(Patch(PayloadLargeRecord.Collection.Id, "r9", ("title", "new"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASelectionDeletesNoMoreThanItsRelationChecksAllow(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        BaseCollectionSession<PayloadLargeRecord> large = host.Session.Collection(PayloadLargeRecord.Collection);
        foreach (int index in Enumerable.Range(0, 5))
            (await large.CreateAsync(RecordId.Create("r" + index), Large(index < 3 ? "three" : "two", 'a', 1))).RequireValue();

        // Records of the collection that the relation is on do not count.
        Committed(await host.BatchAsync([.. Enumerable.Range(0, 10).Select(index => Create(PayloadLink.Collection.Id, "l" + index, ("note", "n")))]));

        async Task<BaseError?> DeleteAsync(string title) => Failure(await large.Query()
            .Where(PayloadLargeRecord.Fields.Title.Equal(title)).OrderBy(PayloadLargeRecord.Fields.Title).ThenByRecordId().Take(5)
            .DeleteSelectedAsync(large.GetDeleteSelectionProfile(Host.DeleteLargeProfile), BasePreviousStateRequirement.None));

        Assert.Equal(BaseSelectionErrorCodes.LimitExceeded, (await DeleteAsync("three"))?.Code);
        Assert.Null(await DeleteAsync("two"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureKeepsARecordAsLargeAsItsCollectionDeclares(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        PayloadLargeRecord value = Large("one", 'a', 16 * Mebibyte - 8_192);
        BaseCollectionSession<PayloadLargeRecord> records = host.Session.Collection(PayloadLargeRecord.Collection);

        Assert.Equal(BaseEnsureOutcome.Created, (await records.EnsureAsync(RecordId.Create("a"), value)).RequireValue().Outcome);
        BaseEnsureResult<PayloadLargeRecord> again = (await records.EnsureAsync(RecordId.Create("a"), value with { Title = "two" })).RequireValue();

        Assert.Equal((BaseEnsureOutcome.AlreadyExisted, "one"), (again.Outcome, again.Record.Value.Title));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpsertOfOneValueTakesARecordAsLargeAsItsCollectionDeclares(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        int size = 16 * Mebibyte - 8_192;
        BaseCollectionSession<PayloadLargeRecord> records = host.Session.Collection(PayloadLargeRecord.Collection);
        RecordId alone = RecordId.Create("alone"), batched = RecordId.Create("batched");
        async Task InABatchAsync(PayloadLargeRecord value)
        {
            BaseBatchBuilder batch = host.Session.Atomic();
            batch.Upsert(PayloadLargeRecord.Collection, batched, value);
            (await batch.CommitAsync()).RequireValue().RequireCommitted();
        }

        Assert.Equal(RecordUpsertOutcome.Created, (await records.UpsertAsync(alone, Large("one", 'a', size))).RequireValue().Outcome);
        Assert.Equal(RecordUpsertOutcome.Updated, (await records.UpsertAsync(alone, Large("two", 'b', size))).RequireValue().Outcome);
        await InABatchAsync(Large("one", 'a', size));
        await InABatchAsync(Large("two", 'b', size));

        foreach (RecordId id in new[] { alone, batched })
            Assert.True((await records.GetAsync(id)).RequireValue().Value == Large("two", 'b', size));
        // Two different values are both carried.
        Assert.Equal(BaseMutationErrorCodes.BatchPayloadLimitExceeded,
            Failure(await records.UpsertAsync(alone, Large("three", 'a', size), Large("four", 'b', size)))?.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpsertOfOneValueReplacesWhatIsThere(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        BaseCollectionSession<PayloadPlainRecord> records = host.Session.Collection(PayloadPlainRecord.Collection);
        BaseCollectionSession<PayloadLink> links = host.Session.Collection(PayloadLink.Collection);
        RecordId id = RecordId.Create("r");
        BaseRecordBatchItem Upsert(string itemId, RecordUpsertUpdateMode mode) => new()
        {
            ItemId = itemId, CollectionId = PayloadPlainRecord.Collection.Id, Kind = BaseRecordMutationKind.Upsert,
            Upsert = new RecordUpsertRequest
            {
                Id = id, CreatePayload = Payload(("text", "last")), UpdateMode = mode, Condition = RecordUpsertExistenceCondition.Any,
            },
        };

        Assert.Equal(OperationStatus.NotFound, Status(await records.UpsertAsync(
            id, new PayloadPlainRecord { Text = "x", More = "" }, RecordUpsertExistenceCondition.UpdateOnly)));
        RevisionToken? first = (await records.UpsertAsync(id, new PayloadPlainRecord { Text = "x", More = "more" })).RequireValue().Record.Revision;
        Assert.Equal(OperationStatus.Conflict, Status(await records.UpsertAsync(
            id, new PayloadPlainRecord { Text = "y", More = "" }, RecordUpsertExistenceCondition.CreateOnly)));
        PayloadPlainRecord replaced = (await records.UpsertAsync(id, new PayloadPlainRecord { Text = "y", More = "" }, expectedRevision: first)).RequireValue().Record.Value;
        Assert.Equal(("y", ""), (replaced.Text, replaced.More));
        Assert.Equal(OperationStatus.Conflict, Status(await records.UpsertAsync(id, new PayloadPlainRecord { Text = "z", More = "" }, expectedRevision: first)));

        // There is no patch to apply when no update is given.
        Assert.Equal(BaseMutationErrorCodes.BatchItemInvalid, Code(await host.BatchAsync(Upsert("patch", RecordUpsertUpdateMode.Patch))));
        Committed(await host.BatchAsync(Upsert("replace", RecordUpsertUpdateMode.Replace)));
        Assert.Equal("last", (await records.GetAsync(id)).RequireValue().Value.Text);

        // The one value's relation is checked, and keeps its target, on both branches.
        foreach (int _ in new[] { 1, 2 })
            (await links.UpsertAsync(RecordId.Create("l"), new PayloadLink { Note = "n", Target = BaseRecordId<PayloadPlainRecord>.Create("r") })).RequireValue();
        Assert.Equal("base.relation.targetUnavailable", Failure(await links.UpsertAsync(
            RecordId.Create("l"), new PayloadLink { Note = "n", Target = BaseRecordId<PayloadPlainRecord>.Create("missing") }))?.Code);
        Assert.Equal("base.relation.deleteRestricted", Code(await host.BatchAsync(Delete(PayloadPlainRecord.Collection.Id, "r"))));
    }

    private static BaseError? Failure<T>(BaseResult<T> result) => (result as BaseFailure<T>)?.Error;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APatchCannotMakeARecordLargerThanItsCollectionTakes(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        string plain = PayloadPlainRecord.Collection.Id;
        Committed(await host.BatchAsync(Create(plain, "p", ("text", new string('a', 700_000)))));

        Refused(await host.BatchAsync(Patch(plain, "p", ("more", new string('b', 700_000)))));

        Committed(await host.BatchAsync(Patch(plain, "p", ("more", new string('b', 200_000)))));
        Committed(await host.BatchAsync(Delete(plain, "p")));
    }

    [Fact]
    public async Task ANarrowerHostLimitLeavesLargerRecordsReadableShrinkableAndRemovable()
    {
        string database = Path.Combine(Path.GetTempPath(), $"hpd-base-payload-{Guid.NewGuid():N}.db");
        try
        {
            string plain = PayloadPlainRecord.Collection.Id;
            await using (Host wide = await Host.StartAsync(true, options => options.MaxCanonicalPayloadBytes = 12 * Mebibyte, database))
            {
                foreach (string id in new[] { "shrunk", "deleted" })
                    Committed(await wide.BatchAsync(Create(plain, id, ("text", "x"), ("more", new string('a', 10 * Mebibyte)))));
            }

            await using Host narrow = await Host.StartAsync(true, null, database);
            Committed(await narrow.BatchAsync(Patch(plain, "shrunk", ("text", ""))));
            Committed(await narrow.BatchAsync(Patch(plain, "shrunk", ("more", "small"))));
            Committed(await narrow.BatchAsync(Delete(plain, "deleted")));
        }
        finally
        {
            Host.Clear(database);
        }
    }

    [Theory]
    [InlineData(8 * Mebibyte)]
    [InlineData(100_000)]
    public async Task AHostThatAllowsLessThanACollectionDeclaresDoesNotStart(long ceiling)
    {
        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Host.StartAsync(false, options => options.MaxCollectionPayloadBytes = ceiling));
        Assert.Contains(PayloadLargeRecord.Collection.Id, refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, 'a')]
    [InlineData(true, 'a')]
    [InlineData(false, '"')]
    [InlineData(true, '"')]
    public async Task ASubjectsRecordIsNeverLargerThanItsContractLetsItBeChanged(bool sqlite, char filling)
    {
        // The smallest receipts a host may choose, as they do not bound a subject's retirement.
        await using Host host = await Host.StartAsync(sqlite, static options => options.MaxReceiptBytes = 4_096);
        string users = PayloadUser.Collection.Id;
        const long allowed = 524_288;
        BaseRecordBatchItem User(string id, long bytes) => Create(users, id, Fields(bytes));
        (string, object)[] Fields(long bytes)
        {
            // A record of exactly this many bytes, or as near as the filling allows, with the sequence Base adds.
            (string, object)[] Of(int length) =>
                [("active", true), ("tombstoned", false), ("tenant", "tenant-a"), ("note", new string(filling, length))];
            long empty = Size([.. Of(0), ("tombstoneSequence", 0L)]), each = Size(Of(1)) - Size(Of(0));
            return Of((int)((bytes - empty) / each));
        }

        OperationResult<BaseRecordBatchResult> refused = await host.BatchAsync(User("large", allowed + 16));
        Assert.Equal(BaseSubjectErrorCodes.BudgetExceeded, Code(refused));
        Assert.Equal(ErrorCategory.Validation, (refused.Error ?? refused.Value?.Error)?.Category);

        OperationResult<BaseRecordBatchResult> created = await host.BatchAsync(User("u", allowed));
        Committed(created);
        object note = Fields(allowed)[^1].Item2;
        Committed(await host.BatchAsync(Patch(users, "u", ("note", note))));
        Assert.Equal(BaseSubjectErrorCodes.BudgetExceeded, Code(await host.BatchAsync(Patch(users, "u", ("other", note)))));
        OperationResult<BaseRecordBatchResult> replaced = await host.BatchAsync(new BaseRecordBatchItem
        {
            ItemId = "replace", CollectionId = users, Kind = BaseRecordMutationKind.Replace, RecordId = RecordId.Create("u"),
            Replace = new RecordReplaceRequest { Payload = Payload(Fields(allowed)) },
        });
        Committed(replaced);

        // Retiring it adds to a record that is already as large as it may be.
        BaseSubjectLifecycleCommitEvidence lifecycle = created.Value!.Items[0].SubjectLifecycle!;
        var subject = new BaseSubjectReference<PayloadUserSubject>(
            BaseSubjectId.Create("u", BaseSubjectIdKind.OrdinalString), lifecycle.AuthorityEpoch, lifecycle.Incarnation);
        BaseExportedSubjectContract<PayloadUserSubject> exporter =
            host.Session.GetExportedSubjectContract<PayloadUserSubject>(PayloadUserSubject.HPDBaseSubjectRegistration);
        BaseSubjectTombstoneResult<PayloadUserSubject> tombstoned = (await exporter.TombstoneAsync(new()
        {
            Subject = subject, ExpectedPrivateRevision = new RevisionToken(replaced.Value!.Items[0].Revision!.Revision!), Identity = Identity("tombstone"),
        })).RequireValue();
        (await exporter.FinalizeRetirementAsync(new()
        {
            Subject = subject, ExpectedTombstoneSequence = tombstoned.Fact.Fact.SubjectSequence,
            ExpectedPrivateRevision = tombstoned.PrivateRevision, Identity = Identity("retire"),
        })).RequireValue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordCreatedAgainNeverTakesARevisionTheDeletedOneHad(bool sqlite)
    {
        await using Host host = await Host.StartAsync(sqlite);
        BaseCollectionSession<PayloadLink> links = host.Session.Collection(PayloadLink.Collection);
        RecordId id = RecordId.Create("one");
        var seen = new List<string>();
        for (var life = 0; life < 3; life++)
        {
            Seen((await links.CreateAsync(id, new PayloadLink { Note = "created" })).RequireValue());
            for (var change = 0; change < 4; change++)
                Seen((await links.ReplaceAsync(id, new PayloadLink { Note = "change " + change })).RequireValue());
            (await links.DeleteAsync(id)).RequireValue();
        }

        seen.Should().OnlyHaveUniqueItems();
        void Seen(BaseRecord<PayloadLink> record) => seen.Add(record.Revision!.Value.Value);
    }

    private static long Size((string, object)[] fields) =>
        JsonSerializer.SerializeToUtf8Bytes(Payload(fields), HPDBaseJsonSerializerContext.Default.RecordPayload).LongLength;

    private static BaseMutationRequestIdentity Identity(string value) => BaseMutationRequestIdentity.Create(
        "payload-tests", "subject-retirement", value,
        BaseMutationRequestFingerprint.Create(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))));

    private static PayloadLargeRecord Large(string title, char filling, int size) => new() { Title = title, Body = new string(filling, size) };

    private static string? Code(OperationResult<BaseRecordBatchResult> result) => (result.Error ?? result.Value?.Error)?.Code;

    private static OperationStatus? Status<T>(BaseResult<T> result) => (result as BaseFailure<T>)?.Status;

    private static void Committed(OperationResult<BaseRecordBatchResult> result) =>
        Assert.True(result.Value?.Outcome == BaseRecordBatchOutcome.Committed, $"{result.Status}: {Code(result)}");

    private static void Refused(OperationResult<BaseRecordBatchResult> result) =>
        Assert.Equal(BaseMutationErrorCodes.BatchPayloadLimitExceeded, Code(result));

    private static BaseRecordBatchItem Create(string collection, string id, params (string Name, object Value)[] fields) => new()
    {
        ItemId = $"create-{collection}-{id}", CollectionId = collection, Kind = BaseRecordMutationKind.Create,
        Create = new RecordCreateRequest { RequestedId = RecordId.Create(id), Payload = Payload(fields) },
    };

    private static BaseRecordBatchItem Patch(string collection, string id, params (string Name, object Value)[] fields) => new()
    {
        ItemId = $"patch-{id}", CollectionId = collection, Kind = BaseRecordMutationKind.Patch, RecordId = RecordId.Create(id),
        Patch = new RecordPatchRequest { Patch = Payload(fields), RemovedFieldIds = [] },
    };

    private static BaseRecordBatchItem Delete(string collection, string id) => new()
    {
        ItemId = $"delete-{id}", CollectionId = collection, Kind = BaseRecordMutationKind.Delete, RecordId = RecordId.Create(id),
        Delete = new RecordDeleteRequest(),
    };

    private static RecordPayload Payload(params (string Name, object Value)[] fields) => new()
    {
        Kind = RecordPayloadKind.FieldMap,
        Fields = fields.ToDictionary(static field => field.Name, static field => JsonSerializer.SerializeToElement(field.Value), StringComparer.Ordinal),
    };

    private sealed class AllowingPolicy : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(PolicyEvaluationRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PolicyDecision.Allow());
    }

    private sealed class Host(ServiceProvider services, string? database) : IAsyncDisposable
    {
        private static readonly PrincipalContext Principal = new()
        {
            AuthenticationState = PrincipalAuthenticationState.Service, SubjectKind = AccessSubjectKind.ServicePrincipal,
            SubjectId = "service-1", CurrentTenantId = "tenant-a",
        };

        private static readonly BaseSelectionOperationLimits SelectionLimits = new()
        {
            MaximumQueryNodes = 32, MaximumQueryDepth = 8, MaximumLiteralValues = 64, MaximumSelectedRecords = 10,
            MaximumSelectedBytes = 16_777_216, MaximumProducedMutations = 10, MaximumQueryExecutions = 1, MaximumReadIntervals = 10,
            MaximumWrittenBytes = 16_777_216, MaximumFactBytes = 16_777_216, MaximumJournalBytes = 16_777_216, MaximumReceiptBytes = 16_777_216,
            MaximumRelationChecks = 100, MaximumUniqueConstraintChecks = 100, MaximumPreviousStateRequirements = 10,
            MaximumTransientBytes = 33_554_432, MaximumResultBytes = 1_048_576, AcquisitionTimeout = TimeSpan.FromSeconds(30),
            ExecutionTimeout = TimeSpan.FromSeconds(60), CallerCommitObservationTimeout = TimeSpan.FromSeconds(60),
        };

        private static BaseSelectionOperationProfile Profile(string collection) => new()
        {
            Id = collection + ".patch", Version = 1, ApplicationId = "hpd.base.application", CollectionId = collection,
            RequiredGrantId = "payload.select", MutationKind = BaseSelectionMutationKind.MergePatch, Limits = SelectionLimits,
        };

        private static BaseGeneratedSelectionProfileIdentity Register(BaseSelectionOperationProfile profile) =>
            BaseGeneratedSelectionProfiles.RegisterSelectionProfile(
                BaseGeneratedModules.RegisterCollectionModule(profile.ApplicationId, profile.CollectionId),
                new BaseGeneratedSelectionProfileDescriptor
                {
                    ApplicationId = profile.ApplicationId, CollectionId = profile.CollectionId, ProfileId = profile.Id,
                    Version = profile.Version, Kind = profile.MutationKind, Checksum = BaseSelectionProfileChecksum.Compute(profile),
                });

        internal static readonly BaseGeneratedSelectionProfileIdentity LargeProfile = Register(Profile("payload.large"));
        internal static readonly BaseGeneratedSelectionProfileIdentity MediumProfile = Register(Profile("payload.medium"));

        private static readonly BaseSelectionOperationProfile DeleteLarge = Profile("payload.large") with
        {
            Id = "payload.large.delete", MutationKind = BaseSelectionMutationKind.Delete, Limits = SelectionLimits with { MaximumRelationChecks = 2 },
        };

        internal static readonly BaseGeneratedSelectionProfileIdentity DeleteLargeProfile = Register(DeleteLarge);

        internal BaseSession Session { get; } = services.GetRequiredService<IBaseSessionFactory>().For(Principal);

        internal static async Task<Host> StartAsync(
            bool sqlite, Action<HPDBaseRuntimeMutationOptions>? mutations = null, string? database = null)
        {
            string? owned = sqlite && database is null ? Path.Combine(Path.GetTempPath(), $"hpd-base-payload-{Guid.NewGuid():N}.db") : null;
            var collection = new ServiceCollection().AddLogging();
            collection.AddHPDBase(builder =>
            {
                builder.AddTestPolicyAuthority<AllowingPolicy>()
                    .AddTestStaticGrant("system.private")
                    .AddTestSubjectLifecycleGrant("base.subjectLifecycle.tombstone", "hpd.base.application", "payload.auth", "base.subjectLifecycle.tombstone", "payload.user", 1)
                    .AddTestSubjectLifecycleGrant("base.subjectLifecycle.finalizeRetirement", "hpd.base.application", "payload.auth", "base.subjectLifecycle.finalizeRetirement", "payload.user", 1)
                    .AddCollection(PayloadPlainRecord.Collection)
                    .AddCollection(PayloadLargeRecord.Collection)
                    .AddCollection(PayloadMediumRecord.Collection)
                    .AddCollection(PayloadLink.Collection)
                    .AddTestStaticGrant("payload.select")
                    .ConfigureSelectionMutations(new HPDBaseSelectionMutationOptions
                    {
                        HostMaxima = SelectionLimits, MaximumReceiptIdentityBytes = 512, MaximumEvidenceTokenBytes = 512,
                        MaximumRouteNameBytes = 96, MaximumRequestBodyBytes = 1_048_576,
                    })
                    .AddSelectionOperationProfile(Profile("payload.large"))
                    .AddSelectionOperationProfile(Profile("payload.medium"))
                    .AddSelectionOperationProfile(DeleteLarge)
                    .AddCollection(PayloadUser.Collection)
                    .AddExportedSubject(PayloadUserSubject.HPDBaseSubjectRegistration)
                    .ConfigureTokenProtection(options => options.ActiveKey = new BaseOpaqueTokenKey
                    {
                        Id = 9, Key = Enumerable.Repeat((byte)9, 32).ToArray(), IssueNotBefore = DateTimeOffset.UnixEpoch,
                    })
                    .ConfigureRuntime(options => mutations?.Invoke(options.Mutations));
                if (!sqlite)
                    return;
                builder.ConfigureSchema(options => options.PlanProtectionKey = Enumerable.Repeat((byte)0x73, 32).ToArray())
                    .UseStore(SqliteStore.Configure(options =>
                    {
                        options.StoreId = StoreId;
                        options.DataSource = (database ?? owned)!;
                    }));
            });
            ServiceProvider services = collection.BuildServiceProvider();
            if (sqlite && !File.Exists(database ?? owned))
            {
                var schemas = services.GetRequiredService<IBaseSchemaManager>();
                BaseSchemaPlan plan = (await schemas.PlanAsync(new BaseSchemaPlanRequest { StoreId = StoreId })).Value!;
                Assert.True((await schemas.ApplyAsync(new BaseSchemaApplyRequest { ProtectedArtifact = plan.ProtectedArtifact })).IsSuccess());
            }
            OperationResult<BaseApplicationReadiness> ready = await services.GetRequiredService<IHPDBaseApplication>().InitializeAsync();
            Assert.True(ready.IsSuccess(), ready.Error?.Code + ready.Error?.Message);
            return new Host(services, owned);
        }

        internal ValueTask<OperationResult<BaseRecordBatchResult>> BatchAsync(params BaseRecordBatchItem[] items) =>
            services.GetRequiredService<IBaseRecordRuntime>().BatchAsync(
                new BaseRecordBatchRequest { Mode = BaseRecordBatchExecutionMode.Atomic, Operations = items },
                Principal,
                new OperationContext
                {
                    ApplicationId = "hpd.base.application", Operation = BaseOperationKind.Batch, CollectionId = string.Empty,
                    Audience = HPDBaseEndpointAudience.Application, Mode = OperationMode.System,
                });

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            if (database is not null)
                Clear(database);
        }

        internal static void Clear(string database)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (string file in new[] { database, database + "-wal", database + "-shm" })
                File.Delete(file);
        }
    }
}

[BaseCollection("payload.plain", typeof(PayloadJsonContext))]
internal sealed partial record PayloadPlainRecord
{
    [BaseField("payload.plain.text")]
    public required string Text { get; init; }

    [BaseField("payload.plain.more", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable)]
    public string? More { get; init; }
}

[BaseCollection("payload.medium", typeof(PayloadJsonContext), MaximumPayloadBytes = 2_097_152)]
internal sealed partial record PayloadMediumRecord
{
    [BaseField("payload.medium.name", Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required, Nullability = BaseFieldNullability.NonNullable, MaximumUtf8Bytes = 100)]
    public required string Name { get; init; }

    [BaseField("payload.medium.text")]
    public required string Text { get; init; }

    [BaseField("payload.medium.more", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable)]
    public string? More { get; init; }
}

[BaseCollection("payload.links", typeof(PayloadJsonContext))]
internal sealed partial record PayloadLink
{
    [BaseField("payload.link.note")]
    public required string Note { get; init; }

    [BaseField("payload.link.target")]
    [BaseRelation("payload.link.to", typeof(PayloadPlainRecord))]
    public BaseRecordId<PayloadPlainRecord>? Target { get; init; }

    [BaseField("payload.link.large")]
    [BaseRelation("payload.link.to-large", typeof(PayloadLargeRecord))]
    public BaseRecordId<PayloadLargeRecord>? Large { get; init; }
}

[BaseCollection("payload.large", typeof(PayloadJsonContext), MaximumPayloadBytes = 16_777_216)]
[BaseIndex("payload.large.by-title")]
[BaseIndexPart("payload.large.by-title", 0, nameof(Title))]
internal sealed partial record PayloadLargeRecord
{
    [BaseField("payload.large.title", Operators = BaseFieldOperator.Equal | BaseFieldOperator.Order,
        Presence = BaseFieldPresence.Required, Nullability = BaseFieldNullability.NonNullable, MaximumUtf8Bytes = 100)]
    public required string Title { get; init; }

    [BaseField("payload.large.body")]
    public required string Body { get; init; }
}

[BaseCollection("payload.users", typeof(PayloadJsonContext), SystemOwnerModuleId = "payload.auth", MaximumPayloadBytes = 16_777_216)]
internal sealed partial record PayloadUser
{
    [BaseField("payload.user.active")]
    public required bool Active { get; init; }

    [BaseField("payload.user.tombstoned")]
    public required bool Tombstoned { get; init; }

    [BaseField("payload.user.tombstonedAt", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable)]
    [JsonConverter(typeof(BaseUtcDateTimeJsonConverter))]
    public DateTimeOffset? TombstonedAt { get; init; }

    [BaseField("payload.user.tombstoneSequence", MinimumInt64 = 0, HasMinimumInt64 = true)]
    public required long TombstoneSequence { get; init; }

    [BaseField("payload.user.tenant")]
    public required string Tenant { get; init; }

    [BaseField("payload.user.note")]
    public required string Note { get; init; }

    [BaseField("payload.user.other", Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable)]
    public string? Other { get; init; }
}

[BaseExportedSubject("payload.user", OwningModuleId = "payload.auth", PrivateRecordType = typeof(PayloadUser),
    AcquisitionGrantId = "payload.user.acquire", ValidationGrantId = "payload.user.validate",
    AdministrationGrantId = "payload.user.admin", ValidationPlanId = "payload.user.validate.v1",
    Scope = BaseSubjectScopeKind.Tenant, ActiveFieldId = "payload.user.active",
    TombstoneFieldId = "payload.user.tombstoned", TombstoneInstantFieldId = "payload.user.tombstonedAt",
    TombstoneSequenceFieldId = "payload.user.tombstoneSequence", ScopeFieldId = "payload.user.tenant")]
internal sealed partial class PayloadUserSubject;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PayloadPlainRecord))]
[JsonSerializable(typeof(PayloadLargeRecord))]
[JsonSerializable(typeof(PayloadMediumRecord))]
[JsonSerializable(typeof(PayloadLink))]
[JsonSerializable(typeof(PayloadUser))]
internal sealed partial class PayloadJsonContext : JsonSerializerContext;
