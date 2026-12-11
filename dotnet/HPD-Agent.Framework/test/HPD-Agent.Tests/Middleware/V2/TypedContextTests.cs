using HPD.Agent;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Xunit;

/// <summary>
/// Tests for typed contexts - compile-time safety, no NULL properties.
/// </summary>
public class TypedContextTests
{
    [Fact]
    public void BeforeIterationContext_MessagesAndOptionsAlwaysAvailable()
    {
        // Arrange
        var context = CreateTestContext();
        var messages = new List<ChatMessage> { new(ChatRole.User, "test") };
        var options = new ChatOptions { Temperature = 0.7f };

        // Act
        var iterContext = context.AsBeforeIteration(0, messages, options, new AgentRunConfig());

        // Assert - no NULL checks needed!
        Assert.NotNull(iterContext.Messages);
        Assert.NotNull(iterContext.Options);
        Assert.Equal(0.7f, iterContext.Options.Temperature);
    }

    [Fact]
    public void BeforeIterationContext_MutableProperties()
    {
        // Arrange
        var context = CreateTestContext();
        var messages = new List<ChatMessage>();
        var options = new ChatOptions();

        // Act
        var iterContext = context.AsBeforeIteration(0, messages, options, new AgentRunConfig());

        // Mutate properties (by design for 90% use case)
        iterContext.Messages.Add(new ChatMessage(ChatRole.System, "Added message"));
        iterContext.Options.Temperature = 0.9f;

        // Assert - mutations visible
        Assert.Single(iterContext.Messages);
        Assert.Equal(0.9f, iterContext.Options.Temperature);
    }

    [Fact]
    public void BeforeIterationContext_ControlSignals()
    {
        // Arrange
        var context = CreateTestContext();
        var iterContext = context.AsBeforeIteration(
            0,
            new List<ChatMessage>(),
            new ChatOptions(),
            new AgentRunConfig());

        // Act
        iterContext.SkipLLMCall = true;
        iterContext.OverrideResponse = new ChatMessage(ChatRole.Assistant, "Cached response");

        // Assert
        Assert.True(iterContext.SkipLLMCall);
        Assert.NotNull(iterContext.OverrideResponse);
        Assert.Equal("Cached response", iterContext.OverrideResponse.Text);
    }

    [Fact]
    public void AfterIterationContext_ToolResultsAlwaysAvailable()
    {
        // Arrange
        var context = CreateTestContext();
        var toolResults = new List<FunctionResultContent>
        {
            new("call1", "success"),
            new("call2", "failure") { Exception = new Exception("Failed") }
        };

        // Act
        var afterContext = context.AsAfterIteration(0, toolResults, new AgentRunConfig(),
            new Dictionary<string, FunctionCallOutcome>
            {
                ["call1"] = new("call1", "A", FunctionInvocationOutcome.Success, FunctionBodySettlement.Settled),
                ["call2"] = new("call2", "B", FunctionInvocationOutcome.Failed(), FunctionBodySettlement.Settled)
            });

        // Assert - no NULL checks!
        Assert.Equal(2, afterContext.ToolResults.Count);
        Assert.False(afterContext.AllToolsSucceeded);
        Assert.True(afterContext.AnyToolFailed);
    }

    [Fact]
    public void BeforeFunctionContext_AllPropertiesAvailable()
    {
        // Arrange
        var context = CreateTestContext();
        var function = AIFunctionFactory.Create(() => "test", "TestFunc");
        var args = new Dictionary<string, object?> { ["arg1"] = "value1" };

        // Act
        var funcContext = context.AsBeforeFunction(
            function,
            "call1",
            args,
            new AgentRunConfig(),
            "ToolHarness1",
            "Skill1");

        // Assert
        Assert.Equal("TestFunc", funcContext.Function.Name);
        Assert.Equal("call1", funcContext.CallId);
        Assert.Equal("ToolHarness1", funcContext.ToolHarnessName);
        Assert.Equal("Skill1", funcContext.SkillName);
        Assert.Single(funcContext.Arguments);
    }

