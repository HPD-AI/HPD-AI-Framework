using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using HPD.AI.Platform.Studio;
using HPD.Base;

namespace HPD.Agent.Studio;

/// <summary>Owns Agent Studio's immutable page, resource, and generated-client graph.</summary>
public static class AgentStudioModuleRegistry
{
    private const string ClientId = "agent.control-plane";
    private static readonly StudioSha256 RuntimeAbi = Digest("agent.studio.generated-client-runtime-abi.v1");
    private static readonly StudioSha256 ClientContract = Digest("agent.studio.generated-control-plane-contract.v1");
    private static readonly StudioSha256 ComponentAbi = StudioSha256.FromDigest(
        Convert.FromHexString("9b256fa00bf2b97c3d4ee8c50a89cb476c6ff3de30c8181eb001df867c1b09dd"));
    internal static readonly StudioSha256 OperationInventory =
        StudioFrameworkSurfaceOperation.ComputeInventoryChecksum("agent.control-plane.v1", AgentStudioEndpointSurface.CreateOperations());

    private static readonly ImmutableArray<PageSpec> Pages =
    [
        // Agents, their definitions, the composition, and providers are read with the public agent client.
        new("agent.catalog", "operations/agents", StudioPageKind.Overview, ["catalog", "attention"], []),
        new("agent.creation", "operations/agent-creation", StudioPageKind.Action,
            ["identity", "model", "runtime", "capabilities", "review"], []),
        new("agent.workspace", "operations/agents/:resource", StudioPageKind.Action, ["threads", "chat", "execution"], []),
        new("harness.catalog", "operations/harnesses", StudioPageKind.ResourceList, ["harnesses"], []),
        new("harness.detail", "operations/harnesses/:resource", StudioPageKind.ResourceDetail, ["contents", "configuration", "dependencies"], []),
        new("aiFunction.detail", "operations/agent-functions/:resource", StudioPageKind.ResourceDetail, ["summary", "schema", "policy", "activity"], []),
        new("provider.catalog", "operations/providers", StudioPageKind.ResourceList, ["providers"], ["provider.credentials.list", "provider.models.list"]),
        new("session.catalog", "operations/sessions", StudioPageKind.Collection, ["sessions"], ["session.list"]),
        new("session.detail", "operations/sessions/:resource", StudioPageKind.ResourceDetail, ["summary", "threads", "executions"], ["session.get", "thread.list"]),
        new("thread.detail", "operations/agent-threads/:resource", StudioPageKind.ResourceDetail, ["summary", "messages", "executions"], ["thread.get", "execution.list"]),
        new("execution.detail", "operations/agent-executions/:resource", StudioPageKind.Timeline, ["summary", "timeline", "evidence"], ["execution.get"]),
        new("observability.overview", "operations/observability", StudioPageKind.QueryTool, ["overview", "attention"], ["observability.summary"]),
        new("observability.metrics", "operations/observability/metrics", StudioPageKind.QueryTool, ["measures", "breakdowns", "capabilities"], ["metrics.query"]),
        new("observability.events", "operations/observability/events", StudioPageKind.QueryTool, ["events", "filters", "capabilities"], ["event.get", "events.list"]),
        new("trace.catalog", "operations/observability/traces", StudioPageKind.Collection, ["traces", "attention"], ["trace.list"]),
        new("trace.detail", "operations/observability/traces/:resource", StudioPageKind.Timeline, ["summary", "messages", "spans", "payload"], ["trace.get"]),
    ];

    /// <summary>Creates the authorization-neutral trusted edition asset.</summary>
    public static StudioEditionModuleAssetContribution CreateEditionAssetContribution()
    {
        StudioFrontendExport frontend = Frontend();
        return StudioEditionModuleAssetContribution.Create("agents", 1, frontend.FrontendAbiChecksum, Asset());
    }

