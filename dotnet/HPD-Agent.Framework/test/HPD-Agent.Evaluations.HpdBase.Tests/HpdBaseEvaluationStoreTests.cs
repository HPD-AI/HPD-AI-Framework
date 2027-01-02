// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent.Evaluations.HpdBase;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.StoreContract;
using HPD.Base;
using HPD.Base.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Evaluations.HpdBase.Tests;

public sealed class HpdBaseEvaluationStoreTests : EvaluationStoreContract
{
    protected override async Task WithStoreAsync(Func<IEvaluationStore, Task> test)
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            await test(provider.GetRequiredService<IEvaluationStore>());
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task WhatIsStored_IsThereAfterARestart()
    {
        string database = TemporaryDatabase();
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                IEvaluationStore store = first.GetRequiredService<IEvaluationStore>();
                await store.WriteRunAsync(Run());
                await store.WriteChecksAsync(EvaluationCheckRecord.Of(Run()));
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            IEvaluationStore again = restarted.GetRequiredService<IEvaluationStore>();
            (await All(again.GetRunsAsync(new() { Experiment = "nightly" }))).Should().ContainSingle().Which.Run.Turn!.OutputText.Should().Be("Yes.");
            (await again.GetPassRateAsync("safe")).Should().Be(1);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static async Task<ServiceProvider> CreateProviderAsync(string database)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHPDBase(builder => builder
            .AddHpdEvaluationStores()
            .ConfigureSchema(options =>
                options.PlanProtectionKey = Enumerable.Repeat((byte)0x72, 32).ToArray())
            .AddPolicyAuthority(
                new BasePolicyAuthorityDefinition
                {
                    Id = "hpd.agent.evaluations.tests.policy",
                    Version = 1,
                    OwningModuleId = "hpd.agent.evaluations",
                    EvaluatorContractId = "hpd.agent.evaluations.tests.policy-evaluator",
                    EvaluatorContractVersion = 1,
                    CompositionOrder = 0,
                },
                new AllowPolicyEvaluator())
            // The build machine's disk can stall for longer than the default five seconds: a commit then takes that long to
            // finish, and the other writers wait that long for their turn.
            .ConfigureRuntime(options =>
            {
                options.Mutations.CommitCompletionTimeout = TimeSpan.FromSeconds(60);
                options.Mutations.StoreAcquisitionTimeout = TimeSpan.FromSeconds(30);
            })
            .UseStore(SqliteStore.Configure(options =>
            {
                options.StoreId = "sqlite";
                options.DataSource = database;
                options.BusyTimeout = TimeSpan.FromSeconds(30);
            })));
        services.AddHpdBaseEvaluationStore();

        ServiceProvider provider = services.BuildServiceProvider();
        IBaseSchemaManager schemas = provider.GetRequiredService<IBaseSchemaManager>();
        OperationResult<BaseSchemaPlan> planned = await schemas.PlanAsync(
            new BaseSchemaPlanRequest { StoreId = "sqlite" });
        planned.IsSuccess().Should().BeTrue(planned.Error?.Code + ":" + planned.Error?.Message);
        OperationResult<BaseSchemaApplyResult> applied = await schemas.ApplyAsync(
            new BaseSchemaApplyRequest { ProtectedArtifact = planned.Value!.ProtectedArtifact });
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
            "hpd-evaluation-base-store-" + Guid.NewGuid().ToString("N") + ".db");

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
