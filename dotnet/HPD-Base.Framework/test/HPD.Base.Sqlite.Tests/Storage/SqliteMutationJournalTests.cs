using FluentAssertions;
using HPD.Base;
using HPD.Base.Sqlite;
using HPD.Base.Sqlite.Tests.Conformance;
using HPD.Base.StoreConformance;
using HPD.Base.StoreConformance.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace HPD.Base.Sqlite.Tests.Storage;

public sealed class SqliteMutationJournalTests
{
    [Fact]
    public async Task Patch_removes_an_optional_non_nullable_field_by_stable_ID_and_journals_the_result()
    {
        await using var store = CreateStore();
        CollectionDefinition collection = Collection() with
        {
            Fields =
            [
                new FieldDefinition
                {
                    Id = "item.title", ApplicationName = "Title", WireName = "title", Type = BaseFieldTypes.String,
                    Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable,
                },
                new FieldDefinition
                {
                    Id = "item.status", ApplicationName = "Status", WireName = "status", Type = BaseFieldTypes.String,
                    Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable,
                },
            ],
        };
        RecordId id = RecordId.Create("remove-one");
        (await store.CreateAsync(collection,
            new RecordCreateRequest { RequestedId = id, Payload = PayloadWithFields(("title", "old"), ("status", "active")) },
            Operation(BaseOperationKind.Create, 1))).Status.Should().Be(OperationStatus.Created);

        OperationResult<RecordEnvelope> result = await store.PatchAsync(collection, id,
            new RecordPatchRequest
            {
                Patch = new RecordPayload { Kind = RecordPayloadKind.FieldMap, Fields = [] },
                RemovedFieldIds = ["item.status"],
            }, Operation(BaseOperationKind.Patch, 2));

        result.Status.Should().Be(OperationStatus.Updated);
        result.Value!.Payload.Fields.Should().ContainKey("title").And.NotContainKey("status");
        BaseMutationJournalPage page = await store.ReadMutationJournalAsync(new BaseMutationJournalReadRequest { Limit = 10 });
        page.Entries[^1].RecordMutation!.After!.Payload!.Fields!.Should().NotContainKey("status");
    }

