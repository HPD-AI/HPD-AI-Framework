using HPD.Base.StoreConformance;
using HPD.Base.StoreConformance.Runtime;
using HPD.Base.Tests.InMemory.TestDoubles;
using HPD.Base;

namespace HPD.Base.Tests.InMemory.Conformance;

public sealed class InMemoryConformanceFixture :
    IConfigurableRuntimeStoreConformanceFixture,
    IRecordStoreConformanceSeeder,
    IStreamingRecordStoreConformanceExpectations
{
    private readonly HPDBaseInMemoryStoreOptions _options = new()
    {
        StoreId = "conformance-inmemory",
        DefaultPageSize = 100,
        MaxPageSize = 1_000,
        AllowClientRequestedIds = true,
        EnableStreamingCapability = true
    };

    public string ProviderName => "HPD.Base";

    public StoreCapabilityDescriptor Capabilities => new InMemoryRecordStore(_options).Capabilities;

    public bool ExpectsSnapshotStreams => true;

    public bool ExpectsEnumerationCancellation => true;

    public CollectionDefinition Collection => new()
    {
        Id = "conformance-items",
        Name = "conformance-items",
        Kind = BaseCollectionKinds.Document,
        SchemaMode = SchemaMode.Loose,
        UnknownFields = UnknownFieldPolicy.Preserve,
        MaximumPayloadBytes = 16_777_216,
        MutationMode = BaseCollectionMutationMode.Mutable
    };

    public OperationContext Operation(BaseOperationKind operation, RecordId? id = null) => new()
    {
        Operation = operation,
        CollectionId = Collection.Id,
        RecordId = id?.Value,
        Now = DateTimeOffset.UnixEpoch
    };

    public ValueTask<IRecordStore> CreateStoreAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IRecordStore>(new InMemoryRecordStore(_options));
    }

    public ValueTask ResetAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public ValueTask<IServiceProvider> CreateRuntimeServicesAsync(CancellationToken cancellationToken = default)
    {
        return CreateRuntimeServicesAsync(new RuntimeStoreConformanceOptions(), cancellationToken);
    }

    public ValueTask<IServiceProvider> CreateRuntimeServicesAsync(
        RuntimeStoreConformanceOptions options,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);

        var services = new ServiceCollection();
        services.AddLogging();
        IPolicyEvaluator policy = options.PolicyEvaluator ?? new ConformanceAllowPolicyEvaluator();

        if (options.EventPublisher is not null)
        {
            services.AddSingleton(options.EventPublisher);
            services.AddSingleton<IBaseEventPublisher>(options.EventPublisher);
        }

        services.AddHPDBaseRuntime()
            .UsePolicyAuthority("inmemory-conformance", PolicyDefinition(), policy)
            .AddHPDBaseInMemoryStore(options =>
            {
                options.StoreId = _options.StoreId;
                options.DefaultPageSize = _options.DefaultPageSize;
                options.MaxPageSize = _options.MaxPageSize;
                options.AllowClientRequestedIds = _options.AllowClientRequestedIds;
                options.EnableStreamingCapability = _options.EnableStreamingCapability;
                options.CollectionIds = [Collection.Id];
                options.Collections = [Collection];
            });

        var provider = services.BuildServiceProvider();
        if (options.StoreOverride is null)
        {
            provider.GetRequiredService<IRecordStoreRegistry>().AddHPDBaseInMemoryStore(provider);
        }
        else
        {
            provider.GetRequiredService<IRecordStoreRegistry>().Add(new RecordStoreRegistration
            {
                StoreId = _options.StoreId,
                Store = options.StoreOverride,
                CollectionIds = [Collection.Id]
            });
        }

        provider.GetRequiredService<IBaseDescriptorRegistry>().RebuildAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
        return ValueTask.FromResult<IServiceProvider>(provider);
    }

    private static BasePolicyAuthorityDefinition PolicyDefinition() => new()
    {
        Id = "inmemory-conformance.policy", Version = 1,
        OwningModuleId = "inmemory-conformance",
        EvaluatorContractId = "inmemory-conformance.policy-evaluator",
        EvaluatorContractVersion = 1, CompositionOrder = 0,
    };

    public async ValueTask<RecordEnvelope> CreateRecordAsync(
        IRecordStore store,
        CollectionDefinition collection,
        string id,
        params (string Field, JsonElement Value)[] fields)
    {
        var request = new RecordCreateRequest
        {
            RequestedId = RecordId.Create(id),
            Payload = new RecordPayload
            {
                Kind = RecordPayloadKind.FieldMap,
                Fields = fields.ToDictionary(field => field.Field, field => field.Value.Clone(), StringComparer.Ordinal)
            }
        };

        var result = await InMemoryMutationTestDriver.CreateAsync(
            (IRecordMutationStore)store,
            collection,
            request,
            Operation(BaseOperationKind.Create, RecordId.Create(id)));
        result.Status.Should().Be(OperationStatus.Created);
        return result.Value!;
    }
}
