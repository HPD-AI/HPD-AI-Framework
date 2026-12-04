using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Storage;

namespace HPD.Graph.Tests.Storage;

public sealed class GraphExecutionStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-graph-runs-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("memory")]
    [InlineData("json")]
    public async Task ExecutionsAreListedByOwner_AndClaimedOnce(string kind)
    {
        IGraphDefinitionStore first = kind == "memory" ? new InMemoryGraphDefinitionStore() : new JsonGraphDefinitionStore(_root);
        // A second JSON store over the same directory stands for another process.
        var second = kind == "memory" ? first : new JsonGraphDefinitionStore(_root);
        static GraphExecutionRecord Execution(string id, string owner) => new()
            { ExecutionId = id, GraphId = "g", OwnerKey = owner, Payload = "{}", StartedAt = DateTimeOffset.UtcNow };

        await first.SaveExecutionAsync(Execution("one", "a"));
        await first.SaveExecutionAsync(Execution("two", "b"));

        Assert.Equal(["one", "two"], (await second.ListExecutionsAsync()).Select(run => run.ExecutionId));
        Assert.Equal("two", Assert.Single(await second.ListExecutionsAsync("b")).ExecutionId);
        var claim = await first.TryClaimExecutionAsync("one");
        Assert.NotNull(claim);
        Assert.Null(await second.TryClaimExecutionAsync("one"));
        await claim.DisposeAsync();
        await using var again = await second.TryClaimExecutionAsync("one");
        Assert.NotNull(again);
        await second.DeleteExecutionAsync("one");
        Assert.Null(await first.LoadExecutionAsync("one"));
    }
}