    [Fact]
    public async Task MutationsAppendOrderedTransactionalJournalEntries()
    {
        await using var store = CreateStore();
        var collection = Collection();
        var id = RecordId.Create("one");

        var create = await store.CreateAsync(
            collection,
            new RecordCreateRequest { RequestedId = id, Payload = Payload("created") },
            Operation(BaseOperationKind.Create, 1));
        var patch = await store.PatchAsync(
            collection,
            id,
            new RecordPatchRequest { Patch = Payload("patched"), RemovedFieldIds = [] },
            Operation(BaseOperationKind.Patch, 2));
        var replace = await store.ReplaceAsync(
            collection,
            id,
            new RecordReplaceRequest { Payload = Payload("replaced") },
            Operation(BaseOperationKind.Replace, 3));
        var delete = await store.DeleteAsync(
            collection,
            id,
            new RecordDeleteRequest { ReturnPrevious = true },
            Operation(BaseOperationKind.Delete, 4));

        create.Status.Should().Be(OperationStatus.Created);
        patch.Status.Should().Be(OperationStatus.Updated);
        replace.Status.Should().Be(OperationStatus.Updated);
        delete.Status.Should().Be(OperationStatus.Deleted);

        var page = await store.ReadMutationJournalAsync(new BaseMutationJournalReadRequest { Limit = 10 });
        page.Entries.Select(entry => entry.Position.Value).Should().Equal(1, 2, 3, 4);
        page.Entries.Select(entry => entry.RecordMutation!.Operation).Should().Equal(
            BaseOperationKind.Create,
            BaseOperationKind.Patch,
            BaseOperationKind.Replace,
            BaseOperationKind.Delete);
        page.Entries.Should().OnlyContain(entry => entry.RecordMutation!.Visibility == VisibilityLevel.Public);
        page.Entries.Select(entry => entry.RecordMutation!.EventId)
            .Should().OnlyHaveUniqueItems()
            .And.OnlyContain(eventId => !string.IsNullOrWhiteSpace(eventId));
        page.Entries[0].RecordMutation!.Before.Should().BeNull();
        page.Entries[0].RecordMutation!.After.Should().NotBeNull();
        page.Entries[1].RecordMutation!.Before.Should().NotBeNull();
        page.Entries[1].RecordMutation!.After.Should().NotBeNull();
        page.Entries[2].RecordMutation!.Before.Should().NotBeNull();
        page.Entries[2].RecordMutation!.After.Should().NotBeNull();
        page.Entries[3].RecordMutation!.Before.Should().NotBeNull();
        page.Entries[3].RecordMutation!.After.Should().BeNull();
        page.HighWatermark.Value.Should().Be(4);
        page.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task FailedMutationDoesNotAppendJournalEntry()
    {
        await using var store = CreateStore();
        var collection = Collection();
        var id = RecordId.Create("one");
        await store.CreateAsync(
            collection,
            new RecordCreateRequest { RequestedId = id, Payload = Payload("created") },
            Operation(BaseOperationKind.Create, 1));

        var duplicate = await store.CreateAsync(
            collection,
            new RecordCreateRequest { RequestedId = id, Payload = Payload("duplicate") },
            Operation(BaseOperationKind.Create, 2));

        duplicate.Status.Should().Be(OperationStatus.Conflict);
        var bounds = await store.GetMutationJournalBoundsAsync();
        bounds.HighWatermark.Value.Should().Be(1);
    }

    [Fact]
    public async Task BoundedReadUsesStableInclusiveHighWatermark()
    {
        await using var store = CreateStore();
        var collection = Collection();
        for (var index = 1; index <= 3; index++)
        {
            await store.CreateAsync(
                collection,
                new RecordCreateRequest
                {
                    RequestedId = RecordId.Create($"record-{index}"),
                    Payload = Payload($"value-{index}")
                },
                Operation(BaseOperationKind.Create, index));
        }

        var first = await store.ReadMutationJournalAsync(new BaseMutationJournalReadRequest { Limit = 2 });
        first.Entries.Select(entry => entry.Position.Value).Should().Equal(1, 2);
        first.HighWatermark.Value.Should().Be(3);
        first.HasMore.Should().BeTrue();

        var second = await store.ReadMutationJournalAsync(new BaseMutationJournalReadRequest
        {
            After = first.Entries[^1].Position,
            Through = first.HighWatermark,
            Limit = 2
        });
        second.Entries.Select(entry => entry.Position.Value).Should().Equal(3);
        second.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task MaximumEntryRetentionPrunesOldestCommittedPositions()
    {
        await using var store = CreateStore(options => options.MutationJournalMaxEntries = 2);
        var collection = Collection();
        for (var index = 1; index <= 3; index++)
        {
            await store.CreateAsync(
                collection,
                new RecordCreateRequest
                {
                    RequestedId = RecordId.Create($"record-{index}"),
                    Payload = Payload($"value-{index}")
                },
                Operation(BaseOperationKind.Create, index));
        }

        var page = await store.ReadMutationJournalAsync(new BaseMutationJournalReadRequest { Limit = 10 });

        page.Earliest.Value.Should().Be(2);
        page.HighWatermark.Value.Should().Be(3);
        page.Entries.Select(entry => entry.Position.Value).Should().Equal(2, 3);
    }

    [Fact]
    public async Task AgeRetentionExpiresEntriesDuringAnIdleRead()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"hpd-base-l26-logical-retention-{Guid.NewGuid():N}.db");
        try
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch.AddSeconds(1));
            await using var store = CreateStore(
                options =>
                {
                    options.DataSource = path;
                    options.MutationJournalRetention = TimeSpan.FromSeconds(5);
                },
                time);
            var created = await store.CreateAsync(
                Collection(),
                new RecordCreateRequest
                {
                    RequestedId = RecordId.Create("old"),
                    Payload = Payload("old")
                },
                Operation(BaseOperationKind.Create, 1));
            var committed = await store.ReadMutationJournalAsync(
                new BaseMutationJournalReadRequest { Limit = 10 });
            var eventId = committed.Entries.Should().ContainSingle().Subject.RecordMutation!.EventId;
            time.Advance(TimeSpan.FromSeconds(9));

