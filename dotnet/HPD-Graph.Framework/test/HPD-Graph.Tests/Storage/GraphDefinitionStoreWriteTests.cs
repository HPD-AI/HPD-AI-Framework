using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Storage;
using HPD.Graph.Core.Storage;
using HPD.Serialization;

namespace HPD.Graph.Tests.Storage;

public sealed class GraphDefinitionStoreWriteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-graph-store-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IGraphDefinitionStore Store(string kind) => kind switch
    {
        "memory" => new InMemoryGraphDefinitionStore(),
        "json" => new JsonGraphDefinitionStore(_root),
        _ => new JsonGraphDefinitionStore(_root, HpdConfigFormat.Yaml)
    };

    private static StoredGraph Graph(string version) => new()
    {
        GraphId = "g",
        Name = "g",
        GraphVersion = version,
        Config = new GraphConfig { GraphId = "g", Name = "g" }
    };

    [Theory]
    [InlineData("memory")]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task CreateTakesAnIdOnce_AndAConditionalSaveNeedsTheCurrentVersion(string kind)
    {
        var store = Store(kind);

        Assert.False(await store.SaveIfUnchangedAsync(Graph("v1"), "v0"));
        Assert.True(await store.CreateAsync(Graph("v1")));
        Assert.False(await store.CreateAsync(Graph("v9")));
        Assert.False(await store.SaveIfUnchangedAsync(Graph("v2"), "stale"));
        Assert.True(await store.SaveIfUnchangedAsync(Graph("v2"), "v1"));
        Assert.Equal("v2", (await store.LoadAsync("g"))!.GraphVersion);
        await store.DeleteAsync("g");
        Assert.True(await store.CreateAsync(Graph("v3")));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("json")]
    public async Task OnlyOneOfManyWritersWins(string kind)
    {
        // Two JSON stores over one directory stand for two processes.
        var first = Store(kind);
        var second = kind == "memory" ? first : Store(kind);

        var created = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => (i % 2 == 0 ? first : second).CreateAsync(Graph($"c{i}")))));
        var current = (await first.LoadAsync("g"))!.GraphVersion;
        var saved = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(
                () => (i % 2 == 0 ? first : second).SaveIfUnchangedAsync(Graph($"s{i}"), current))));

        Assert.Single(created, won => won);
        Assert.Single(saved, won => won);
    }

    [Fact]
    public async Task AFileInAnotherFormatIsReplaced_NotLeftBesideTheNewOne()
    {
        await new JsonGraphDefinitionStore(_root, HpdConfigFormat.Yaml).SaveAsync(Graph("yaml"));

        var store = new JsonGraphDefinitionStore(_root);
        Assert.False(await store.CreateAsync(Graph("json")));
        await store.SaveAsync(Graph("json"));

        Assert.Equal("json", Assert.Single(await store.ListAsync()).GraphVersion);
    }
}
