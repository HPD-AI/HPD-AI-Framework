using HPD.AI.Platform;
using HPD.AI.Platform.Studio;
using HPD.Base;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Agent.Studio.Tests;

/// <summary>Verifies Agent Studio's frozen semantic and generated-client graph.</summary>
public sealed class AgentStudioModuleRegistryTests
{
    [Fact]
    public void Registry_is_agent_owned_and_uses_shared_studio_contracts()
    {
        StudioModuleRegistration module = AgentStudioModuleRegistry.Create(Snapshot());

        Assert.Equal("agents", module.Identity.ModuleId);
        Assert.Equal(
            ["agent.catalog", "agent.creation", "agent.workspace", "aiFunction.detail", "execution.detail",
             "harness.catalog", "harness.detail", "observability.events", "observability.metrics",
             "observability.overview", "provider.catalog", "session.catalog", "session.detail", "thread.detail",
             "trace.catalog", "trace.detail"],
            module.Pages.Select(static value => value.PageId));
        // Agents, the composition, and providers are read with the public agent client, not Studio operations.
        foreach (string pageId in new[] { "agent.catalog", "agent.creation", "agent.workspace", "harness.catalog",
                     "harness.detail", "aiFunction.detail" })
            Assert.Empty(module.Pages.Single(value => value.PageId == pageId).RequiredEndpointIds);
        Assert.Empty(module.Pages.Single(value => value.PageId == "agent.creation").Presentation.Sections
            .SelectMany(static value => value.CommandIds));
        Assert.Empty(module.Pages.Single(value => value.PageId == "agent.catalog").AcceptedResources);
        Assert.Equal(StudioResourceKind.Application,
            Assert.Single(module.Pages.Single(value => value.PageId == "agent.creation").AcceptedResources));
        Assert.Equal(
            [StudioResourceKind.Application, StudioResourceKind.Agent, StudioResourceKind.AgentSession, StudioResourceKind.AgentThread,
             StudioResourceKind.AgentExecution, StudioResourceKind.ToolHarness, StudioResourceKind.AgentTrace,
             StudioResourceKind.AiFunction],
            module.Resources.Select(static value => value.Kind));
        Assert.Equal(6, module.Links.Length);
        Assert.Equal(StudioFrameworkClientProtocol.FrameworkGeneratedContractV1, module.Clients.Single().Protocol);
        // The Providers page reads where each key comes from, and saves or deletes keys, through Studio.
        StudioPageRegistration providers = module.Pages.Single(value => value.PageId == "provider.catalog");
        Assert.Equal(["provider.credentials.list", "provider.models.list"], providers.RequiredEndpointIds.ToArray());
        Assert.Equal(["agent.provider.connection.make-default", "agent.provider.connection.rename",
                "agent.provider.connection.test", "agent.provider.key.delete", "agent.provider.key.save", "agent.provider.signin.begin",
                "agent.provider.signin.cancel", "agent.provider.signin.complete", "agent.provider.signin.poll",
                "agent.provider.signout"],
            providers.Presentation.Sections.SelectMany(static value => value.CommandIds));
        Assert.Equal(20, module.Commands.Length);
        // The shell gets fresh authentication only for destructive commands, so only they may require it.
        Assert.All(module.Commands, command => Assert.Equal(command.ActionClass >= StudioActionClass.Destructive,
            command.FreshAuthentication is not null));
        Assert.Equal(
            ["agent.client-tool.respond",
             "agent.execution.cancel", "agent.input.submit",
             "agent.permission.respond", "agent.provider.connection.make-default", "agent.provider.connection.rename",
             "agent.provider.connection.test", "agent.provider.key.delete", "agent.provider.key.save",
             "agent.provider.signin.begin", "agent.provider.signin.cancel", "agent.provider.signin.complete",
             "agent.provider.signin.poll", "agent.provider.signout",
             "agent.question.respond", "agent.session.create",
             "agent.session.delete", "agent.thread.create", "agent.thread.delete", "agent.thread.fork"],
            module.Commands.Select(static value => value.CommandId));
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.session.create").ActionClass);
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.input.submit").ActionClass);
        Assert.Equal(StudioActionClass.OperationalTransition,
            module.Commands.Single(value => value.CommandId == "agent.thread.fork").ActionClass);
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.permission.respond").ActionClass);
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.question.respond").ActionClass);
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.client-tool.respond").ActionClass);
        Assert.Equal(StudioActionClass.Destructive,
            module.Commands.Single(value => value.CommandId == "agent.session.delete").ActionClass);
        Assert.Equal(StudioActionClass.Destructive,
            module.Commands.Single(value => value.CommandId == "agent.thread.delete").ActionClass);
        Assert.Equal(StudioActionClass.OperationalTransition,
            module.Commands.Single(value => value.CommandId == "agent.provider.key.save").ActionClass);
        Assert.Equal(StudioActionClass.Destructive,
            module.Commands.Single(value => value.CommandId == "agent.provider.key.delete").ActionClass);
        // A runtime default changes which credential agents use; renaming and testing change nothing they use.
        Assert.Equal(StudioActionClass.OperationalTransition,
            module.Commands.Single(value => value.CommandId == "agent.provider.connection.make-default").ActionClass);
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.provider.connection.rename").ActionClass);
        Assert.Equal(StudioActionClass.Routine,
            module.Commands.Single(value => value.CommandId == "agent.provider.connection.test").ActionClass);
        Assert.Equal(module.Pages.Select(static value => value.PageId), module.Frontend.Components.Select(static value => value.PageId));

        using ServiceProvider runtimeServices = new ServiceCollection().BuildServiceProvider();
        StudioModuleRuntimeContribution runtime = new AgentStudioRuntimeContributionFactory(
            runtimeServices, new Inspection()).Create(module);
        Assert.Equal(49, runtime.Producers.Length);
        Assert.Contains(runtime.Methods, value =>
            value.RegisteredMethodId == "agent.studio.resolve.application" &&
            value.Kind == StudioMethodKind.Resolve);
        Assert.DoesNotContain(runtime.Methods, value =>
            value.RegisteredMethodId == "agent.studio.subscribe.thread.activity");
        Assert.Contains(runtime.Methods, value =>
            value.RegisteredMethodId == "agent.studio.subscribe.events" &&
            value.Kind == StudioMethodKind.InvalidationSubscribe);
    }

