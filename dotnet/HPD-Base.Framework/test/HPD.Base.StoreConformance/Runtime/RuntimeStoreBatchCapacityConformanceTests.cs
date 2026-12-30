using HPD.Base;

namespace HPD.Base.StoreConformance.Runtime;

/// <summary>What the batch capability advertises can be written, and what was written can be changed and removed.</summary>
public abstract class RuntimeStoreBatchCapacityConformanceTests<TFixture> : RuntimeStoreRegistrationConformanceTests<TFixture>
    where TFixture : IRuntimeStoreConformanceFixture, new()
{
    [Fact]
    public async Task ARecordNearTheAdvertisedPayloadCanBeCreatedReplacedAndDeletedWithOthers()
    {
        var runtime = Required<IBaseRecordRuntime>(await Fixture.CreateRuntimeServicesAsync());
        int size = checked((int)Capabilities.Batch!.MaxCanonicalPayloadBytes) - 65_536;
        string[] ids = ["large-0", "large-1", "large-2"];
        foreach (string id in ids)
            Assert.Equal(BaseRecordBatchOutcome.Committed, (await CommitAsync(runtime, Create(id, new string('a', size)))).Value?.Outcome);

        var replacement = await CommitAsync(runtime, new BaseRecordBatchItem
        {
            ItemId = "replace", CollectionId = Collection.Id, Kind = BaseRecordMutationKind.Replace,
            RecordId = RecordId.Create(ids[0]),
            Replace = new RecordReplaceRequest { Payload = RecordStoreConformanceData.Payload(("title", new string('b', size))) },
        });
        Assert.Equal(BaseRecordBatchOutcome.Committed, replacement.Value?.Outcome);
        var replaced = await runtime.GetAsync(
            Collection.Id, RecordId.Create(ids[0]), Principal, Operation(BaseOperationKind.Get, RecordId.Create(ids[0])));
        RecordStoreConformanceAssertions.HasField(replaced.Value!, "title", new string('b', size));

        Assert.Equal(BaseRecordBatchOutcome.Committed, (await CommitAsync(runtime, ids.Select(Delete).ToArray())).Value?.Outcome);
        foreach (string id in ids)
            await AssertMissingAsync(runtime, id);
    }

    [Fact]
    public async Task ABatchOverTheAdvertisedPayloadIsRefusedWhole()
    {
        var runtime = Required<IBaseRecordRuntime>(await Fixture.CreateRuntimeServicesAsync());
        string half = new('a', checked((int)(Capabilities.Batch!.MaxCanonicalPayloadBytes / 2)));

        var result = await CommitAsync(runtime, Create("over-0", half), Create("over-1", half));

        Assert.NotEqual(BaseRecordBatchOutcome.Committed, result.Value?.Outcome);
        await AssertMissingAsync(runtime, "over-0");
        await AssertMissingAsync(runtime, "over-1");
    }

    [Fact]
    public async Task ABatchTakesTheAdvertisedNumberOfOperationsAndNoMore()
    {
        var runtime = Required<IBaseRecordRuntime>(await Fixture.CreateRuntimeServicesAsync());
        int maximum = Capabilities.Batch!.MaxOperations;

        var full = await CommitAsync(runtime, Enumerable.Range(0, maximum).Select(index => Create($"full-{index}", "x")).ToArray());
        Assert.Equal(BaseRecordBatchOutcome.Committed, full.Value?.Outcome);
        var deleted = await CommitAsync(runtime, Enumerable.Range(0, maximum).Select(index => Delete($"full-{index}")).ToArray());
        Assert.Equal(BaseRecordBatchOutcome.Committed, deleted.Value?.Outcome);

        var over = await CommitAsync(runtime, Enumerable.Range(0, maximum + 1).Select(index => Create($"more-{index}", "x")).ToArray());
        Assert.NotEqual(BaseRecordBatchOutcome.Committed, over.Value?.Outcome);
        await AssertMissingAsync(runtime, "more-0");
    }

    private ValueTask<OperationResult<BaseRecordBatchResult>> CommitAsync(IBaseRecordRuntime runtime, params BaseRecordBatchItem[] items) =>
        runtime.BatchAsync(
            new BaseRecordBatchRequest { Mode = BaseRecordBatchExecutionMode.Atomic, Operations = [.. items] },
            Principal,
            Operation(BaseOperationKind.Batch));

    private BaseRecordBatchItem Create(string id, string title) => new()
    {
        ItemId = "create-" + id, CollectionId = Collection.Id, Kind = BaseRecordMutationKind.Create,
        Create = new RecordCreateRequest
        {
            RequestedId = RecordId.Create(id), Payload = RecordStoreConformanceData.Payload(("title", title)),
        },
    };

    private BaseRecordBatchItem Delete(string id) => new()
    {
        ItemId = "delete-" + id, CollectionId = Collection.Id, Kind = BaseRecordMutationKind.Delete,
        RecordId = RecordId.Create(id), Delete = new RecordDeleteRequest(),
    };

    private async Task AssertMissingAsync(IBaseRecordRuntime runtime, string id)
    {
        var found = await runtime.GetAsync(
            Collection.Id, RecordId.Create(id), Principal, Operation(BaseOperationKind.Get, RecordId.Create(id)));
        Assert.Equal(OperationStatus.NotFound, found.Status);
    }
}