            var page = await store.ReadMutationJournalAsync(
                new BaseMutationJournalReadRequest { Limit = 10 });
            var found = await store.FindMutationJournalEntryAsync(eventId);

            page.Earliest.Value.Should().Be(2);
            page.HighWatermark.Value.Should().Be(1);
            page.Entries.Should().BeEmpty();
            found.Should().BeNull();

            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await connection.OpenAsync();
            await using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM hpd_base_mutation_journal;";
            (await count.ExecuteScalarAsync()).Should().Be(1L);
        }
        finally
        {
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(candidate))
                    TestFiles.Delete(candidate);
            }
        }
    }

    [Fact]
    public async Task JournalReadsRejectLimitsAboveTheConfiguredMaximum()
    {
        await using var store = CreateStore(options => options.MutationJournalMaxReadSize = 2);

        var act = () => store.ReadMutationJournalAsync(
            new BaseMutationJournalReadRequest { Limit = 3 }).AsTask();

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task RevisionConflictDoesNotAppendJournalEntry()
    {
        await using var store = CreateStore();
        var collection = Collection();
        var id = RecordId.Create("one");
        await store.CreateAsync(
            collection,
            new RecordCreateRequest { RequestedId = id, Payload = Payload("created") },
            Operation(BaseOperationKind.Create, 1));

        var conflict = await store.PatchAsync(
            collection,
            id,
            new RecordPatchRequest
            {
                RemovedFieldIds = [],
                Patch = Payload("conflict"),
                ExpectedRevision = new RevisionToken("99")
            },
            Operation(BaseOperationKind.Patch, 2));

        conflict.Status.Should().Be(OperationStatus.Conflict);
        (await store.GetMutationJournalBoundsAsync()).HighWatermark.Value.Should().Be(1);
    }

    [Fact]
    public async Task CancelledMutationDoesNotAppendJournalEntry()
    {
        await using var store = CreateStore();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await store.CreateAsync(
            Collection(),
            new RecordCreateRequest
            {
                RequestedId = RecordId.Create("cancelled"),
                Payload = Payload("cancelled")
            },
            Operation(BaseOperationKind.Create, 1),
            cancellation.Token);

        result.Status.Should().Be(OperationStatus.StoreError);
        (await store.GetMutationJournalBoundsAsync()).HighWatermark.Value.Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentWritersReceiveDistinctOrderedJournalPositions()
    {
        await using var store = CreateStore();
        var collection = Collection();

        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(index =>
            store.CreateAsync(
                collection,
                new RecordCreateRequest
                {
                    RequestedId = RecordId.Create($"concurrent-{index}"),
                    Payload = Payload($"value-{index}")
                },
                Operation(BaseOperationKind.Create, index)).AsTask()));

        results.Should().OnlyContain(result => result.Status == OperationStatus.Created);
        var page = await store.ReadMutationJournalAsync(new BaseMutationJournalReadRequest { Limit = 10 });
        page.Entries.Select(entry => entry.Position.Value).Should().Equal(1, 2, 3, 4, 5, 6, 7, 8);
        page.Entries.Select(entry => entry.RecordMutation!.EventId).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task RuntimePublishesCommittedJournalIdentityAndPreservesTransactionalReference()
    {
        var fixture = new SqliteConformanceFixture();
        await fixture.ResetAsync();
        var publisher = new ConformanceCapturingEventPublisher();
        await using var services = (ServiceProvider)await fixture.CreateRuntimeServicesAsync(
            new RuntimeStoreConformanceOptions { EventPublisher = publisher });
        var runtime = services.GetRequiredService<IBaseRecordRuntime>();

        var result = await runtime.CreateAsync(
            fixture.Collection.Id,
            new RecordCreateRequest
            {
                Payload = RecordStoreConformanceData.Payload(("title", "journaled"))
            },
            new PrincipalContext
            {
                AuthenticationState = PrincipalAuthenticationState.System,
                SubjectKind = AccessSubjectKind.System
            },
            fixture.Operation(BaseOperationKind.Create));


        result.Events.Should().ContainSingle();
        result.Events![0].Guarantee.Should().Be(EventDeliveryGuarantee.Transactional);
        publisher.LastEvent.Should().NotBeNull();
        publisher.LastEvent!.EventId.Should().Be(result.Events[0].EventId);
    }

    [Fact]
    public async Task RequireEnqueueAcceptsSQLiteTransactionalJournal()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"hpd-base-l26-require-enqueue-{Guid.NewGuid():N}.db");
        try
        {
            var collection = Collection() with
            {
                MutationMode = BaseCollectionMutationMode.Mutable
            };
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddHPDBaseRuntime(options =>
                    options.Events.PublishFailureMode = BaseEventPublishFailureMode.RequireEnqueue)
                .UsePolicyAuthority("sqlite-journal-tests", new BasePolicyAuthorityDefinition
                {
                    Id = "sqlite.journal.policy", Version = 1, OwningModuleId = "tests",
                    EvaluatorContractId = "sqlite.journal.policy.evaluator", EvaluatorContractVersion = 1, CompositionOrder = 0,
                }, new ConformanceAllowPolicyEvaluator())
                .AddHPDBaseSqliteStore(options =>
                {
                    options.StoreId = "require-enqueue";
                    options.DataSource = path;
                    options.Collections = [collection];
                });
            await using var provider = services.BuildServiceProvider();
            await provider.GetRequiredService<SqliteRecordStore>().InitializeUnacceptedSchemaForTestsAsync();
            provider.GetRequiredService<IRecordStoreRegistry>().AddHPDBaseSqliteStore(provider);
            var descriptor = await provider.GetRequiredService<IBaseDescriptorRegistry>().RebuildAsync();

            var result = await provider.GetRequiredService<IBaseRecordRuntime>().CreateAsync(
                collection.Id,
                new RecordCreateRequest { Payload = Payload("durable") },
                new PrincipalContext
                {
                    AuthenticationState = PrincipalAuthenticationState.System,
                    SubjectKind = AccessSubjectKind.System
                },
                Operation(BaseOperationKind.Create, 1));


            descriptor.Validation.Succeeded.Should().BeTrue();
            result.Status.Should().Be(OperationStatus.Created);
            result.Events.Should().ContainSingle()
                .Which.Guarantee.Should().Be(EventDeliveryGuarantee.Transactional);
            result.Warnings.Should().BeNullOrEmpty();
        }
        finally
        {
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
            {
                if (File.Exists(candidate))
                    TestFiles.Delete(candidate);
            }
        }
    }

    private static CollectionDefinition Collection() => new()
    {
        Id = "items",
        Name = "items",
        Kind = BaseCollectionKinds.Document,
        SchemaMode = SchemaMode.Loose,
        UnknownFields = UnknownFieldPolicy.Preserve
    };

    private static RecordPayload PayloadWithFields(params (string Name, string Value)[] fields) => new()
    {
        Kind = RecordPayloadKind.FieldMap,
        Fields = fields.ToDictionary(static value => value.Name,
            static value => JsonSerializer.SerializeToElement(value.Value), StringComparer.Ordinal),
    };

    private static SqliteRecordStore CreateStore(
        Action<HPDBaseSqliteOptions>? configure = null,
        TimeProvider? timeProvider = null)
    {
        var options = new HPDBaseSqliteOptions
        {
            StoreId = $"journal_{Guid.NewGuid():N}"
        };
        configure?.Invoke(options);
        return SqliteTestFactory.Create(
            options,
            timeProvider ?? new ManualTimeProvider(DateTimeOffset.UnixEpoch));
    }

    private static OperationContext Operation(BaseOperationKind operation, int second) => new()
    {
        Operation = operation,
        CollectionId = "items",
        TenantId = "tenant-a",
        Now = DateTimeOffset.UnixEpoch.AddSeconds(second)
    };

    private static RecordPayload Payload(string title)
    {
        using var document = JsonDocument.Parse($$"""{"title":"{{title}}"}""");
        return new RecordPayload
        {
            Kind = RecordPayloadKind.Json,
            Json = document.RootElement.Clone()
        };
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan value) => utcNow += value;
    }

}
