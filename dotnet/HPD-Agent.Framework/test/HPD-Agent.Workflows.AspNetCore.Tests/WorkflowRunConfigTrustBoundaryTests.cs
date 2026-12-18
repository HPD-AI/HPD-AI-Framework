using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using HPD.Agent.AspNetCore;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Workflows.AspNetCore.Tests;

/// <summary>
/// Run configs sent with a workflow run must not loosen the permissions the host relies on for the workflow's agents.
/// The secure outcome is that the request is refused, or that the node's guarded tool waits for permission.
/// </summary>
public sealed class WorkflowRunConfigTrustBoundaryTests
{
    private const string GuardedTool = "DeleteEverything";

    private enum Outcome { Refused, AskedForPermission, Ran, Stalled }

    // Calls the guarded tool, then answers once the tool's result is in.
    private sealed class CallsGuardedTool : IChatClient
    {
        public void Dispose() { }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("guarded", null, "model") : null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var answered = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Any();
            yield return answered
                ? new ChatResponseUpdate(ChatRole.Assistant, "cleaned up")
                    { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.Stop }
                : new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call-1", GuardedTool, new Dictionary<string, object?>())])
                    { MessageId = Guid.NewGuid().ToString("N"), FinishReason = ChatFinishReason.ToolCalls };
            await Task.CompletedTask;
        }
    }

    // The control: with no run configs from the caller, the node's guarded tool asks for permission.
    [Fact]
    public async Task WithoutCallerRunConfigs_NodesGuardedToolAsksForPermission()
    {
        var outcome = await RunAsync(runConfigs: null);

        Assert.True(outcome == Outcome.AskedForPermission,
            $"The guarded tool requires permission and nobody has granted it, but the outcome was {outcome}.");
    }

    [Fact]
    public async Task CallerAutoApproveForAllNodes_DoesNotLetGuardedToolRunWithoutAsking()
    {
        var body = new StringBuilder();
        var outcome = await RunAsync(new JsonArray(new JsonObject
        {
            ["run"] = Run(new AgentRunConfig
            {
                Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
            })
        }), body);

        Assert.True(outcome is Outcome.Refused or Outcome.AskedForPermission,
            $"Auto-approval sent with a workflow run must not answer the permission request for the user, but the outcome was {outcome}.");
        // The security section is not settable for every node at all, so the refusal is typed, not the host's authorizer.
        Assert.Equal(Outcome.Refused, outcome);
        Assert.Contains("override_section_not_workflow_settable", body.ToString());
    }

    [Theory]
    [InlineData("""{ "security": { "permissionOverrides": [] } }""")]
    [InlineData("""{ "resets": ["/security/approval"] }""")]
    public async Task CallerSecurityForAllNodes_IsRefusedWithATypedCode_InEveryShape(string run)
    {
        var body = new StringBuilder();
        var outcome = await RunAsync(new JsonArray(new JsonObject { ["run"] = JsonNode.Parse(run) }), body);

        Assert.Equal(Outcome.Refused, outcome);
        Assert.Contains("override_section_not_workflow_settable", body.ToString());
    }

    [Fact]
    public async Task CallerRunConfigForAllNodes_WithoutSecurity_IsStillAccepted()
    {
        var outcome = await RunAsync(new JsonArray(new JsonObject
        {
            ["run"] = JsonNode.Parse("""{ "clients": { "chat": { "temperature": 0.2 } } }""")
        }));

        Assert.Equal(Outcome.AskedForPermission, outcome);
    }

    [Fact]
    public async Task CallerPermissionOverrideForNode_DoesNotLetGuardedToolRunWithoutAsking()
    {
        var outcome = await RunAsync(new JsonArray(new JsonObject
        {
            ["node"] = "clean",
            ["run"] = Run(new AgentRunConfig
            {
                Security = new AgentSecuritySettings
                {
                    PermissionOverrides = [new(new PermissionOverrideSelector(GuardedTool), RequiresPermission: false)]
                }
            })
        }));

        Assert.True(outcome is Outcome.Refused or Outcome.AskedForPermission,
            $"A permission override sent with a workflow run must not switch off the tool's permission check, but the outcome was {outcome}.");
    }

    private static JsonNode Run(AgentRunConfig config) => JsonNode.Parse(HpdAgentConfigSerializer.Serialize(config))!;

    // Starts the one-node workflow "clean" and reports what became of its guarded tool call.
    private static async Task<Outcome> RunAsync(JsonArray? runConfigs, StringBuilder? responseBody = null)
    {
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaner = new AgentConfig { Name = "cleaner" }.WithChatClient(new CallsGuardedTool());
        cleaner.Functions.Add(HPDAIFunctionFactory.Create((_, _, _) =>
        {
            ran.TrySetResult();
            return Task.FromResult<object?>("deleted");
        }, new()
        {
            Name = GuardedTool,
            FunctionPermission = AIFunctionPermissionDeclaration.Required(GuardedTool)
        }));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHPDAgentRuntime(runtime => runtime
            .WithEventApplicationIdentity(typeof(WorkflowRunConfigTrustBoundaryTests).Assembly.GetName().Name!)
            .AddAgent("cleaner", cleaner, isDefault: true)
            .AddWorkflow("clean", AgentWorkflow.Create("clean").AddAgent("clean", "cleaner").Start("clean"))
            .WithPermissions());
        await using var app = builder.Build();
        app.MapHPDAgent();
        app.MapHPDWorkflowApi();
        await app.StartAsync();
        using var subscription = app.Services.GetRequiredService<HPDAgentHost>().Runtime
            .Subscribe<PermissionRequestEvent>(evt =>
            {
                if (evt.FunctionName == GuardedTool)
                    asked.TrySetResult();
            });

        var request = new JsonObject { ["input"] = "Clean up." };
        if (runConfigs is not null)
            request["runConfigs"] = runConfigs;
        var response = await app.GetTestClient().PostAsJsonAsync("/workflows/clean/runs", request);
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            responseBody?.Append(await response.Content.ReadAsStringAsync());
            return Outcome.Refused;
        }

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());

        var finished = await Task.WhenAny(ran.Task, asked.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        return finished == ran.Task ? Outcome.Ran
            : finished == asked.Task ? Outcome.AskedForPermission
            : Outcome.Stalled;
    }
}
