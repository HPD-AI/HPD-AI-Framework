using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Xunit;
using FluentAssertions;
using HPD.Agent.Providers;
using HPD.Agent;
namespace HPD.Agent.Tests.Phase0_Characterization;

/// <summary>
/// Phase 0: Permission System Characterization Tests
///
/// These tests capture the CURRENT behavior of the permission system before refactoring.
/// They verify that permission requests, approvals, and denials work as expected.
/// </summary>
public class PermissionTests : AgentTestBase
{
    /// <summary>
    /// Helper to create agent with permission filtering enabled.
    /// </summary>
    private AgentRuntime CreateAgentWithPermissions(FakeChatClient client, params AIFunction[] tools)
    {
        var config = DefaultConfig();
        config.UpdateChatClientConfig(c => c with { Provider = new HPD.Agent.Providers.ProviderReference { Key = "test" } });
        config.UpdateChatClientConfig(c => c with { ModelName = "test-model" });
        config.UpdateChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat") });
        var builder = config;
        var builderRuntime = new AgentRuntimeBuilder().WithProviderRegistry(new TestProviderRegistry(client));
        builder.Functions.AddRange(tools);
        builderRuntime.WithEventComposition(TestEventApplication.Composition).WithSessionStore(new InMemorySessionStore(TestEventApplication.Codec)).WithPermissions();
        return builderRuntime.AddAgent(builder.Name, builder).BuildAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    private static async IAsyncEnumerable<AgentEvent> RunWithJournal(
        AgentRuntime agent, IEnumerable<ChatMessage> messages,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var sessionId = (await agent.CreateSessionAsync(cancellationToken: cancellationToken)).SessionId;
        var result = await agent.RunAsync(string.Join("\n", messages.Select(message => message.Text)),
            sessionId, cancellationToken: cancellationToken);
        foreach (var item in result.Events) yield return item;
    }

    /// <summary>
    /// Test 1: Permission denied blocks tool execution.
    /// Verifies that when permission is denied, the tool is not executed and agent receives denial message.
    /// </summary>
    [Fact]
    public async Task PermissionDenied_InterruptsBeforeToolExecution()
    {
        // Arrange
        var fakeLLM = new FakeChatClient();

        // LLM requests a tool that requires permission
        fakeLLM.EnqueueToolCall(
            functionName: "SensitiveTool",
            callId: "call_1",
            args: new Dictionary<string, object?> { ["action"] = "delete" });

        // LLM responds after permission denial
        fakeLLM.EnqueueTextResponse("I understand the permission was denied.");

        // Create a tool that requires permission using HPDAIFunctionFactory
        var options = new HPDAIFunctionFactoryOptions
        {
            Name = "SensitiveTool",
            Description = "A sensitive tool requiring permission",
            FunctionPermission = AIFunctionPermissionDeclaration.Required("SensitiveTool")
        };

        var sensitiveToolWithPermission = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "Executed: delete",
            options);

        var agent = CreateAgentWithPermissions(fakeLLM, sensitiveToolWithPermission);
        var messages = CreateSimpleConversation("Use the sensitive tool");

        // Set up mock permission handler to deny permission
        var eventStream = RunWithJournal(agent, messages, TestCancellationToken);

        using var permissionHandler = new MockPermissionHandler(agent, eventStream, answers => answers.AutoDenyAll("User denied permission"));

        // Act - Wait for handler to complete (it consumes the event stream)
        await permissionHandler.WaitForCompletionAsync(TimeSpan.FromSeconds(10));

        // Get captured events from handler
        await permissionHandler.WaitForEventAsync<PermissionResolvedEvent>(
            static resolved => resolved.DecisionKind == HPD.Agent.Permissions.PermissionDecisionKind.Deny);
        await permissionHandler.WaitForEventAsync<InterruptionHandledEvent>();
        var capturedEvents = permissionHandler.CapturedEvents;

        // Assert - Permission request should be captured
        permissionHandler.CapturedRequests.Should().ContainSingle("permission should be requested once");

        var permissionRequest = permissionHandler.CapturedRequests[0];
        permissionRequest.Authority.Should().Be("function/SensitiveTool", "correct authority should request permission");

        capturedEvents.OfType<ToolCallResultEvent>().Should().BeEmpty("denial interrupts before tool execution");
        capturedEvents.OfType<PermissionResolvedEvent>().Should().ContainSingle(
            resolved => resolved.DecisionKind == HPD.Agent.Permissions.PermissionDecisionKind.Deny);
        capturedEvents.OfType<InterruptionHandledEvent>().Should().NotBeEmpty();
    }

