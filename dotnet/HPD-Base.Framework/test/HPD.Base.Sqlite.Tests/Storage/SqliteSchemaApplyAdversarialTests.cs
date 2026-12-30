using System.Text.Json;
using System.Collections.Immutable;
using FluentAssertions;
using HPD.Base;
using HPD.Base.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace HPD.Base.Sqlite.Tests.Storage;

public sealed class SqliteSchemaApplyAdversarialTests
{
    [Fact]
    public async Task PopulatedCollectionsCanAddAlterAndRemoveGeneratedScalarIndexes()
    {
        string path = Path.Combine(Path.GetTempPath(), "hpd-base-schema-index-evolution-" + Guid.NewGuid().ToString("N") + ".db");
        const string applicationId = "schema-index-evolution";
        try
        {
            CollectionDefinition withoutIndex = IndexedCollection([]);
            await using (SqliteRecordStore initial = SqliteTestFactory.Create(new HPDBaseSqliteOptions
            {
                DataSource = path, StoreId = "sqlite", Collections = [withoutIndex],
            }, initializeSchema: false))
            {
                BaseSchemaPreparedPlan prepared = (await initial.PrepareSchemaPlanAsync(Preparation(applicationId))).Value!;
                (await ApplyAsync(initial, prepared, applicationId)).IsSuccess().Should().BeTrue();
                (await initial.CreateAsync(withoutIndex, new RecordCreateRequest
                {
                    RequestedId = RecordId.Create("seed"), Payload = Payload("alpha"),
                }, OperationContext(BaseOperationKind.Create))).IsSuccess().Should().BeTrue();
            }

            await using (var unrelatedConnection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                await unrelatedConnection.OpenAsync();
                await using SqliteCommand unrelated = unrelatedConnection.CreateCommand();
                unrelated.CommandText = $"CREATE INDEX bXiZ ON {PhysicalTable("items")}(record_id);";
                await unrelated.ExecuteNonQueryAsync();
            }

            BaseLogicalIndexDefinition addedIndex = Index(unique: true, equalLiteral: null);
            CollectionDefinition withIndex = IndexedCollection([addedIndex]);
            await ApplyEvolutionAsync(path, applicationId, withIndex, BaseSchemaOperationKind.AddIndex, 1, "target", "target-2");

            BaseLogicalIndexDefinition alteredIndex = Index(unique: true, equalLiteral: "alpha") with { Version = 2 };
            CollectionDefinition altered = IndexedCollection([alteredIndex]);
            await ApplyEvolutionAsync(path, applicationId, altered, BaseSchemaOperationKind.AlterIndex, 2, "target-2", "target-3");

            await ApplyEvolutionAsync(path, applicationId, withoutIndex, BaseSchemaOperationKind.RemoveIndex, 3, "target-3", "target-4");

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name GLOB 'b_i_*';";
            Convert.ToInt32(await command.ExecuteScalarAsync()).Should().Be(0);
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='bXiZ';";
            Convert.ToInt32(await command.ExecuteScalarAsync()).Should().Be(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (string candidate in new[] { path, path + "-wal", path + "-shm" }) if (File.Exists(candidate)) TestFiles.Delete(candidate);
        }
    }

    [Fact]
    public async Task ARelationWithOneTargetIsIndexed_WhenItIsAddedToRecords_KeptByARebuild_AndRemoved()
    {
        string path = Path.Combine(Path.GetTempPath(), "hpd-base-schema-reference-evolution-" + Guid.NewGuid().ToString("N") + ".db");
        const string applicationId = "schema-reference-evolution";
        CollectionDefinition plain = IndexedCollection([]);
        CollectionDefinition related = plain with { Fields = [.. plain.Fields!, ParentField(related: true), NoteField()] };
        CollectionDefinition rebuilt = plain with { Fields = [.. plain.Fields!, ParentField(related: true)] };
        CollectionDefinition unrelated = plain with { Fields = [.. plain.Fields!, ParentField(related: false)] };
        SqliteRecordStore Open(CollectionDefinition collection) => SqliteTestFactory.Create(new HPDBaseSqliteOptions
        {
            DataSource = path, StoreId = "sqlite", Collections = [collection],
        }, initializeSchema: false);
        async Task<string?> DeleteSeedAsync(CollectionDefinition collection)
        {
            await using SqliteRecordStore store = Open(collection);
            return (await store.DeleteAsync(collection, RecordId.Create("seed"), new RecordDeleteRequest(), OperationContext(BaseOperationKind.Delete))).Error?.Code;
        }

        try
        {
            await using (SqliteRecordStore initial = Open(plain))
            {
                BaseSchemaPreparedPlan prepared = (await initial.PrepareSchemaPlanAsync(Preparation(applicationId))).Value!;
                (await ApplyAsync(initial, prepared, applicationId)).IsSuccess().Should().BeTrue();
                (await initial.CreateAsync(plain, new RecordCreateRequest
                {
                    RequestedId = RecordId.Create("seed"), Payload = Payload("alpha"),
                }, OperationContext(BaseOperationKind.Create))).IsSuccess().Should().BeTrue();
            }

            await ApplyEvolutionAsync(path, applicationId, related,
                [(BaseSchemaOperationKind.AddField, "f:items:item.note"), (BaseSchemaOperationKind.AddField, "f:items:item.parent"), (BaseSchemaOperationKind.AddRelation, "r:item-parent")],
                1, "target", "target-2");
            await using (SqliteRecordStore store = Open(related))
            {
                RecordPayload child = Payload("beta");
                child.Fields!["parent"] = JsonSerializer.SerializeToElement("seed");
                (await store.CreateAsync(related, new RecordCreateRequest { RequestedId = RecordId.Create("child"), Payload = child },
                    OperationContext(BaseOperationKind.Create))).IsSuccess().Should().BeTrue();
            }
            (await DeleteSeedAsync(related)).Should().Be("base.relation.deleteRestricted");
            (await ReferencePlanAsync(path)).Should().Contain(SqlitePhysicalModel.ReferenceIndex("item-parent"));

            await ApplyEvolutionAsync(path, applicationId, rebuilt, [(BaseSchemaOperationKind.RemoveField, "f:items:item.note")], 2, "target-2", "target-3");
            (await DeleteSeedAsync(rebuilt)).Should().Be("base.relation.deleteRestricted");
            (await ReferencePlanAsync(path)).Should().Contain(SqlitePhysicalModel.ReferenceIndex("item-parent"));

            await ApplyEvolutionAsync(path, applicationId, unrelated, [(BaseSchemaOperationKind.RemoveRelation, "r:item-parent")], 3, "target-3", "target-4");
            (await ReferencePlanAsync(path)).Should().NotContain(SqlitePhysicalModel.ReferenceIndex("item-parent"));
            (await DeleteSeedAsync(unrelated)).Should().BeNull();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (string candidate in new[] { path, path + "-wal", path + "-shm" }) if (File.Exists(candidate)) TestFiles.Delete(candidate);
        }
    }

    private static async Task<string> ReferencePlanAsync(string path)
    {
        // EXPLAIN does not notice that another connection changed the schema, so a pooled one could answer with the old one.
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        string column = "f_" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("item.parent"u8))[..32];
        command.CommandText = $"EXPLAIN QUERY PLAN SELECT 1 FROM {PhysicalTable("items")} WHERE {column} = 'seed' LIMIT 1;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return reader.GetString(3);
    }