    [Fact]
    public void BeforeFunctionContext_Block_RecordsOutcomeResultAndSettlement()
    {
        // Arrange
        var context = CreateTestContext();
        var function = AIFunctionFactory.Create(() => "test", "TestFunc");
        var funcContext = context.AsBeforeFunction(function, "call1", new Dictionary<string, object?>(), new AgentRunConfig(), null, null);
        Assert.False(funcContext.IsBlocked);

        // Act
        funcContext.Block(FunctionInvocationOutcome.Denied("policy"), "Blocked result");

        // Assert
        Assert.True(funcContext.IsBlocked);
        Assert.Equal(FunctionInvocationDisposition.Denied, funcContext.BlockOutcome!.Disposition);
        Assert.Equal("policy", funcContext.BlockOutcome.ReasonCode);
        Assert.Equal("Blocked result", funcContext.BlockResult);
        Assert.Equal(FunctionBodySettlement.NotStarted, funcContext.BlockSettlement);
    }

    [Fact]
    public void BeforeFunctionContext_Block_RejectsOutputToolTermination()
    {
        var context = CreateTestContext();
        var function = AIFunctionFactory.Create(() => "test", "TestFunc");
        var funcContext = context.AsBeforeFunction(function, "call1", new Dictionary<string, object?>(), new AgentRunConfig(), null, null);

        Assert.Throws<ArgumentException>(() =>
            funcContext.Block(FunctionInvocationOutcome.OutputToolTerminated(), null));
        Assert.False(funcContext.IsBlocked);
    }

    [Fact]
    public void BeforeFunctionContext_UnknownTargetResult_OnlyForUnknownTargets()
    {
        var context = CreateTestContext();
        var known = context.AsBeforeFunction(AIFunctionFactory.Create(() => "test", "TestFunc"), "call1",
            new Dictionary<string, object?>(), new AgentRunConfig(), null, null);
        Assert.Throws<InvalidOperationException>(() => known.SetUnknownTargetResult("x"));

        var unknown = context.AsBeforeFunction(null, "call2", new Dictionary<string, object?>(), new AgentRunConfig(), null, null);
        unknown.SetUnknownTargetResult("Retry it", "recovered");
        Assert.False(unknown.IsBlocked);
        Assert.Equal("Retry it", unknown.UnknownTargetResult);
        Assert.Equal("recovered", unknown.UnknownTargetReasonCode);
    }

    [Fact]
    public void AfterFunctionContext_SetOutcome_IsTheOnlyWayToChangeTheDisposition()
    {
        var context = CreateTestContext();
        var function = AIFunctionFactory.Create(() => "test", "TestFunc");
        var after = context.AsAfterFunction(function, "call1", "Error: looks bad but succeeded", null, new AgentRunConfig(),
            outcome: FunctionInvocationOutcome.Success, settlement: FunctionBodySettlement.Settled);

        // Editing result text or the exception does not change the outcome.
        after.Result = "Error: still text";
        after.Exception = new InvalidOperationException("annotated");
        Assert.Equal(FunctionInvocationDisposition.Success, after.Outcome.Disposition);
        Assert.False(after.OutcomeChanged);
        Assert.True(after.IsSuccess);

        after.SetOutcome(FunctionInvocationOutcome.Failed("domain_failure"));
        Assert.Equal(FunctionInvocationDisposition.Failed, after.Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Success, after.OriginalOutcome.Disposition);
        Assert.True(after.OutcomeChanged);
        Assert.True(after.IsFailure);
        Assert.Equal(FunctionBodySettlement.Settled, after.Settlement);
        Assert.Throws<ArgumentException>(() => after.SetOutcome(FunctionInvocationOutcome.OutputToolTerminated()));
    }