    /// <summary>Creates Agent Studio against finalized BASE application authority.</summary>
    public static StudioModuleRegistration Create(HPDBaseStudioAuthoritySnapshot authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        StudioGrantRequirement bootstrap = Grant(authority, "base.studio.bootstrap.read");
        StudioGrantRequirement discover = Grant(authority, "base.studio.resource.discover");
        StudioGrantRequirement inspect = Grant(authority, "base.studio.resource.inspect");
        StudioGrantRequirement actionDiscover = Grant(authority, "base.studio.action.discover", false);
        StudioGrantRequirement actionPreview = Grant(authority, "base.studio.action.preview");
        StudioGrantRequirement actionExecute = Grant(authority, "base.studio.action.execute");
        StudioPageRegistration[] pages = Pages.Select(spec => Page(spec, bootstrap, inspect))
            .OrderBy(static value => value.PageId, StringComparer.Ordinal).ToArray();
        StudioCommandRegistration[] experimentCommands =
        [
            ExperimentCommand(AgentStudioExperimentContracts.CreateSession, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.CreateThread, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.ForkThread, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.PermissionRespond, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.QuestionRespond, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.ClientToolRespond, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.SubmitInput, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.CancelExecution, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect),
        ];
        StudioCommandRegistration[] lifecycleCommands =
        [
            LifecycleCommand(AgentStudioExperimentContracts.DeleteSession, StudioActionClass.Destructive,
                actionDiscover, actionExecute, actionPreview, inspect, "confirm.session.delete", "impact.session.delete"),
            LifecycleCommand(AgentStudioExperimentContracts.DeleteThread, StudioActionClass.Destructive,
                actionDiscover, actionExecute, actionPreview, inspect, "confirm.thread.delete", "impact.thread.delete"),
            LifecycleCommand(AgentStudioExperimentContracts.SaveProviderKey, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect,
                AgentStudioProviderKeyCommandProducer.SaveConfirmationId, AgentStudioProviderKeyCommandProducer.SaveImpactId),
            LifecycleCommand(AgentStudioExperimentContracts.DeleteProviderKey, StudioActionClass.Destructive,
                actionDiscover, actionExecute, actionPreview, inspect,
                AgentStudioProviderKeyCommandProducer.DeleteConfirmationId, AgentStudioProviderKeyCommandProducer.DeleteImpactId),
            LifecycleCommand(AgentStudioExperimentContracts.BeginSignIn, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect,
                AgentStudioProviderSignInCommandProducer.BeginConfirmationId, AgentStudioProviderSignInCommandProducer.BeginImpactId),
            LifecycleCommand(AgentStudioExperimentContracts.SignOut, StudioActionClass.Destructive,
                actionDiscover, actionExecute, actionPreview, inspect,
                AgentStudioProviderSignInCommandProducer.SignOutConfirmationId, AgentStudioProviderSignInCommandProducer.SignOutImpactId),
            // These act only on a sign-in the acknowledged begin command started.
            ExperimentCommand(AgentStudioExperimentContracts.CompleteSignIn, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.PollSignIn, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.CancelSignIn, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            // Renaming and testing change nothing agents use; a runtime default can be set back.
            ExperimentCommand(AgentStudioExperimentContracts.RenameConnection, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.MakeDefaultConnection, StudioActionClass.OperationalTransition,
                actionDiscover, actionExecute, actionPreview, inspect),
            ExperimentCommand(AgentStudioExperimentContracts.TestConnection, StudioActionClass.Routine,
                actionDiscover, actionExecute, actionPreview, inspect),
        ];
        StudioCommandRegistration[] commands = experimentCommands
            .Concat(lifecycleCommands)
            .OrderBy(static value => value.CommandId, StringComparer.Ordinal)
            .ToArray();
        StudioResourceRegistration[] resources =
        [
            Resource(StudioResourceKind.Application, "agent.studio.resolve.application",
                "agent.studio.resource.application", discover, inspect),
            Resource(StudioResourceKind.Agent, "agent.studio.resolve.agent", "agent.studio.resource.agent", discover, inspect),
            Resource(StudioResourceKind.AgentSession, "agent.studio.resolve.session", "agent.studio.resource.session", discover, inspect),
            Resource(StudioResourceKind.AgentThread, "agent.studio.resolve.thread", "agent.studio.resource.thread", discover, inspect),
            Resource(StudioResourceKind.AgentExecution, "agent.studio.resolve.execution", "agent.studio.resource.execution", discover, inspect),
            Resource(StudioResourceKind.ToolHarness, "agent.studio.resolve.harness", "agent.studio.resource.harness", discover, inspect),
            Resource(StudioResourceKind.AgentTrace, "agent.studio.resolve.trace", "agent.studio.resource.trace", discover, inspect),
            Resource(StudioResourceKind.AiFunction, "agent.studio.resolve.function", "agent.studio.resource.function", discover, inspect),
        ];
        StudioLinkRegistration[] links =
        [
            StudioLinkRegistration.Create(StudioResourceKind.Agent, StudioResourceKind.AgentSession, StudioLinkRelation.Owns, "agent.studio.link.agent.sessions"),
            StudioLinkRegistration.Create(StudioResourceKind.Agent, StudioResourceKind.ToolHarness, StudioLinkRelation.Owns, "agent.studio.link.agent.harnesses"),
            StudioLinkRegistration.Create(StudioResourceKind.ToolHarness, StudioResourceKind.AiFunction, StudioLinkRelation.Owns, "agent.studio.link.harness.functions"),
            StudioLinkRegistration.Create(StudioResourceKind.AgentSession, StudioResourceKind.AgentThread, StudioLinkRelation.Owns, "agent.studio.link.session.threads"),
            StudioLinkRegistration.Create(StudioResourceKind.AgentThread, StudioResourceKind.AgentExecution, StudioLinkRelation.Owns, "agent.studio.link.thread.executions"),
            StudioLinkRegistration.Create(StudioResourceKind.AgentTrace, StudioResourceKind.AgentThread, StudioLinkRelation.ProducedBy, "agent.studio.link.trace.thread"),
        ];
        links = [.. links
            .OrderBy(static value => (byte)value.SourceKind)
            .ThenBy(static value => (byte)value.Relation)
            .ThenBy(static value => (byte)value.TargetKind)
            .ThenBy(static value => value.ResolverId, StringComparer.Ordinal)];
        return StudioModuleRegistration.CreateFramework("agents", 1, authority.ApplicationId, "agent", "studio.module.agents",
            Asset(), Frontend(), pages, [], resources, commands, links,
            [Client(pages.Select(static value => value.PageId))],
            [bootstrap], StudioModuleLimits.Create(17, 1, 32, 20, 16, 2));
    }

    private static StudioPageRegistration Page(PageSpec spec, StudioGrantRequirement bootstrap, StudioGrantRequirement inspect)
    {
        StudioSectionRegistration[] sections = spec.Sections.Select((id, index) =>
        {
            string[] commandIds = spec.Id switch
            {
                "agent.workspace" when index == 1 =>
                [
                    AgentStudioExperimentContracts.ClientToolRespond,
                    AgentStudioExperimentContracts.CancelExecution,
                    AgentStudioExperimentContracts.SubmitInput,
                    AgentStudioExperimentContracts.PermissionRespond,
                    AgentStudioExperimentContracts.QuestionRespond,
                    AgentStudioExperimentContracts.CreateSession,
                    AgentStudioExperimentContracts.CreateThread,
                    AgentStudioExperimentContracts.ForkThread,
                ],
                "session.detail" when index == spec.Sections.Length - 1 =>
                    [AgentStudioExperimentContracts.DeleteSession],
                "thread.detail" when index == spec.Sections.Length - 1 =>
                    [AgentStudioExperimentContracts.DeleteThread],
                "provider.catalog" =>
                [
                    AgentStudioExperimentContracts.MakeDefaultConnection,
                    AgentStudioExperimentContracts.RenameConnection,
                    AgentStudioExperimentContracts.TestConnection,
                    AgentStudioExperimentContracts.DeleteProviderKey,
                    AgentStudioExperimentContracts.SaveProviderKey,
                    AgentStudioExperimentContracts.BeginSignIn,
                    AgentStudioExperimentContracts.CancelSignIn,
                    AgentStudioExperimentContracts.CompleteSignIn,
                    AgentStudioExperimentContracts.PollSignIn,
                    AgentStudioExperimentContracts.SignOut,
                ],
                _ => [],
            };
            return StudioSectionRegistration.Create(
                id, "studio.section." + id, index,
                index == 0
                    ? StudioSectionKind.Summary
                    : spec.Kind is StudioPageKind.Timeline
                        ? StudioSectionKind.History
                        : StudioSectionKind.Configuration,
                [], commandIds);
        }).ToArray();
        StudioResourceKind[] accepted = spec.Id switch
        {
            "agent.creation" or "provider.catalog" => [StudioResourceKind.Application],
            "agent.workspace" => [StudioResourceKind.Agent],
            "harness.detail" => [StudioResourceKind.ToolHarness],
            "aiFunction.detail" => [StudioResourceKind.AiFunction],
            "session.detail" => [StudioResourceKind.AgentSession],
            "thread.detail" => [StudioResourceKind.AgentThread],
            "execution.detail" => [StudioResourceKind.AgentExecution],
            "trace.detail" => [StudioResourceKind.AgentTrace],
            _ => [],
        };
        StudioPagePresentationRegistration presentation = StudioPagePresentationRegistration.Create(
            spec.Id, 1, StudioNavigationRole.Contextual,
            spec.Kind switch
            {
                StudioPageKind.Timeline => StudioWorkspaceKind.Timeline,
                StudioPageKind.QueryTool => StudioWorkspaceKind.QueryTool,
                _ => StudioWorkspaceKind.Detail,
            }, sections, null, null, StudioDraftRetentionClass.None);
        return StudioPageRegistration.Create(spec.Id, 1, StudioArea.Operations, "studio.page." + spec.Id, Route(spec), spec.Kind,
            presentation, accepted, spec.Endpoints.Order(StringComparer.Ordinal),
            accepted.Length == 0 ? [bootstrap] : [inspect], StudioDisclosureClass.ProtectedValue);
    }

    private static StudioResourceRegistration Resource(StudioResourceKind kind, string resolver, string endpoint,
        StudioGrantRequirement discover, StudioGrantRequirement inspect) =>
        StudioResourceRegistration.Create(kind, resolver, [endpoint], [discover, inspect], StudioDisclosureClass.ProtectedValue);

    private static StudioCommandRegistration ExperimentCommand(string commandId, StudioActionClass actionClass,
        StudioGrantRequirement discover, StudioGrantRequirement execute, StudioGrantRequirement preview,
        StudioGrantRequirement inspect)
    {
        StudioNamedTypeContract input = AgentStudioExperimentContracts.Input(commandId);
        StudioNamedTypeContract result = AgentStudioExperimentContracts.Result(commandId);
        return StudioCommandRegistration.Create(commandId, 1, commandId,
            input.TypeId, input.NodeChecksum, result.TypeId, result.NodeChecksum,
            actionClass, [discover, execute, preview, inspect],
            65_536, 1_048_576, null, []);
    }

    private static StudioCommandRegistration LifecycleCommand(string commandId, StudioActionClass actionClass,
        StudioGrantRequirement discover, StudioGrantRequirement execute, StudioGrantRequirement preview,
        StudioGrantRequirement inspect, string purposeId, string impactId)
    {
        StudioNamedTypeContract input = AgentStudioExperimentContracts.Input(commandId);
        StudioNamedTypeContract result = AgentStudioExperimentContracts.Result(commandId);
        // The shell gets fresh authentication only for destructive commands, so only they require it.
        return StudioCommandRegistration.Create(commandId, 1, commandId,
            input.TypeId, input.NodeChecksum, result.TypeId, result.NodeChecksum,
            actionClass, [discover, execute, preview, inspect],
            65_536, 1_048_576, actionClass >= StudioActionClass.Destructive ? StudioFreshAuthenticationClass.MultiFactor : null,
            [StudioCommandAcknowledgementRequirement.Create(purposeId, impactId)]);
    }

    private static StudioFrameworkClientRegistration Client(IEnumerable<string> pages) =>
        StudioFrameworkClientRegistration.Create(ClientId, 1, StudioContractNecessity.Required,
            StudioFrameworkClientProtocol.FrameworkGeneratedContractV1, RuntimeAbi, ClientContract, OperationInventory,
            "agent.control-plane.v1", StudioFrameworkClientTransportClass.SameOriginShellAuthenticated,
            pages, StudioFrameworkClientLimits.Create(32, 1_048_576, 8_388_608, 8,
                TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));

    private static StudioFrontendExport Frontend() => StudioFrontendExport.Create("agents", 1,
        [StudioFrontendClientSlot.Create(ClientId, 1, StudioFrameworkClientProtocol.FrameworkGeneratedContractV1,
            RuntimeAbi, ClientContract, OperationInventory, "agent.control-plane.v1",
            StudioFrameworkClientTransportClass.SameOriginShellAuthenticated,
            Pages.Select(static value => value.Id).Order(StringComparer.Ordinal), ClientLimits())],
        Pages.Select(static value => StudioPageComponentBinding.Create(value.Id, "component." + value.Id, ComponentAbi))
            .OrderBy(static value => value.PageId, StringComparer.Ordinal));

    private static StudioFrameworkClientLimits ClientLimits() => StudioFrameworkClientLimits.Create(
        32, 1_048_576, 8_388_608, 8, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));

