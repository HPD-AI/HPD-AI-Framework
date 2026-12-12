using System.Text.Json;
using HPD.Agent.ClientTools;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;
using HPD.Agent.Tests.Infrastructure;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.Middleware;

/// <summary>
/// Every tool invocation ends with an explicit disposition (proposal 048 §9.5): success is never inferred
/// from exceptions, flags or result text.
/// </summary>
public sealed class TypedToolOutcomeTests : AgentTestBase
{
    // ── Through a real agent run ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AgentRun_UnknownTool_EndsUnknownTarget()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("DoesNotExist", "call-unknown");
        client.EnqueueTextResponse("done");
        var capture = new IterationCapture();

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client, [capture],
            tools: [Tool("Known", () => "ok")]);
        var result = await agent.RunAsync("call something");

        var toolResult = Assert.Single(result.Events.OfType<ToolCallResultEvent>());
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, toolResult.Disposition);
        Assert.Equal("unknown_function", toolResult.DispositionReasonCode);
        var outcome = capture.Outcomes.Single(o => o.CallId == "call-unknown");
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcome.Outcome.Disposition);
        Assert.Equal(FunctionBodySettlement.NotStarted, outcome.Settlement);
    }

    [Fact]
    public async Task AgentRun_MiddlewareDenial_EndsDenied_AndTheTurnContinues()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Guarded", "call-denied");
        client.EnqueueTextResponse("understood");
        var bodies = 0;
        var capture = new IterationCapture();

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client,
            [new DenyingMiddleware(), capture],
            tools: [Tool("Guarded", () => { bodies++; return "ran"; })]);
        var result = await agent.RunAsync("use the guarded tool");

        Assert.Equal(0, bodies);
        var toolResult = Assert.Single(result.Events.OfType<ToolCallResultEvent>());
        Assert.Equal(FunctionInvocationDisposition.Denied, toolResult.Disposition);
        Assert.Equal("test_policy", toolResult.DispositionReasonCode);
        Assert.Equal("Denied by test policy.", toolResult.Result.Text);
        Assert.Equal(FunctionInvocationDisposition.Denied,
            capture.Outcomes.Single(o => o.CallId == "call-denied").Outcome.Disposition);
        Assert.Equal(2, client.CapturedRequests.Count);
    }

    [Fact]
    public async Task AgentRun_ThrowingTool_EndsFailed()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Throws", "call-throws");
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client, [],
            tools: [Tool("Throws", () => throw new InvalidOperationException("boom"))]);
        var result = await agent.RunAsync("go");

        var toolResult = Assert.Single(result.Events.OfType<ToolCallResultEvent>());
        Assert.Equal(FunctionInvocationDisposition.Failed, toolResult.Disposition);
    }

    [Fact]
    public async Task AgentRun_SuccessfulResultThatReadsLikeAnError_IsNotCountedAsAnError()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Report", "call-1");
        client.EnqueueToolCall("Report", "call-2");
        client.EnqueueTextResponse("all good");
        var config = DefaultConfig().WithTotalErrorThreshold(maxTotalErrors: 1);

        await using var agent = CreateAgentWithMiddlewares(config, client, [],
            tools: [Tool("Report", () => "Error: none found (this is a successful answer). timeout=0")]);
        var result = await agent.RunAsync("report");

        var toolResults = result.Events.OfType<ToolCallResultEvent>().ToList();
        Assert.Equal(2, toolResults.Count);
        Assert.All(toolResults, r => Assert.Equal(FunctionInvocationDisposition.Success, r.Disposition));
        Assert.DoesNotContain(result.Events, e => e is TotalErrorThresholdExceededEvent);
        Assert.Equal(3, client.CapturedRequests.Count);
    }

    [Fact]
    public async Task AgentRun_ToolResultsInHistoryCarryTheirDisposition()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("DoesNotExist", "call-unknown");
        client.EnqueueTextResponse("done");

        await using var agent = CreateAgentWithMiddlewares(DefaultConfig(), client, [],
            tools: [Tool("Known", () => "ok")]);
        await agent.RunAsync("call something");

        var toolMessage = client.CapturedRequests[1].Last(m => m.Role == ChatRole.Tool);
        var stamped = toolMessage.Contents.OfType<FunctionResultContent>().Single();
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, FunctionResultOutcomes.Read(stamped).Disposition);
    }

    // ── Function call processor (core batch paths) ───────────────────────────────────────────

    [Fact]
    public async Task OutputTool_EndsOutputToolTerminated_AndIsNotReturnedAsAResult()
    {
        var outputTool = HPDAIFunctionFactory.Create((_, _, _) => throw new InvalidOperationException("never runs"),
            new HPDAIFunctionFactoryOptions
            {
                Name = "return_Answer",
                AdditionalProperties = new Dictionary<string, object?> { ["Kind"] = "Output" }
            });
        var context = CreateAgentContext();
        var (processor, _) = Processor([]);

        var execution = await processor.ExecuteToolsAsync([],
            [new FunctionCallContent("call-out", "return_Answer", new Dictionary<string, object?>())],
            new ChatOptions { Tools = [outputTool] }, context.State, new AgentRunConfig(), context,
            CancellationToken.None);

        Assert.True(execution.OutputToolCalled);
        Assert.Empty(execution.Outcomes);
        Assert.Empty(execution.Message.Contents);

        var coordinator = new InvocationCoordinator(new FunctionExecutionCore(new AgentMiddlewarePipeline([])));
        var outcome = Assert.Single(await coordinator.ExecuteGroupAsync(
            InvocationGroup.ForModelCalls(
                [new FunctionCallContent("call-out", "return_Answer", new Dictionary<string, object?>())], "execution"),
            new ChatOptions { Tools = [outputTool] }, new AgentRunConfig(), CreateAgentContext(),
            CancellationToken.None));
        Assert.Equal(FunctionInvocationDisposition.OutputToolTerminated, outcome.Outcome.Disposition);
        Assert.Equal(FunctionBodySettlement.NotStarted, outcome.Settlement);
    }

    [Fact]
    public async Task InvalidArguments_EndInvalidInput()
    {
        var tool = HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>("ran"),
            new HPDAIFunctionFactoryOptions
            {
                Name = "Strict",
                SchemaProvider = () => JsonDocument.Parse(
                    """{"type":"object","properties":{"n":{"type":"integer"}},"required":["n"],"additionalProperties":false}""")
                    .RootElement.Clone()
            });
        var context = CreateAgentContext();
        var (processor, _) = Processor([]);

        var execution = await processor.ExecuteToolsAsync([],
            [FunctionExecutionCore.NormalizeProviderFunctionCall(
                new FunctionCallContent("call-bad", "Strict", new Dictionary<string, object?> { ["n"] = "nope" }))],
            new ChatOptions { Tools = [tool] }, context.State, new AgentRunConfig(), context, CancellationToken.None);

        Assert.Equal(FunctionInvocationDisposition.InvalidInput, execution.Outcomes["call-bad"].Outcome.Disposition);
        Assert.DoesNotContain("Strict", execution.SuccessfulFunctions);
    }

    // ── Timeout ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Timeout_EndsTimedOut_AndTheBodyIsUnsettledWhileItStillRuns()
    {
        var body = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = HPDAIFunctionFactory.Create((_, _, _) => body.Task, // ignores cancellation
            new HPDAIFunctionFactoryOptions { Name = "Slow" });
        var context = CreateAgentContext();
        var (processor, _) = Processor([new FunctionTimeoutMiddleware(TimeSpan.FromMilliseconds(50))]);

        var execution = await processor.ExecuteToolsAsync([],
            [new FunctionCallContent("call-slow", "Slow", new Dictionary<string, object?>())],
            new ChatOptions { Tools = [tool] }, context.State, new AgentRunConfig(), context, CancellationToken.None);

        var outcome = execution.Outcomes["call-slow"];
        Assert.Equal(FunctionInvocationDisposition.TimedOut, outcome.Outcome.Disposition);
        Assert.Equal("function_timeout", outcome.Outcome.ReasonCode);
        Assert.Equal(FunctionBodySettlement.Unsettled, outcome.Settlement);
        Assert.True(outcome.Outcome.IsError);
        body.SetResult("late");
    }

    [Fact]
    public async Task TimeoutException_CarriesTheBodyTask()
    {
        var body = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var middleware = new FunctionTimeoutMiddleware(TimeSpan.FromMilliseconds(20));
        var request = new FunctionRequest
        {
            Function = AIFunctionFactory.Create(() => "x", "Slow"),
            CallId = "c",
            Arguments = new Dictionary<string, object?>(),
            State = CreateAgentContext().State,
            RunConfig = new AgentRunConfig(),
            ResultMetadata = new ToolResultMetadata()
        };

        var exception = await Assert.ThrowsAsync<FunctionTimeoutException>(() =>
            middleware.WrapFunctionCallAsync(request, _ => body.Task, CancellationToken.None));

        Assert.IsAssignableFrom<TimeoutException>(exception);
        Assert.Equal("Slow", exception.FunctionName);
        Assert.Equal(FunctionBodySettlement.Unsettled, exception.Settlement);
        Assert.Equal((FunctionInvocationOutcome.TimedOut("function_timeout"), FunctionBodySettlement.Unsettled),
            FunctionExecutionCore.ClassifyBodyException(exception, CancellationToken.None));

        body.SetResult("finished after the deadline");
        await exception.BodyTask;
        Assert.Equal(FunctionBodySettlement.Settled, exception.Settlement);
    }

    [Fact]
    public void Timeout_WhenTheBodyAlreadyFinished_IsSettled()
    {
        var exception = new FunctionTimeoutException("Fast", TimeSpan.FromSeconds(1), Task.CompletedTask);

        var (outcome, settlement) = FunctionExecutionCore.ClassifyBodyException(exception, CancellationToken.None);

        Assert.Equal(FunctionInvocationDisposition.TimedOut, outcome.Disposition);
        Assert.Equal(FunctionBodySettlement.Settled, settlement);
    }

    [Fact]
    public void BodyExceptions_ClassifyAsFailedOrCancelled()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Equal(FunctionInvocationDisposition.Failed,
            FunctionExecutionCore.ClassifyBodyException(new InvalidOperationException(), CancellationToken.None).Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Failed,
            FunctionExecutionCore.ClassifyBodyException(new TimeoutException("the body's own HTTP timeout"), CancellationToken.None).Outcome.Disposition);
        Assert.Equal(FunctionInvocationDisposition.Cancelled,
            FunctionExecutionCore.ClassifyBodyException(new OperationCanceledException(cancelled.Token), cancelled.Token).Outcome.Disposition);
    }

    // ── Error thresholds and tracking count by disposition ────────────────────────────────────

    [Fact]
    public async Task TotalErrorThreshold_CountsDispositions_NotResultText()
    {
        var middleware = new TotalErrorThresholdMiddleware { MaxTotalErrors = 2 };
        var context = CreateAfterIterationContext(
            toolResults:
            [
                new FunctionResultContent("ok", "Error: reads like an error"),
                new FunctionResultContent("rate", "rate limit exceeded? no, a quote"),
                new FunctionResultContent("denied", "Permission denied"),
                new FunctionResultContent("timeout", "...")
            ],
            outcomes: new Dictionary<string, FunctionCallOutcome>
            {
                ["ok"] = new("ok", "A", FunctionInvocationOutcome.Success, FunctionBodySettlement.Settled),
                ["rate"] = new("rate", "A", FunctionInvocationOutcome.Success, FunctionBodySettlement.Settled),
                ["denied"] = new("denied", "B", FunctionInvocationOutcome.Denied("permission_denied"), FunctionBodySettlement.NotStarted),
                ["timeout"] = new("timeout", "C", FunctionInvocationOutcome.TimedOut(), FunctionBodySettlement.Unsettled)
            });

        await middleware.AfterIterationAsync(context, CancellationToken.None);

        Assert.Equal(1, context.GetMiddlewareState<TotalErrorThresholdStateData>()?.TotalErrorCount);
        Assert.False(context.State.IsTerminated);
    }

    [Fact]
    public async Task ErrorTracking_ResetsUnlessADispositionIsAnError()
    {
        var middleware = new ErrorTrackingMiddleware { MaxConsecutiveErrors = 5 };
        var errorContext = CreateErrorContext();
        await middleware.OnErrorAsync(errorContext, CancellationToken.None);
        var agentContext = errorContext.Base;

        var denied = agentContext.AsAfterIteration(0, [new FunctionResultContent("d", "denied")], new AgentRunConfig(),
            new Dictionary<string, FunctionCallOutcome>
            {
                ["d"] = new("d", "X", FunctionInvocationOutcome.Denied(), FunctionBodySettlement.NotStarted)
            });
        await middleware.AfterIterationAsync(denied, CancellationToken.None);

        Assert.Equal(0, denied.State.MiddlewareState.ErrorTracking()?.ConsecutiveFailures ?? 0);
    }

    // ── Middleware block paths ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ContainerRecovery_ReplacesTheUnknownTargetResult_WithoutChangingTheDisposition()
    {
        var context = CreateAgentContext();
        var (processor, _) = Processor([new RecoveryMessageMiddleware()]);

        var execution = await processor.ExecuteToolsAsync([],
            [new FunctionCallContent("call-q", "Harness:Hidden", new Dictionary<string, object?>())],
            new ChatOptions { Tools = [Tool("Visible", () => "ok")] }, context.State, new AgentRunConfig(), context,
            CancellationToken.None);

        var outcome = execution.Outcomes["call-q"];
        Assert.Equal(FunctionInvocationDisposition.UnknownTarget, outcome.Outcome.Disposition);
        Assert.Equal("collapsed_target_recovered", outcome.Outcome.ReasonCode);
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(execution.Message.Contents));
        Assert.Equal("Retry with the revealed tool.", result.Result);
    }

    [Fact]
    public async Task AfterFunction_SetOutcome_ChangesTheRecordedDisposition()
    {
        var context = CreateAgentContext();
        var (processor, _) = Processor([new DomainFailureMiddleware()]);

        var execution = await processor.ExecuteToolsAsync([],
            [new FunctionCallContent("call-d", "Domain", new Dictionary<string, object?>())],
            new ChatOptions { Tools = [Tool("Domain", () => "{\"ok\":false}")] }, context.State, new AgentRunConfig(), context,
            CancellationToken.None);

        Assert.Equal(FunctionInvocationDisposition.Failed, execution.Outcomes["call-d"].Outcome.Disposition);
        Assert.Equal("domain_failure", execution.Outcomes["call-d"].Outcome.ReasonCode);
        Assert.DoesNotContain("Domain", execution.SuccessfulFunctions);
    }

    [Theory]
    [InlineData(ClientToolInvokeOutcomeKind.Completed, FunctionInvocationDisposition.Success, FunctionBodySettlement.Settled)]
    [InlineData(ClientToolInvokeOutcomeKind.Failed, FunctionInvocationDisposition.Failed, FunctionBodySettlement.Settled)]
    [InlineData(ClientToolInvokeOutcomeKind.Rejected, FunctionInvocationDisposition.Denied, FunctionBodySettlement.NotStarted)]
    [InlineData(ClientToolInvokeOutcomeKind.AcceptedBackground, FunctionInvocationDisposition.Failed, FunctionBodySettlement.Settled)]
    public async Task ClientTool_ClientOutcome_MapsToItsDisposition(
        ClientToolInvokeOutcomeKind clientOutcome,
        FunctionInvocationDisposition expected,
        FunctionBodySettlement expectedSettlement)
    {
        using var coordinator = new EventCoordinator();
        var (agentContext, request) = ClientToolRequest(coordinator, CancellationToken.None, out var disposition);
        await using var inbox = coordinator.CreateInbox<ClientToolInvokeRequestEvent>();
        var middleware = new ClientToolMiddleware();

        var body = middleware.WrapFunctionCallAsync(request, _ => Task.FromResult<object?>("unreachable"), CancellationToken.None);
        var clientRequest = await inbox.Reader.ReadAsync(TestCancellationToken);
        coordinator.Respond(new ClientToolInvokeOutcomeEvent
        {
            RequestId = clientRequest.RequestId,
            Outcome = clientOutcome,
            ClientOperationId = "op-1",
            ErrorMessage = "client said so"
        });
        await body;

        Assert.NotNull(disposition.Outcome);
        Assert.Equal(expected, disposition.Outcome!.Disposition);
        Assert.Equal(expectedSettlement, disposition.Settlement);
        if (clientOutcome == ClientToolInvokeOutcomeKind.AcceptedBackground)
            Assert.Equal("client_tool_background_resolved_synchronous", disposition.Outcome.ReasonCode);
    }

    [Fact]
    public async Task ClientTool_NoAnswer_EndsTimedOut_Unsettled()
    {
        using var coordinator = new EventCoordinator();
        var (_, request) = ClientToolRequest(coordinator, CancellationToken.None, out var disposition);
        var middleware = new ClientToolMiddleware(new ClientToolConfig
        {
            InvokeTimeout = TimeSpan.FromMilliseconds(30),
            DisconnectionStrategy = ClientDisconnectionStrategy.FallbackMessage
        });

        await middleware.WrapFunctionCallAsync(request, _ => Task.FromResult<object?>("unreachable"), CancellationToken.None);

        Assert.Equal(FunctionInvocationDisposition.TimedOut, disposition.Outcome!.Disposition);
        Assert.Equal(FunctionBodySettlement.Unsettled, disposition.Settlement);
    }

    [Fact]
    public async Task ClientTool_CancelledWait_EndsCancelled()
    {
        using var coordinator = new EventCoordinator();
        using var cancellation = new CancellationTokenSource();
        var (_, request) = ClientToolRequest(coordinator, cancellation.Token, out var disposition);
        await using var inbox = coordinator.CreateInbox<ClientToolInvokeRequestEvent>();
        var middleware = new ClientToolMiddleware();

        var body = middleware.WrapFunctionCallAsync(request, _ => Task.FromResult<object?>("unreachable"), CancellationToken.None);
        await inbox.Reader.ReadAsync(TestCancellationToken);
        cancellation.Cancel();
        await body;

        Assert.Equal(FunctionInvocationDisposition.Cancelled, disposition.Outcome!.Disposition);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────

    private static AIFunction Tool(string name, Func<object?> body) =>
        HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult(body()), new HPDAIFunctionFactoryOptions { Name = name });

    private static (FunctionCallProcessor Processor, AgentMiddlewarePipeline Pipeline) Processor(
        IReadOnlyList<IAgentMiddleware> middlewares)
    {
        var pipeline = new AgentMiddlewarePipeline(middlewares);
        return (new FunctionCallProcessor(new EventCoordinator(), pipeline, new FunctionExecutionCore(pipeline), 10), pipeline);
    }

    private static (AgentContext Context, FunctionRequest Request) ClientToolRequest(
        EventCoordinator coordinator,
        CancellationToken cancellationToken,
        out FunctionBodyDisposition disposition)
    {
        var definition = new ClientToolDefinition
        {
            Name = "client_tool",
            Description = "A client tool",
            ParametersSchema = JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement
        };
        var function = ClientToolMiddleware.ConvertToolToAIFunction(definition, "client_harness", providerBinding: null);
        var state = AgentLoopState.InitialSafe(Array.Empty<ChatMessage>(), "run", "TestAgent");
        var agentContext = new AgentContext(
            "TestAgent",
            state,
            coordinator,
            session: null,
            thread: null,
            cancellationToken);
        disposition = new FunctionBodyDisposition();
        return (agentContext, new FunctionRequest
        {
            ExecutionContext = agentContext,
            BodyDisposition = disposition,
            Function = function,
            CallId = "call-client",
            Arguments = new Dictionary<string, object?>(),
            State = state,
            InvocationMode = new ResolvedFunctionInvocation
            {
                Mode = AgentInvocationMode.Synchronous,
                Policy = ClientToolPolicy.Resolve(null).InvocationModePolicy!.Value,
                Handling = AgentInvocationModeHandling.ToolBody
            }
        });
    }

    private sealed class DenyingMiddleware : IAgentMiddleware
    {
        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            context.Block(FunctionInvocationOutcome.Denied("test_policy"), "Denied by test policy.");
            return Task.CompletedTask;
        }
    }

    private sealed class RecoveryMessageMiddleware : IAgentMiddleware
    {
        public Task BeforeFunctionAsync(BeforeFunctionContext context, CancellationToken cancellationToken)
        {
            context.SetUnknownTargetResult("Retry with the revealed tool.", "collapsed_target_recovered");
            return Task.CompletedTask;
        }
    }

    private sealed class DomainFailureMiddleware : IAgentMiddleware
    {
        public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
        {
            if (context.Result is string text && text.Contains("\"ok\":false", StringComparison.Ordinal))
                context.SetOutcome(FunctionInvocationOutcome.Failed("domain_failure"));
            return Task.CompletedTask;
        }
    }

    private sealed class IterationCapture : IAgentMiddleware
    {
        public List<FunctionCallOutcome> Outcomes { get; } = [];

        public Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
        {
            Outcomes.AddRange(context.ToolOutcomes.Values);
            return Task.CompletedTask;
        }
    }
}