    /// <summary>
    /// Test 2: Permission approved allows tool execution.
    /// Verifies that when permission is approved, the tool executes successfully.
    /// </summary>
    [Fact]
    public async Task CurrentBehavior_PermissionApproved_AllowsToolExecution()
    {
        // Arrange
        var fakeLLM = new FakeChatClient();

        // LLM requests a tool that requires permission
        fakeLLM.EnqueueToolCall(
            functionName: "SensitiveTool",
            callId: "call_1",
            args: new Dictionary<string, object?> { ["action"] = "read" });

        // LLM responds after successful tool execution
        fakeLLM.EnqueueTextResponse("The tool executed successfully.");

        // Create a tool that requires permission
        var options = new HPDAIFunctionFactoryOptions
        {
            Name = "SensitiveTool",
            Description = "A sensitive tool requiring permission",
            FunctionPermission = AIFunctionPermissionDeclaration.Required("SensitiveTool")
        };

        var sensitiveToolWithPermission = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "Successfully read data",
            options);

        var agent = CreateAgentWithPermissions(fakeLLM, sensitiveToolWithPermission);
        var messages = CreateSimpleConversation("Use the sensitive tool to read data");

        // Set up mock permission handler to approve permission
        var eventStream = RunWithJournal(agent, messages, TestCancellationToken);

        using var permissionHandler = new MockPermissionHandler(agent, eventStream, answers => answers.AutoApproveAll());

        // Act - Wait for handler to complete (it consumes the event stream)
        await permissionHandler.WaitForCompletionAsync(TimeSpan.FromSeconds(10));

        // Get captured events from handler
        var capturedEvents = permissionHandler.CapturedEvents;

        // Assert - Permission request should be captured
        permissionHandler.CapturedRequests.Should().ContainSingle("permission should be requested once");

        // Tool SHOULD be executed successfully
        var toolResults = capturedEvents.OfType<ToolCallResultEvent>().ToList();
        toolResults.Should().ContainSingle("tool should execute after approval");
        toolResults[0].Result.Text.Should().Contain("Successfully", "tool should return successful result");