    private static StudioRouteTemplate Route(PageSpec spec) => StudioRouteTemplate.Create(
        spec.Id + ".route", spec.Route.Split('/').Select(static value => value.StartsWith(':')
            ? StudioRouteSegment.Parameter(value[1..], value == ":resource"
                ? StudioRouteCodec.StudioResourceIdentity
                : StudioRouteCodec.Identifier)
            : StudioRouteSegment.Literal(value)),
        RouteQuery(spec.Id));

    private static IEnumerable<StudioQueryParameter> RouteQuery(string pageId) => pageId switch
    {
        "trace.catalog" =>
            [
                StudioQueryParameter.Create("after", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("agentId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("before", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("limit", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("offset", StudioRouteCodec.NonnegativeLong, false),
                StudioQueryParameter.Create("sessionId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("state", StudioRouteCodec.RegisteredEnum, false,
                    ["cancelled", "completed", "failed", "running"]),
                StudioQueryParameter.Create("threadId", StudioRouteCodec.Identifier, false),
            ],
        "observability.events" =>
            [
                StudioQueryParameter.Create("after", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("agentId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("before", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("errors", StudioRouteCodec.RegisteredEnum, false, ["true"]),
                StudioQueryParameter.Create("limit", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("offset", StudioRouteCodec.NonnegativeLong, false),
                StudioQueryParameter.Create("sessionId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("spanId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("threadId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("traceId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("type", StudioRouteCodec.Identifier, false),
            ],
        "observability.metrics" =>
            [
                StudioQueryParameter.Create("after", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("agentId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("before", StudioRouteCodec.PositiveLong, false),
                StudioQueryParameter.Create("sessionId", StudioRouteCodec.Identifier, false),
                StudioQueryParameter.Create("state", StudioRouteCodec.RegisteredEnum, false,
                    ["cancelled", "completed", "failed", "running"]),
                StudioQueryParameter.Create("threadId", StudioRouteCodec.Identifier, false),
            ],
        _ => []
    };

    private static StudioGrantRequirement Grant(
        HPDBaseStudioAuthoritySnapshot authority, string id, bool requiresUnderlying = true)
    {
        HPDBaseStudioGrantAuthority registration = authority.Grants.SingleOrDefault(value => value.Id == id && value.Version == 1)
            ?? throw new InvalidOperationException("agent.studio.requiredGrantMissing");
        AccessGrant grant = registration.GetStaticGrant() ?? throw new InvalidOperationException("agent.studio.requiredGrantDynamic");
        if (grant.Audience != HPDBaseEndpointAudience.ControlPlane || grant.Effect != GrantEffect.Allow || grant.Action != id ||
            grant.ApplicationId != authority.ApplicationId || grant.ModuleId != "base")
            throw new InvalidOperationException("agent.studio.requiredGrantInvalid");
        return StudioGrantRequirement.Create(id, 1, StudioSha256.FromDigest(registration.GetChecksum()), id,
            "control-plane", grant.Subject.Kind.ToString().ToLowerInvariant(), authority.ApplicationId, "base", null,
            StudioProtectedScopeRule.Application, requiresUnderlying);
    }

    // The entry and its lazy chunks (Mermaid's diagrams) share a folder named by the entry's digest:
    // relative imports resolve, and a rebuild gets new URLs past the immutable cache.
    private static StudioAssetManifest Asset()
    {
        const string prefix = "HPD.Agent.Studio.Assets.";
        System.Reflection.Assembly assembly = typeof(AgentStudioModuleRegistry).Assembly;
        Dictionary<string, byte[]> files = assembly.GetManifestResourceNames()
            .Where(static name => name.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(static name => name[prefix.Length..], name =>
            {
                using Stream stream = assembly.GetManifestResourceStream(name)!;
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                return bytes.ToArray();
            }, StringComparer.Ordinal);
        if (!files.TryGetValue("agent.js", out byte[]? entry))
            throw new InvalidOperationException("agent.studio.assetMissing");
        string folder = "agent/" + Convert.ToHexString(SHA256.HashData(entry)).ToLowerInvariant() + "/";
        return StudioAssetManifest.Create(folder + "agent.js", StudioModuleNecessity.Required, StudioShellContract.Current,
            files.OrderBy(static file => file.Key, StringComparer.Ordinal).Select(file => StudioAssetSource.Create(
                folder + file.Key, StudioAssetMediaType.JavaScriptModule, file.Value)));
    }

    private static StudioSha256 Digest(string value) =>
        StudioSha256.FromDigest(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record PageSpec(string Id, string Route, StudioPageKind Kind, string[] Sections, string[] Endpoints);
}
