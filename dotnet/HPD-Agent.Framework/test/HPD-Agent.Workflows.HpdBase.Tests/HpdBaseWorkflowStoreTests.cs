using HPD.Agent.Workflows.HpdBase;
using HPD.Base;
using HPD.Base.Sqlite;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Workflows.HpdBase.Tests;

public sealed class HpdBaseWorkflowStoreTests
{
    [Fact]
    public async Task WorkflowStore_CreatesOnce_SavesOnlyUnchanged_AndSurvivesRestart()
    {
        string database = TemporaryDatabase();
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                var store = first.GetRequiredService<IGraphDefinitionStore>();
                (await store.CreateAsync(Graph("v1"))).Should().BeTrue();
                (await store.CreateAsync(Graph("other"))).Should().BeFalse();
                (await store.SaveIfUnchangedAsync(Graph("v2"), "stale")).Should().BeFalse();
                (await store.SaveIfUnchangedAsync(Graph("v2"), "v1")).Should().BeTrue();
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            var again = restarted.GetRequiredService<IGraphDefinitionStore>();

            again.PersistenceCapability.Should().Be(GraphStorePersistenceCapability.RestartDurable);
            StoredGraph loaded = (await again.LoadAsync("post"))!;
            loaded.GraphVersion.Should().Be("v2");
            loaded.Config.Nodes.Keys.Should().Equal("write");
            (await again.ListAsync()).Select(graph => graph.GraphId).Should().Equal("post");

            await again.DeleteAsync("post");
            await again.DeleteAsync("post");
            (await again.LoadAsync("post")).Should().BeNull();
            (await again.SaveIfUnchangedAsync(Graph("v3"), "v2")).Should().BeFalse();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static StoredGraph Graph(string version) => new()
    {
        GraphId = "post",
        Name = "post",
        GraphVersion = version,
        Config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: post
            name: post
            start: [write]
            nodes:
              write: { handler: agent, with: { agentId: writer } }
            """,
            HpdConfigFormat.Yaml)!,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static async Task<ServiceProvider> CreateProviderAsync(string database)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHPDBase(builder => builder
            .AddHpdWorkflowStore()
            .ConfigureSchema(options =>
                options.PlanProtectionKey = Enumerable.Repeat((byte)0x71, 32).ToArray())
            .AddPolicyAuthority(
                new BasePolicyAuthorityDefinition
                {
                    Id = "hpd.agent.workflows.tests.policy",
                    Version = 1,
                    OwningModuleId = "hpd.agent.stores",
                    EvaluatorContractId = "hpd.agent.workflows.tests.policy-evaluator",
                    EvaluatorContractVersion = 1,
                    CompositionOrder = 0,
                },
                new AllowPolicyEvaluator())
            .UseStore(SqliteStore.Configure(options =>
            {
                options.StoreId = "sqlite";
                options.DataSource = database;
            })));
        services.AddHpdBaseWorkflowStore();

        ServiceProvider provider = services.BuildServiceProvider();
        IBaseSchemaManager schemas = provider.GetRequiredService<IBaseSchemaManager>();
        OperationResult<BaseSchemaPlan> planned = await schemas.PlanAsync(
            new BaseSchemaPlanRequest { StoreId = "sqlite" });
        planned.IsSuccess().Should().BeTrue(planned.Error?.Code + ":" + planned.Error?.Message);
        BaseSchemaPlan plan = planned.Value!;

        OperationResult<BaseSchemaApplyResult> applied = await schemas.ApplyAsync(
            new BaseSchemaApplyRequest
            {
                ProtectedArtifact = plan.ProtectedArtifact,
            });
        applied.IsSuccess().Should().BeTrue(applied.Error?.Code + ":" + applied.Error?.Message);

        OperationResult<BaseApplicationReadiness> initialized =
            await provider.GetRequiredService<IHPDBaseApplication>().InitializeAsync();
        initialized.IsSuccess().Should().BeTrue(
            initialized.Error?.Code + ":" + initialized.Error?.Message);
        return provider;
    }

    private static string TemporaryDatabase() =>
        Path.Combine(
            Path.GetTempPath(),
            "hpd-agent-base-workflows-" + Guid.NewGuid().ToString("N") + ".db");

    private static void ClearDatabase(string database)
    {
        SqliteConnection.ClearAllPools();
        foreach (string candidate in new[]
                 {
                     database,
                     database + "-wal",
                     database + "-shm",
                 })
        {
            if (File.Exists(candidate))
                File.Delete(candidate);
        }
    }

    private sealed class AllowPolicyEvaluator : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(
            PolicyEvaluationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PolicyDecision
            {
                Effect = PolicyEffect.Allow,
                Outcome = PolicyOutcome.Allowed,
            });
        }
    }

}