    [Fact]
    public void AfterIterationContext_ExposesPerCallOutcomes()
    {
        var context = CreateTestContext();
        var results = new List<FunctionResultContent>
        {
            new("ok", "Error: a successful result that reads like an error"),
            new("denied", "Denied"),
            new("failed", "boom")
        };
        var outcomes = new Dictionary<string, FunctionCallOutcome>
        {
            ["ok"] = new("ok", "A", FunctionInvocationOutcome.Success, FunctionBodySettlement.Settled),
            ["denied"] = new("denied", "B", FunctionInvocationOutcome.Denied("permission_denied"), FunctionBodySettlement.NotStarted),
            ["failed"] = new("failed", "C", FunctionInvocationOutcome.TimedOut("function_timeout"), FunctionBodySettlement.Unsettled)
        };

        var after = context.AsAfterIteration(0, results, new AgentRunConfig(), outcomes);

        Assert.Equal(3, after.ToolOutcomes.Count);
        Assert.Equal(FunctionInvocationDisposition.Success, after.GetOutcome("ok")!.Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Denied, after.GetOutcome("denied")!.Outcome.Disposition);
        Assert.Equal(FunctionBodySettlement.Unsettled, after.GetOutcome("failed")!.Settlement);
        Assert.Null(after.GetOutcome("missing"));
        Assert.False(after.AllToolsSucceeded);
        Assert.True(after.AnyToolFailed);
    }

    [Fact]
    public void AfterFunctionContext_ResultAndExceptionMutable()
    {
        // Arrange
        var context = CreateTestContext();
        var function = AIFunctionFactory.Create(() => "test", "TestFunc");
        var exception = new InvalidOperationException("Test error");

        // Act
        var afterContext = context.AsAfterFunction(function, "call1", "original result", exception, new AgentRunConfig());

        // Middleware can transform result/exception
        afterContext.Result = "transformed result";
        afterContext.Exception = null; // Swallow error

        // Assert
        Assert.Equal("transformed result", afterContext.Result);
        Assert.Null(afterContext.Exception);
        // Swallowing the exception does not change how the call ended; only SetOutcome does.
        Assert.False(afterContext.IsSuccess);
        afterContext.SetOutcome(FunctionInvocationOutcome.Success);
        Assert.True(afterContext.IsSuccess);
    }

    [Fact]
    public void ErrorContext_PropertiesAlwaysAvailable()
    {
        // Arrange
        var context = CreateTestContext();
        var exception = new InvalidOperationException("Test");

        // Act
        var errorContext = context.AsError(exception, ErrorSource.ModelCall, 5);

        // Assert
        Assert.Same(exception, errorContext.Error);
        Assert.Equal(ErrorSource.ModelCall, errorContext.Source);
        Assert.Equal(5, errorContext.Iteration);
        Assert.True(errorContext.IsModelError);
        Assert.False(errorContext.IsToolError);
    }

    [Fact]
    public void AfterMessageTurnContext_TurnHistoryMutable()
    {
        // Arrange
        var context = CreateTestContext();
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Response"));
        var turnHistory = new List<ChatMessage>
        {
            new(ChatRole.User, "Question"),
            new(ChatRole.Assistant, "Answer"),
            new(ChatRole.Tool, "Tool result") // Ephemeral
        };

        // Act
        var turnContext = context.AsAfterMessageTurn(response, turnHistory, new AgentRunConfig());

        // Middleware can filter history (e.g., remove ephemeral messages)
        turnContext.TurnHistory.RemoveAll(m => m.Role == ChatRole.Tool);

        // Assert
        Assert.Equal(2, turnContext.TurnHistory.Count);
        Assert.All(turnContext.TurnHistory, m => Assert.NotEqual(ChatRole.Tool, m.Role));
    }

    // Helpers

    private static AgentContext CreateTestContext()
    {
        var state = AgentLoopState.InitialSafe(
            new List<ChatMessage>(),
            "run123",
            "TestAgent");

        var eventCoordinator = new HPD.Events.Core.EventCoordinator();

        return new AgentContext(
            "TestAgent",
            state,
            eventCoordinator,
            new HPD.Agent.Session("test-session"),
            new HPD.Agent.Session("test-session").CreateThread(),
            CancellationToken.None);
    }
}