    private static FieldDefinition NoteField() => new()
    {
        Id = "item.note", ApplicationName = "Note", WireName = "note", Type = BaseFieldTypes.String,
        Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable,
    };

    private static FieldDefinition ParentField(bool related) => new()
    {
        Id = "item.parent", ApplicationName = "Parent", WireName = "parent", Type = BaseFieldTypes.String,
        Presence = BaseFieldPresence.Optional, Nullability = BaseFieldNullability.NonNullable,
        Relation = !related ? null : new RelationDefinition
        {
            Id = "item-parent", SourceCollectionId = "items", SourceFieldId = "item.parent", TargetCollectionId = "items",
            LocalMultiplicity = BaseRelationMultiplicity.ZeroOrOne, InverseMultiplicity = BaseRelationMultiplicity.Many,
            DeleteBehavior = BaseRelationDeleteBehavior.Restrict,
        },
    };

    [Fact]
    public async Task BusyFailureWithFailedRollbackReturnsIndeterminate()
    {
        string path = Path.Combine(Path.GetTempPath(), "hpd-base-schema-busy-" + Guid.NewGuid().ToString("N") + ".db");
        var commands = new BusyThenFailRollbackController();
        var options = new HPDBaseSqliteOptions
        {
            DataSource = path,
            StoreId = "sqlite",
            Collections = [SqliteTestFactory.Collection()],
        };
        try
        {
            await using SqliteRecordStore store = SqliteTestFactory.Create(options, schemaCommands: commands, initializeSchema: false);
            OperationResult<BaseSchemaPreparedPlan> prepared = await store.PrepareSchemaPlanAsync(Preparation("schema-busy-app"));
            OperationResult<BaseSchemaApplyResult> result = await ApplyAsync(store, prepared.Value!, "schema-busy-app");

            result.Error!.Code.Should().Be(BaseSchemaErrorCodes.MigrationIndeterminate);
            result.Value.Should().BeNull();
            commands.RollbackAttempts.Should().Be(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (string candidate in new[] { path, path + "-wal", path + "-shm" }) if (File.Exists(candidate)) TestFiles.Delete(candidate);
        }
    }

    [Fact]
    public async Task CallerCancellationWithFailedRollbackReturnsIndeterminateInsteadOfClaimingCancellation()
    {
        string path = Path.Combine(Path.GetTempPath(), "hpd-base-schema-cancel-" + Guid.NewGuid().ToString("N") + ".db");
        using var cancellation = new CancellationTokenSource();
        var commands = new CancelThenFailRollbackController(cancellation);
        var options = new HPDBaseSqliteOptions
        {
            DataSource = path,
            StoreId = "sqlite",
            Collections = [SqliteTestFactory.Collection()],
        };
        try
        {
            await using SqliteRecordStore store = SqliteTestFactory.Create(options, schemaCommands: commands, initializeSchema: false);
            var observed = new BaseSchemaObservedState
            {
                StoreId = "sqlite", Generation = 0, Compatibility = BaseSchemaCompatibility.Unknown,
                Assets = [], MigrationState = BaseSchemaMigrationState.None,
            };
            OperationResult<BaseSchemaPreparedPlan> prepared = await store.PrepareSchemaPlanAsync(new BaseSchemaPreparationRequest
            {
                ApplicationId = "schema-cancel-app",
                LogicalDelta = [new BaseSchemaLogicalOperation { Kind = BaseSchemaOperationKind.CreateCollection, LogicalId = "c:items" }],
                ObservedState = observed,
                Classification = BaseSchemaPlanClassification.SafeStructural,
                ExpectedGeneration = 0,
                TargetChecksum = "target",
                PreparationTimeout = TimeSpan.FromSeconds(1),
            });
            BaseSchemaPreparedPlan plan = prepared.Value!;
            var envelope = new BaseSchemaProviderVerifiedEnvelope
            {
                PlanId = "plan", TargetBaselineId = "baseline", ApplicationId = "schema-cancel-app", StoreId = "sqlite",
                PersistedStoreInstanceId = plan.PersistedStoreInstanceId, ProviderId = plan.ProviderId,
                ProviderVersion = plan.ProviderVersion, PlannerVersion = plan.PlannerVersion,
                Classification = BaseSchemaPlanClassification.SafeStructural, LogicalPlanDigest = "logical",
                ProviderApplyArtifactDigest = plan.ProviderApplyArtifactDigest,
                CreatedAt = DateTimeOffset.UnixEpoch, ExpiresAt = DateTimeOffset.UnixEpoch.AddYears(100),
            };

            OperationResult<BaseSchemaApplyResult> result = await store.ApplySchemaAsync(new BaseSchemaProviderApplyRequest
            {
                VerifiedPlanEnvelope = JsonSerializer.SerializeToUtf8Bytes(envelope, HPDBaseJsonSerializerContext.Default.BaseSchemaProviderVerifiedEnvelope),
                ProviderApplyArtifact = plan.ProviderApplyArtifact,
                ExpectedGeneration = 0,
                ExpectedTargetChecksum = "target",
                LeaseTimeout = TimeSpan.FromSeconds(1),
                ApplyTimeout = TimeSpan.FromSeconds(1),
                CommitCompletionTimeout = TimeSpan.FromSeconds(1),
            }, cancellation.Token);

            result.Error!.Code.Should().Be(BaseSchemaErrorCodes.MigrationIndeterminate);
            result.Value.Should().BeNull();
            commands.RollbackAttempts.Should().Be(1);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (string candidate in new[] { path, path + "-wal", path + "-shm" }) if (File.Exists(candidate)) TestFiles.Delete(candidate);
        }
    }

    private sealed class CancelThenFailRollbackController(CancellationTokenSource cancellation) : ISqliteSchemaCommandController
    {
        private int _begun;
        public int RollbackAttempts { get; private set; }

        public async ValueTask ExecuteAsync(SqliteConnection connection, string sql, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (sql == "ROLLBACK;")
            {
                RollbackAttempts++;
                throw new SqliteException("secret rollback failure", 1);
            }
            if (sql == "BEGIN IMMEDIATE;")
            {
                await DefaultSqliteSchemaCommandController.Instance.ExecuteAsync(connection, sql, timeout, cancellationToken);
                _begun = 1;
                return;
            }
            if (_begun != 0)
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
            await DefaultSqliteSchemaCommandController.Instance.ExecuteAsync(connection, sql, timeout, cancellationToken);
        }
    }

    private sealed class BusyThenFailRollbackController : ISqliteSchemaCommandController
    {
        private int _begun;
        public int RollbackAttempts { get; private set; }

        public async ValueTask ExecuteAsync(SqliteConnection connection, string sql, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (sql == "ROLLBACK;")
            {
                RollbackAttempts++;
                throw new SqliteException("secret rollback failure", 1);
            }
            if (sql == "BEGIN IMMEDIATE;")
            {
                await DefaultSqliteSchemaCommandController.Instance.ExecuteAsync(connection, sql, timeout, cancellationToken);
                _begun = 1;
                return;
            }
            if (_begun != 0) throw new SqliteException("secret busy failure", 5);
            await DefaultSqliteSchemaCommandController.Instance.ExecuteAsync(connection, sql, timeout, cancellationToken);
        }
    }

    private static BaseSchemaPreparationRequest Preparation(string applicationId) => new()
    {
        ApplicationId = applicationId,
        LogicalDelta = [new BaseSchemaLogicalOperation { Kind = BaseSchemaOperationKind.CreateCollection, LogicalId = "c:items" }],
        ObservedState = new BaseSchemaObservedState
        {
            StoreId = "sqlite", Generation = 0, Compatibility = BaseSchemaCompatibility.Unknown,
            Assets = [], MigrationState = BaseSchemaMigrationState.None,
        },
        Classification = BaseSchemaPlanClassification.SafeStructural,
        ExpectedGeneration = 0,
        TargetChecksum = "target",
        PreparationTimeout = TimeSpan.FromSeconds(1),
    };

    private static ValueTask<OperationResult<BaseSchemaApplyResult>> ApplyAsync(
        SqliteRecordStore store,
        BaseSchemaPreparedPlan plan,
        string applicationId)
    {
        var envelope = new BaseSchemaProviderVerifiedEnvelope
        {
            PlanId = "plan", TargetBaselineId = "baseline", ApplicationId = applicationId, StoreId = "sqlite",
            PersistedStoreInstanceId = plan.PersistedStoreInstanceId, ProviderId = plan.ProviderId,
            ProviderVersion = plan.ProviderVersion, PlannerVersion = plan.PlannerVersion,
            Classification = BaseSchemaPlanClassification.SafeStructural, LogicalPlanDigest = "logical",
            ProviderApplyArtifactDigest = plan.ProviderApplyArtifactDigest,
            CreatedAt = DateTimeOffset.UnixEpoch, ExpiresAt = DateTimeOffset.UnixEpoch.AddYears(100),
        };
        return store.ApplySchemaAsync(new BaseSchemaProviderApplyRequest
        {
            VerifiedPlanEnvelope = JsonSerializer.SerializeToUtf8Bytes(envelope, HPDBaseJsonSerializerContext.Default.BaseSchemaProviderVerifiedEnvelope),
            ProviderApplyArtifact = plan.ProviderApplyArtifact,
            ExpectedGeneration = 0,
            ExpectedTargetChecksum = "target",
            LeaseTimeout = TimeSpan.FromSeconds(1),
            ApplyTimeout = TimeSpan.FromSeconds(1),
            CommitCompletionTimeout = TimeSpan.FromSeconds(1),
        });
    }

    private static async ValueTask ApplyEvolutionAsync(
        string path, string applicationId, CollectionDefinition collection, BaseSchemaOperationKind kind,
        long generation, string baseline, string target) =>
        await ApplyEvolutionAsync(path, applicationId, collection, [(kind, "i:items:item.by-title")], generation, baseline, target);

    private static async ValueTask ApplyEvolutionAsync(
        string path, string applicationId, CollectionDefinition collection, (BaseSchemaOperationKind Kind, string LogicalId)[] delta,
        long generation, string baseline, string target)
    {
        await using SqliteRecordStore store = SqliteTestFactory.Create(new HPDBaseSqliteOptions
        {
            DataSource = path, StoreId = "sqlite", Collections = [collection],
        }, initializeSchema: false);
        BaseSchemaObservedState observed = (await store.InspectSchemaAsync(new BaseSchemaInspectionRequest
        {
            ApplicationId = applicationId, ExpectedLogicalChecksum = baseline, InspectionTimeout = TimeSpan.FromSeconds(5),
        })).Value!;
        BaseSchemaPreparedPlan prepared = (await store.PrepareSchemaPlanAsync(new BaseSchemaPreparationRequest
        {
            ApplicationId = applicationId,
            LogicalDelta = delta.Select(static item => new BaseSchemaLogicalOperation { Kind = item.Kind, LogicalId = item.LogicalId }).ToArray(),
            ObservedState = observed, Classification = BaseSchemaPlanClassification.SafeStructural,
            ExpectedGeneration = generation, BaselineChecksum = baseline, TargetChecksum = target,
            PreparationTimeout = TimeSpan.FromSeconds(5),
        })).Value!;
        var envelope = new BaseSchemaProviderVerifiedEnvelope
        {
            PlanId = "plan-" + generation, TargetBaselineId = "baseline-" + (generation + 1), ApplicationId = applicationId,
            StoreId = "sqlite", PersistedStoreInstanceId = prepared.PersistedStoreInstanceId,
            ProviderId = prepared.ProviderId, ProviderVersion = prepared.ProviderVersion, PlannerVersion = prepared.PlannerVersion,
            Classification = BaseSchemaPlanClassification.SafeStructural, LogicalPlanDigest = "logical-" + generation,
            ProviderApplyArtifactDigest = prepared.ProviderApplyArtifactDigest,
            CreatedAt = DateTimeOffset.UnixEpoch, ExpiresAt = DateTimeOffset.UnixEpoch.AddYears(100),
        };
        OperationResult<BaseSchemaApplyResult> applied = await store.ApplySchemaAsync(new BaseSchemaProviderApplyRequest
        {
            VerifiedPlanEnvelope = JsonSerializer.SerializeToUtf8Bytes(envelope, HPDBaseJsonSerializerContext.Default.BaseSchemaProviderVerifiedEnvelope),
            ProviderApplyArtifact = prepared.ProviderApplyArtifact, ExpectedGeneration = generation,
            ExpectedBaselineChecksum = baseline, ExpectedTargetChecksum = target,
            LeaseTimeout = TimeSpan.FromSeconds(5), ApplyTimeout = TimeSpan.FromSeconds(5), CommitCompletionTimeout = TimeSpan.FromSeconds(5),
        });
        applied.IsSuccess().Should().BeTrue(applied.Error?.Code + ":" + applied.Error?.Message);
        (await store.GetAsync(collection, RecordId.Create("seed"), OperationContext(BaseOperationKind.Get))).IsSuccess().Should().BeTrue();
    }

    private static CollectionDefinition IndexedCollection(BaseLogicalIndexDefinition[] indexes)
    {
        BaseScalarCodecAuthority codec = BaseGeneratedSchemaRegistration.ScalarCodec(BaseScalarKind.String);
        var constraints = new BaseScalarConstraintSet { MaximumUtf8Bytes = 64 };
        return new CollectionDefinition
        {
            Id = "items", Name = "items", Kind = BaseCollectionKinds.Document,
            SchemaMode = SchemaMode.Strict, UnknownFields = UnknownFieldPolicy.Reject,
            Fields = [new FieldDefinition
            {
                Id = "item.title", ApplicationName = "Title", WireName = "title", Type = BaseFieldTypes.String,
                Presence = BaseFieldPresence.Required, Nullability = BaseFieldNullability.NonNullable,
                ScalarKind = BaseScalarKind.String, ScalarCodec = codec, ScalarConstraints = constraints,
                ScalarConstraintChecksum = BaseGeneratedSchemaRegistration.ScalarConstraintChecksum(
                    "items", "item.title", BaseFieldPresence.Required, BaseFieldNullability.NonNullable, codec, constraints),
            }],
            Indexes = indexes,
        };
    }

    private static BaseLogicalIndexDefinition Index(bool unique, string? equalLiteral)
    {
        BaseIndexPredicateNode predicate = equalLiteral is null
            ? new BaseIndexPredicateNode { Id = BaseIndexPredicateId.Create("root"), Kind = BaseIndexPredicateNodeKind.True }
            : new BaseIndexPredicateNode
            {
                Id = BaseIndexPredicateId.Create("root"), Kind = BaseIndexPredicateNodeKind.Equal, FieldOrdinal = 0,
                Literal = new BaseCanonicalScalarLiteral
                {
                    Kind = BaseScalarKind.String,
                    Codec = BaseGeneratedSchemaRegistration.ScalarCodec(BaseScalarKind.String),
                    CanonicalBytes = System.Text.Encoding.UTF8.GetBytes(equalLiteral).ToImmutableArray(),
                },
            };
        return new BaseLogicalIndexDefinition
        {
            Id = BaseLogicalIndexId.Create("item.by-title"), Version = 1, CollectionId = "items", Unique = unique, StoreRequired = true,
            Parts = [new BaseLogicalIndexPart { FieldOrdinal = 0, Direction = BaseIndexSortDirection.Ascending, Collation = BaseIndexCollation.OrdinalBinary, NullOrder = BaseIndexNullOrder.MissingThenNullThenValue }],
            MembershipPredicate = new BaseIndexPredicateRegistry { Root = BaseIndexPredicateId.Create("root"), Nodes = [predicate], Checksum = default },
            Checksum = default,
        };
    }

    private static RecordPayload Payload(string title)
    {
        using JsonDocument document = JsonDocument.Parse($"{{\"title\":\"{title}\"}}");
        return new RecordPayload { Kind = RecordPayloadKind.FieldMap, Fields = document.RootElement.EnumerateObject().ToDictionary(static property => property.Name, static property => property.Value.Clone()) };
    }

    private static OperationContext OperationContext(BaseOperationKind kind) => new()
    {
        Operation = kind, CollectionId = "items", Now = DateTimeOffset.UnixEpoch,
    };

    private static string PhysicalTable(string collectionId) => "b_c_" + Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(collectionId)))[..32];
}
