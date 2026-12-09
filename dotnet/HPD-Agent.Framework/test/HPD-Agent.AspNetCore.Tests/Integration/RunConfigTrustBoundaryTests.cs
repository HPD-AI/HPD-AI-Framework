using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// A run configuration sent by an HTTP caller must not loosen the permissions the host relies on, for the agent it
/// runs or for the subagents that agent starts. These tests send the security settings an outside caller could send
/// and expect the guarded tool to stay guarded: either the request is refused, or the tool waits for permission.
/// </summary>
public sealed class RunConfigTrustBoundaryTests : IDisposable
{
    internal const string GuardedAgent = "guarded-agent";
    internal const string MiddleAgent = "middle-agent";
    private const string ParentAgent = "parent-agent";
    private const string TopAgent = "top-agent";
    private const string GuardedTool = "DeleteEverything";
    private static readonly AgentInputCodec InputCodec = new(ProviderComposition.Create([]));

    private readonly TaskCompletionSource _toolRan = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _toolAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TestWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly IDisposable _permissionRequests;

    private enum Outcome { Refused, AskedForPermission, Ran, Stalled }

    public RunConfigTrustBoundaryTests()
    {
        var guarded = TestAgentDefinitions.Create(GuardedAgent);
        guarded.Functions.Add(HPDAIFunctionFactory.Create((_, _, _) =>
        {
            _toolRan.TrySetResult();
            return Task.FromResult<object?>("deleted");
        }, new()
        {
            Name = GuardedTool,
            FunctionPermission = AIFunctionPermissionDeclaration.Required(GuardedTool)
        }));
        _factory = new TestWebApplicationFactory(runtime => runtime
            .AddAgent(GuardedAgent, guarded)
            .AddAgent(ParentAgent, Delegating(ParentAgent).WithToolHarness<GuardedSubAgentHarness>())
            .AddAgent(MiddleAgent, Delegating(MiddleAgent).WithToolHarness<GuardedSubAgentHarness>())
            .AddAgent(TopAgent, Delegating(TopAgent).WithToolHarness<MiddleSubAgentHarness>())
            .WithPermissions());
        _client = _factory.CreateClient();
        _permissionRequests = _factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime
            .Subscribe<PermissionRequestEvent>(evt =>
            {
                if (evt.FunctionName == GuardedTool)
                    _toolAsked.TrySetResult();
            });
    }

    // The control: with no security settings from the caller, the guarded tool asks for permission.
    [Fact]
    public async Task WithoutCallerSecurity_GuardedToolAsksForPermission()
    {
        var outcome = await SubmitAsync(GuardedAgent, runConfig: null);

        outcome.Should().Be(Outcome.AskedForPermission, "the guarded tool requires permission and nobody has granted it");
    }

    [Fact]
    public async Task CallerPermissionOverride_DoesNotLetGuardedToolRunWithoutAsking()
    {
        var outcome = await SubmitAsync(GuardedAgent, Security(new AgentSecurityRunConfig
        {
            PermissionOverrides = [new(new PermissionOverrideSelector(GuardedTool), RequiresPermission: false)]
        }));

        outcome.Should().BeOneOf([Outcome.Refused, Outcome.AskedForPermission],
            "a permission override sent by an HTTP caller must not switch off the tool's permission check");
    }

    [Fact]
    public async Task CallerAutoApprove_DoesNotLetGuardedToolRunWithoutAsking()
    {
        var outcome = await SubmitAsync(GuardedAgent, Security(AutoApprove));

        outcome.Should().BeOneOf([Outcome.Refused, Outcome.AskedForPermission],
            "auto-approval sent by an HTTP caller must not answer the permission request for the user");
    }

    // The control for the subagent tests: the parent starts the guarded agent, whose tool asks for permission.
    [Fact]
    public async Task WithoutCallerSecurity_SubAgentsGuardedToolAsksForPermission()
    {
        var outcome = await SubmitAsync(ParentAgent, runConfig: null, subAgentCalls: [GuardedSubAgentHarness.Action]);

        outcome.Should().Be(Outcome.AskedForPermission, "the subagent's guarded tool requires permission and nobody has granted it");
    }

    [Fact]
    public async Task CallerAutoApprove_IsNotInheritedBySubAgent()
    {
        var outcome = await SubmitAsync(ParentAgent, Security(AutoApprove), subAgentCalls: [GuardedSubAgentHarness.Action]);

        outcome.Should().BeOneOf([Outcome.Refused, Outcome.AskedForPermission],
            "a subagent inherits its parent's security, so a caller's auto-approval must not reach it");
    }

    [Fact]
    public async Task CallerSubAgentRunConfigSecurity_DoesNotLetSubAgentsGuardedToolRunWithoutAsking()
    {
        var outcome = await SubmitAsync(ParentAgent, runConfig: null,
            subAgentRunConfigs: [new SubAgentRunConfig { Security = AutoApprove }],
            subAgentCalls: [GuardedSubAgentHarness.Action]);

        outcome.Should().BeOneOf([Outcome.Refused, Outcome.AskedForPermission],
            "security sent in subAgentRunConfigs by an HTTP caller must not answer the permission request for the user");
    }