        // Final response should acknowledge success
        var textDeltas = capturedEvents.OfType<TextDeltaEvent>().ToList();
        var finalText = string.Concat(textDeltas.Select(e => e.Text));
        finalText.Should().Contain("successfully", "agent should acknowledge successful execution");
    }

    /// <summary>
    /// Test 3: Multiple permission requests handled sequentially.
    /// Verifies that multiple tools requiring permission are handled correctly.
    /// </summary>
    [Fact]
    public async Task CurrentBehavior_MultiplePermissions_HandledSequentially()
    {
        // Arrange
        var fakeLLM = new FakeChatClient();

        // LLM requests two tools requiring permission
        fakeLLM.EnqueueToolCall("Tool1", "call_1", new Dictionary<string, object?> { ["data"] = "a" });
        fakeLLM.EnqueueToolCall("Tool2", "call_2", new Dictionary<string, object?> { ["data"] = "b" });

        // Final response
        fakeLLM.EnqueueTextResponse("Both tools executed");

        // Create two tools requiring permission
        var tool1 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "Tool1 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "Tool1",
                Description = "First sensitive tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Tool1")
            });

        var tool2 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "Tool2 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "Tool2",
                Description = "Second sensitive tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("Tool2")
            });

        var agent = CreateAgentWithPermissions(fakeLLM, tool1, tool2);
        var messages = CreateSimpleConversation("Use both tools");

        // Set up mock permission handler - approve first, deny second
        var eventStream = RunWithJournal(agent, messages, TestCancellationToken);

        using var permissionHandler = new MockPermissionHandler(agent, eventStream, answers =>
        {
            answers.EnqueueResponse(approved: true); // Approve Tool1
            answers.EnqueueResponse(approved: false, denialReason: "User denied Tool2"); // Deny Tool2
        });

        // Act - Wait for handler to complete (it consumes the event stream)
        await permissionHandler.WaitForCompletionAsync(TimeSpan.FromSeconds(10));

        // Get captured events from handler
        var capturedEvents = permissionHandler.CapturedEvents;

        // Assert - Two permission requests
        permissionHandler.CapturedRequests.Should().HaveCount(2, "both tools should request permission");

        // Tool results should reflect approval/denial
        var toolResults = capturedEvents.OfType<ToolCallResultEvent>().ToList();
        toolResults.Should().HaveCountGreaterThanOrEqualTo(1, "at least approved tool should have result");
    }

    /// <summary>
    /// Test 4: Parallel function execution with per-call permission admission.
    /// Verifies that every call in the group is admitted serially through BeforeFunctionAsync before any body starts.
    /// </summary>
    [Fact]
    public async Task CurrentBehavior_ParallelFunctions_BatchPermissionCheck()
    {
        // Arrange
        var fakeLLM = new FakeChatClient();

        // LLM requests multiple tools at once (parallel execution)
        fakeLLM.EnqueueToolCalls(
            ("ParallelTool1", "call_1", new Dictionary<string, object?> { ["data"] = "a" }),
            ("ParallelTool2", "call_2", new Dictionary<string, object?> { ["data"] = "b" }),
            ("ParallelTool3", "call_3", new Dictionary<string, object?> { ["data"] = "c" }));

        // Final response
        fakeLLM.EnqueueTextResponse("All tools executed in parallel");

        // Create three tools requiring permission
        var tool1 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "ParallelTool1 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "ParallelTool1",
                Description = "First parallel tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("ParallelTool1")
            });

        var tool2 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "ParallelTool2 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "ParallelTool2",
                Description = "Second parallel tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("ParallelTool2")
            });

        var tool3 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "ParallelTool3 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "ParallelTool3",
                Description = "Third parallel tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("ParallelTool3")
            });

        var agent = CreateAgentWithPermissions(fakeLLM, tool1, tool2, tool3);
        var messages = CreateSimpleConversation("Use all three tools in parallel");

        // Set up mock permission handler - approve all
        var eventStream = RunWithJournal(agent, messages, TestCancellationToken);

        using var permissionHandler = new MockPermissionHandler(agent, eventStream, answers => answers.AutoApproveAll());

        // Act - Wait for handler to complete (it consumes the event stream)
        await permissionHandler.WaitForCompletionAsync(TimeSpan.FromSeconds(10));

        // Get captured events from handler
        var capturedEvents = permissionHandler.CapturedEvents;

        // Assert - Three permission requests (one per tool, admitted in group order)
        permissionHandler.CapturedRequests.Should().HaveCount(3,
            "BeforeFunctionAsync should check permission for each tool sequentially");

        // All tools should execute successfully
        var toolResults = capturedEvents.OfType<ToolCallResultEvent>().ToList();
        toolResults.Should().HaveCount(3, "all three tools should execute");

        toolResults.Should().Contain(t => t.Result.Text != null && t.Result.Text.Contains("ParallelTool1 result"), "tool1 should execute");
        toolResults.Should().Contain(t => t.Result.Text != null && t.Result.Text.Contains("ParallelTool2 result"), "tool2 should execute");
        toolResults.Should().Contain(t => t.Result.Text != null && t.Result.Text.Contains("ParallelTool3 result"), "tool3 should execute");
    }

    /// <summary>
    /// Test 5: Parallel function execution with mixed approvals/denials.
    /// Verifies that group admission correctly handles some approvals and some denials.
    /// </summary>
    [Fact]
    public async Task ParallelFunctions_InterruptingDenialStopsAdmissionAndAllBodies()
    {
        // Arrange
        var fakeLLM = new FakeChatClient();

        // LLM requests multiple tools at once (parallel execution)
        fakeLLM.EnqueueToolCalls(
            ("ParallelTool1", "call_1", new Dictionary<string, object?> { ["data"] = "a" }),
            ("ParallelTool2", "call_2", new Dictionary<string, object?> { ["data"] = "b" }),
            ("ParallelTool3", "call_3", new Dictionary<string, object?> { ["data"] = "c" }));

        // Final response
        fakeLLM.EnqueueTextResponse("Some tools executed, some were denied");

        // Create three tools requiring permission
        var tool1 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "ParallelTool1 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "ParallelTool1",
                Description = "First parallel tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("ParallelTool1")
            });

        var tool2 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "ParallelTool2 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "ParallelTool2",
                Description = "Second parallel tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("ParallelTool2")
            });

        var tool3 = HPDAIFunctionFactory.Create(
            async (args, _, ct) => "ParallelTool3 result",
            new HPDAIFunctionFactoryOptions
            {
                Name = "ParallelTool3",
                Description = "Third parallel tool",
                FunctionPermission = AIFunctionPermissionDeclaration.Required("ParallelTool3")
            });

        var agent = CreateAgentWithPermissions(fakeLLM, tool1, tool2, tool3);
        var messages = CreateSimpleConversation("Use all three tools in parallel");

        // Set up mock permission handler - approve some, deny others
        var eventStream = RunWithJournal(agent, messages, TestCancellationToken);

        using var permissionHandler = new MockPermissionHandler(agent, eventStream, answers =>
        {
            answers.EnqueueResponse(approved: true);  // Approve Tool1
            answers.EnqueueResponse(approved: false, denialReason: "User denied Tool2"); // Deny Tool2
            answers.EnqueueResponse(approved: true);  // Approve Tool3
        });

        // Act - Wait for handler to complete (it consumes the event stream)
        await permissionHandler.WaitForCompletionAsync(TimeSpan.FromSeconds(10));

        // Get captured events from handler
        await permissionHandler.WaitForEventAsync<PermissionResolvedEvent>(
            static resolved => resolved.DecisionKind == HPD.Agent.Permissions.PermissionDecisionKind.Deny);
        await permissionHandler.WaitForEventAsync<InterruptionHandledEvent>();
        var capturedEvents = permissionHandler.CapturedEvents;

        // Admission stops at the interrupting denial; none of the batch bodies execute.
        permissionHandler.CapturedRequests.Should().HaveCount(2);
        capturedEvents.OfType<ToolCallResultEvent>().Should().BeEmpty();
        capturedEvents.OfType<PermissionResolvedEvent>().Should().Contain(
            resolved => resolved.DecisionKind == HPD.Agent.Permissions.PermissionDecisionKind.Deny);
        capturedEvents.OfType<InterruptionHandledEvent>().Should().NotBeEmpty();
    }
}
