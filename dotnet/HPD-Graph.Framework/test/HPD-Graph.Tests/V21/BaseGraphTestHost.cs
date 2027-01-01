using FluentAssertions;
using HPD.Base;
using HPD.Base.Sqlite;
using HPD.Graph.Base;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Tests.V21;

/// <summary>
/// An HPD.Base application with Graph's persistence installed, in memory or in a SQLite file, and an allow-all policy.
/// </summary>
internal static class BaseGraphTestHost
{
    internal static readonly PrincipalContext System = new()
    {
        AuthenticationState = PrincipalAuthenticationState.System,
        SubjectKind = AccessSubjectKind.System,
        SubjectId = "graph-test",
    };

    private const string SqliteStoreId = "sqlite";

    internal static async Task<ServiceProvider> CreateAsync(
        Action<IServiceCollection>? services = null,
        Action<HPDBaseBuilder>? configure = null,
        TimeProvider? time = null,
        string? sqlite = null,
        Action<IServiceCollection>? decorate = null)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        if (time is not null)
            collection.AddSingleton(time);
        services?.Invoke(collection);
        collection.AddHPDBase(builder =>
        {
            builder.AddPolicyAuthority(
                new BasePolicyAuthorityDefinition
                {
                    Id = "hpd.graph.tests.policy",
                    Version = 1,
                    OwningModuleId = "hpd.graph",
                    EvaluatorContractId = "hpd.graph.tests.policy-evaluator",
                    EvaluatorContractVersion = 1,
                    CompositionOrder = 0,
                },
                new AllowPolicyEvaluator());
            foreach (string grant in Grants)
            {
                var source = new MirrorGrantSource();
                source.Registration = builder.AddGrantAuthority(
                    new BaseGrantAuthorityDefinition
                    {
                        Id = grant, Version = 1, OwningModuleId = "hpd.graph",
                        SourceContractId = "hpd.graph.tests.grants", SourceContractVersion = 1,
                    },
                    source);
            }
            builder.AddGraphPersistence();
            configure?.Invoke(builder);
            if (sqlite is not null)
            {
                builder.ConfigureSchema(options => options.PlanProtectionKey = Enumerable.Repeat((byte)7, 32).ToArray());
                builder.UseStore(SqliteStore.Configure(options =>
                {
                    options.StoreId = SqliteStoreId;
                    options.DataSource = sqlite;
                }));
            }
        });
        decorate?.Invoke(collection);
        ServiceProvider provider = collection.BuildServiceProvider();
        if (sqlite is not null)
        {
            // A new file has no tables yet; one that has them needs nothing.
            var schemas = provider.GetRequiredService<IBaseSchemaManager>();
            var plan = await schemas.PlanAsync(new BaseSchemaPlanRequest { StoreId = SqliteStoreId });
            plan.IsSuccess().Should().BeTrue(plan.Error?.Code + ":" + plan.Error?.Message);
            var applied = await schemas.ApplyAsync(new BaseSchemaApplyRequest { ProtectedArtifact = plan.Value!.ProtectedArtifact });
            applied.IsSuccess().Should().BeTrue(applied.Error?.Code + ":" + applied.Error?.Message);
        }
        OperationResult<BaseApplicationReadiness> initialized =
            await provider.GetRequiredService<IHPDBaseApplication>().InitializeAsync();
        initialized.IsSuccess().Should().BeTrue(initialized.Error?.Code + ":" + initialized.Error?.Message);
        return provider;
    }

    internal static BaseSession Session(IServiceProvider provider) =>
        provider.GetRequiredService<IBaseSessionFactory>().For(System);

    // The grants the tests' activations and Graph's continuation mutation need.
    private static readonly string[] Grants =
    [
        "graph.enqueue", "graph.observe", "graph.claim", "graph.execute", "graph.renew", "graph.complete",
        "graph.fail", "graph.yield", "graph.cancel", "graph.inspect", "graph.replay", "graph.migrate",
        "graph.reconcile", "graph.retry", "graph.dispose", "graph.remove", "graph.repair",
        "hpd.graph.continuation.schedule", "hpd.graph.continuation.source",
    ];

    // Grants exactly what is asked: one grant per registration, shaped to the principal and operation being evaluated,
    // at runtime scope and, for the continuation source grant, at collection scope.
    private sealed class MirrorGrantSource : IBaseGrantAuthoritySource
    {
        internal BaseInstalledGrantRegistration Registration { get; set; } = null!;

        public ValueTask EmitAsync(BaseGrantAuthorityEmissionContext context, CancellationToken cancellationToken = default)
        {
            bool source = Registration.Id == "hpd.graph.continuation.source";
            context.Emit(Registration, new AccessGrant
            {
                Id = Registration.Id,
                ApplicationId = context.Operation.ApplicationId,
                ModuleId = "hpd.graph",
                Audience = context.Operation.Audience,
                Subject = new AccessSubject
                {
                    Kind = context.Principal.SubjectKind,
                    Id = context.Principal.SubjectId,
                    TenantId = context.Principal.CurrentTenantId,
                },
                Action = source ? BaseGraphContinuationRecord.Collection.Id : context.Operation.CollectionId ?? Registration.Id,
                Scope = source
                    ? new ResourceScope
                    {
                        Kind = ResourceScopeKind.Collection, CollectionId = BaseGraphContinuationRecord.Collection.Id,
                        TenantId = context.Operation.TenantId, ProjectId = context.Operation.ProjectId,
                    }
                    : new ResourceScope
                    {
                        Kind = ResourceScopeKind.Runtime,
                        TenantId = context.Operation.TenantId, ProjectId = context.Operation.ProjectId,
                    },
            });
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AllowPolicyEvaluator : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(PolicyEvaluationRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new PolicyDecision
            {
                Effect = PolicyEffect.Allow,
                Outcome = PolicyOutcome.Allowed,
                Audit = new PolicyAuditInfo
                {
                    MatchedGrantIds = ["hpd.graph.continuation.schedule", "hpd.graph.continuation.source"],
                },
            });
    }
}