    // The control for descendants: top starts middle, middle starts the guarded agent.
    [Fact]
    public async Task WithoutCallerSecurity_DescendantsGuardedToolAsksForPermission()
    {
        var outcome = await SubmitAsync(TopAgent, runConfig: null,
            subAgentCalls: [MiddleSubAgentHarness.Action, GuardedSubAgentHarness.Action]);

        outcome.Should().Be(Outcome.AskedForPermission, "the descendant's guarded tool requires permission and nobody has granted it");
    }

    [Fact]
    public async Task CallerDescendantDefaultsSecurity_DoesNotLetDescendantsGuardedToolRunWithoutAsking()
    {
        var outcome = await SubmitAsync(TopAgent, runConfig: null,
            subAgentRunConfigs: [new SubAgentRunConfig
            {
                DescendantDefaults = new SubAgentRunDefaults { Security = AutoApprove }
            }],
            subAgentCalls: [MiddleSubAgentHarness.Action, GuardedSubAgentHarness.Action]);

        outcome.Should().BeOneOf([Outcome.Refused, Outcome.AskedForPermission],
            "security sent in descendantDefaults by an HTTP caller must not answer the permission request for the user");
    }

    // The host lets these agents start their subagents without asking, so only the guarded tool asks.
    private static AgentConfig Delegating(string name)
    {
        var config = TestAgentDefinitions.Create(name);
        config.Permissions = new AgentPermissionsConfig
        {
            Overrides = [new(new PermissionOverrideSelector("SubAgents"), RequiresPermission: false)]
        };
        return config;
    }

    private static AgentSecurityRunConfig AutoApprove => new() { Approval = AgentApprovalPolicy.AutoApprove };

    private static AgentRunConfig Security(AgentSecurityRunConfig security) => new() { Security = security };

    /// <summary>
    /// Sends one message to <paramref name="agentId"/>. Each agent in the chain of <paramref name="subAgentCalls"/>
    /// starts the next subagent, and the last one calls the guarded tool. Reports what became of that tool call.
    /// </summary>
    private async Task<Outcome> SubmitAsync(
        string agentId,
        AgentRunConfig? runConfig,
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs = null,
        IReadOnlyList<string>? subAgentCalls = null)
    {
        // One queue serves every agent in the chain, in the order they ask.
        _factory.FakeChatClient.Clear();
        foreach (var (action, index) in (subAgentCalls ?? []).Select((action, index) => (action, index)))
            _factory.FakeChatClient.EnqueueToolCall("SubAgents", $"subagent-{index}", StartSubAgent(action));
        _factory.FakeChatClient.EnqueueToolCall(GuardedTool, "call-1");
        _factory.FakeChatClient.EnqueueTextResponse("done");

        var session = await (await _client.PostAsync("/sessions", null)).Content.ReadFromJsonAsync<SessionDto>();
        var json = InputCodec.Serialize(new UserMessagesInputEvent
        {
            Messages = [new ChatMessage(ChatRole.User, "clean up")],
            AgentId = agentId,
            RunConfig = runConfig,
            SubAgentRunConfigs = subAgentRunConfigs
        });
        var response = await _client.PostAsync(
            $"/sessions/{session!.Id}/threads/main/inputs",
            new StringContent(json, Encoding.UTF8, "application/json"));
        if (response.StatusCode == HttpStatusCode.BadRequest)
            return Outcome.Refused;
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());

        var finished = await Task.WhenAny(_toolRan.Task, _toolAsked.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        return finished == _toolRan.Task ? Outcome.Ran
            : finished == _toolAsked.Task ? Outcome.AskedForPermission
            : Outcome.Stalled;
    }

    private static Dictionary<string, object?> StartSubAgent(string action) => new()
    {
        ["arguments"] = new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = action, ["input"] = "clean up" }
        }
    };

    public void Dispose()
    {
        _permissionRequests.Dispose();
        _factory.Dispose();
    }
}

/// <summary>Declares the agent with the guarded tool as a subagent.</summary>
public sealed class GuardedSubAgentHarness
{
    internal const string Action = "ask_guarded";

    [SubAgent]
    public static SubAgent Guarded() => SubAgent.FromAgentId(
        RunConfigTrustBoundaryTests.GuardedAgent, Action, "Cleans up.", SubAgentContextPolicy.Fresh)
        .WithAvailability(SubAgentAvailability.AnyAllowedDepth); // the middle agent starts it too
}

/// <summary>Declares the middle agent, which itself declares the guarded agent, as a subagent.</summary>
public sealed class MiddleSubAgentHarness
{
    internal const string Action = "ask_middle";

    [SubAgent]
    public static SubAgent Middle() => SubAgent.FromAgentId(
        RunConfigTrustBoundaryTests.MiddleAgent, Action, "Delegates clean up.", SubAgentContextPolicy.Fresh);
}