    [Fact]
    public void Extension_registers_the_typed_agent_module_and_asset()
    {
        var services = new ServiceCollection();
        services.AddHPDBase(ConfigureBase);
        services.AddHPDAIPlatform().AddAgentStudio();
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Equal("agents",
            provider.GetRequiredService<StudioEditionAssetCatalogProvider>().GetRequiredCatalog().Single().ModuleId);
    }

    [Fact]
    public void Missing_fixed_grant_rejects_registration()
    {
        var services = new ServiceCollection();
        services.AddHPDBase(builder => ConfigureBase(builder, "base.studio.bootstrap.read"));
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() =>
            AgentStudioModuleRegistry.Create(provider.GetRequiredService<HPDBaseStudioAuthoritySnapshot>()));
    }

    private static HPDBaseStudioAuthoritySnapshot Snapshot()
    {
        var services = new ServiceCollection();
        services.AddHPDBase(ConfigureBase);
        using ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<HPDBaseStudioAuthoritySnapshot>();
    }

    private static void ConfigureBase(HPDBaseBuilder builder) => ConfigureBase(builder, null);

    private static void ConfigureBase(HPDBaseBuilder builder, string? omit)
    {
        builder.ConfigureSchema(static options => options.ApplicationId = "sample.application");
        foreach (string id in new[]
                 {
                     "base.studio.action.discover", "base.studio.action.execute", "base.studio.action.preview",
                     "base.studio.bootstrap.read", "base.studio.resource.discover", "base.studio.resource.inspect",
                 }
                     .Where(value => value != omit))
            builder.AddStaticGrantAuthority(
                new BaseGrantAuthorityDefinition
                {
                    Id = id,
                    Version = 1,
                    OwningModuleId = "base",
                    SourceContractId = "base.studio.fixed-grant",
                    SourceContractVersion = 1,
                },
                new AccessGrant
                {
                    Id = id,
                    ApplicationId = "sample.application",
                    ModuleId = "base",
                    Audience = HPDBaseEndpointAudience.ControlPlane,
                    Subject = new AccessSubject { Kind = AccessSubjectKind.User, Id = "operator" },
                    Action = id,
                    Scope = new ResourceScope { Kind = ResourceScopeKind.Runtime },
                });
    }

    private sealed class Inspection : IAgentStudioInspectionAuthority
    {
        public ValueTask<StudioFrameworkSurfaceResponse?> ObserveAsync(
            string operationId, string relativePath, string query, string applicationId,
            System.Security.Claims.ClaimsPrincipal principal, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StudioFrameworkSurfaceResponse?>(null);

        public ValueTask<bool> ExistsAsync(StudioResourceIdentity resource, CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }
}
