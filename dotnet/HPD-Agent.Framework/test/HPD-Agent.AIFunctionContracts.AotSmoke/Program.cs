using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Serialization;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;
using HPD.Agent.Serialization;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

// Key-discriminated union, recursion and closed operator-keyed conditions, bound by generated code only.
var conditionFunction = (HPDAIFunctionFactory.HPDAIFunction)ConditionSmokeHarnessRegistration.CreateToolHarness(new ConditionSmokeHarness()).Single();
if (conditionFunction.JsonSchema.GetRawText().Contains("propertyNames", StringComparison.Ordinal))
    return 13;
using var conditionDocument = JsonDocument.Parse("""{"when":{"all":[{"equals":["${build.status}","succeeded"]},{"not":{"in":["${n}",[1,2]]}},{"upstream":"allDone"}]}}""");
var conditionArguments = new AIFunctionArguments();
conditionArguments.SetJson(conditionDocument.RootElement.Clone());
var conditionResult = await conditionFunction.InvokeAsync(conditionArguments, CreateContext(conditionFunction), CancellationToken.None);
if (conditionResult as string != "all(equals,not(in),upstream)")
    return 14;

using var freeKey = JsonDocument.Parse("""{"when":{"build.status":"succeeded"}}""");
using var mixedKeys = JsonDocument.Parse("""{"when":{"equals":[1,2],"in":[1,[1]]}}""");
using var tooDeep = JsonDocument.Parse("""{"when":{"not":{"not":{"not":{"not":{"equals":[1,2]}}}}}}""");
if (conditionFunction.ArgumentBinder!(freeKey.RootElement.Clone()).Errors is not [{ ErrorCode: "missing_union_key" }] ||
    conditionFunction.ArgumentBinder!(mixedKeys.RootElement.Clone()).Errors is not [{ ErrorCode: "ambiguous_union_key" }] ||
    conditionFunction.ArgumentBinder!(tooDeep.RootElement.Clone()).Errors is not [{ ErrorCode: "max_depth_exceeded" }])
{
    return 15;
}

var harness = new ContractSmokeHarness();
var function = ContractSmokeHarnessRegistration.CreateToolHarness(harness).Single();
var hpdFunction = (HPDAIFunctionFactory.HPDAIFunction)function;
if (hpdFunction.Replay != ReplayPolicy.Idempotent ||
    hpdFunction.OperationContract?.Actions["launch"].Replay != ReplayPolicy.Idempotent ||
    hpdFunction.OperationContract.Actions["continue"].Replay != ReplayPolicy.Never)
{
    return 8;
}

// An action that lets the model choose its invocation mode puts the whole function behind the invocation envelope:
// {"arguments": <domain schema>, "invocation": {"mode": ...}}. The action branches carry domain fields only.
var envelope = function.JsonSchema.GetProperty("properties");
if (!envelope.GetProperty("invocation").GetProperty("properties").TryGetProperty("mode", out _))
    return 3;
var requestSchema = envelope.GetProperty("arguments").GetProperty("properties").GetProperty("request");
if (requestSchema.GetProperty("oneOf").GetArrayLength() != 2)
    return 1;
var branches = requestSchema.GetProperty("oneOf");
if (branches[0].GetProperty("properties").TryGetProperty("invocationMode", out _) ||
    branches[1].GetProperty("properties").TryGetProperty("invocationMode", out _))
    return 3;

using var document = JsonDocument.Parse("""{"request":{"action":"launch","target":"worker","retries":[1,2]}}""");
var arguments = new AIFunctionArguments();
arguments.SetJson(document.RootElement.Clone());
// A model-choice function is only invoked once the pipeline has resolved its action and invocation mode.
var launchInvocation = new ResolvedFunctionInvocation
{
    Action = "launch",
    Mode = AgentInvocationMode.Synchronous,
    Policy = AgentInvocationModePolicy.SynchronousOnly,
    Handling = AgentInvocationModeHandling.Runtime,
    ValidatedAction = new ValidatedFunctionAction
    {
        Action = "launch",
        CanonicalJson = document.RootElement.GetProperty("request").Clone()
    },
    IngressProvenance = FunctionArgumentIngressProvenance.Original
};
var result = await ((HPDAIFunctionFactory.HPDAIFunction)function).InvokeAsync(
    arguments,
    CreateContext(function, invocation: launchInvocation),
    CancellationToken.None);

var subAgentFunction = SubAgentsFunctionFactory.Create([new SubAgentActionDescriptor
{
    ParentToolHarness = "AotSmokeHarness",
    RequiresToolHarnessActivation = false,
    Action = "reviewer",
    Description = "Reviews code.",
    CapabilityId = CapabilityId.Create("aot:reviewer"),
    Definition = SubAgent.FromConfig("reviewer", "reviewer-agent", "Reviews code.", new AgentConfig()),
    InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
    InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
    ContextPolicy = SubAgentContextPolicy.Fresh,
    RequiresPermission = true,
    BranchBinder = json => SubAgentGeneratedBranchBinder.Bind(json, allowContext: false)
}]);
if (!subAgentFunction.JsonSchema.GetRawText().Contains("reviewer", StringComparison.Ordinal))
    return 4;
using var subAgentBranch = JsonDocument.Parse("""{"input":"inspect"}""");
var subAgentBinding = SubAgentGeneratedBranchBinder.Bind(subAgentBranch.RootElement, allowContext: false);
if (subAgentBinding.Value is not BoundSubAgentStartAction { Input: "inspect", Context: null })
    return 6;
using var subAgentInvocationDocument = JsonDocument.Parse("""{"request":{"action":"reviewer","input":"inspect"}}""");
var subAgentArguments = new AIFunctionArguments();
subAgentArguments.SetJson(subAgentInvocationDocument.RootElement.Clone());
try
{
    _ = await ((HPDAIFunctionFactory.HPDAIFunction)subAgentFunction).InvokeAsync(
        subAgentArguments,
        CreateContext(subAgentFunction, subAgentInvocationDocument.RootElement.GetProperty("request")),
        CancellationToken.None);
    return 7;
}
catch (InvalidOperationException exception) when (
    exception.Message.Contains("subagent_creation_requires_session_store", StringComparison.Ordinal))
{
    // Verified action selection and the final generated branch binder executed. The
    // smoke context intentionally has no durable subagent runtime, so dispatch stops here.
}
var operationJson = JsonSerializer.Serialize<SubAgentActionResult>(new SubAgentOperationResult
{
    Status = SubAgentOperationStatus.Completed,
    Child = "reviewer-1",
    Output = "ok"
}, HPDJsonContext.Default.SubAgentActionResult);
var forkJson = JsonSerializer.Serialize(new ThreadForkResult
{
    ForkId = "fork-1",
    Source = new ThreadKey("s", "source"),
    Target = new ThreadKey("s", "target"),
    SourceBoundary = new ThreadJournalCursor(2),
    Status = ThreadForkOperationStatus.Committed
}, HPDJsonContext.Default.ThreadForkResult);
if (!operationJson.Contains("reviewer-1", StringComparison.Ordinal) ||
    !forkJson.Contains("fork-1", StringComparison.Ordinal))
    return 5;

var retryConfig = new RetryPolicySection
{
    ModelRetries = new() { MaxRetries = 2 },
    FunctionRetries = new()
    {
        MaxRetries = 1,
        RetryDelay = TimeSpan.Zero,
        Exclude = new() { Harnesses = ["OtherHarness"] }
    }
};
var retryJson = HpdAgentConfigSerializer.Serialize(new AgentConfig
{
    Name = "AOT Retry",
    Resilience = new ResilienceConfig { Retry = retryConfig }
});
var restored = HpdAgentConfigSerializer.Deserialize(retryJson);
if (restored?.Resilience?.Retry?.ModelRetries.MaxRetries != 2 ||
    restored.Resilience.Retry.FunctionRetries.MaxRetries != 1 ||
    restored.Resilience.Retry.FunctionRetries.Exclude.Harnesses.Single() != "OtherHarness")
{
    return 9;
}

var retryMiddleware = new RetryMiddleware(restored.Resilience.Retry);
var retryAttempts = 0;
var retryResult = await retryMiddleware.WrapFunctionCallAsync(
    RetryRequest(function),
    _ =>
    {
        retryAttempts++;
        if (retryAttempts == 1)
            throw new InvalidOperationException("transient");
        return Task.FromResult<object?>("retried");
    },
    CancellationToken.None);
if (!string.Equals(retryResult as string, "retried", StringComparison.Ordinal) || retryAttempts != 2)
    return 10;

var actionAttempts = 0;
try
{
    _ = await retryMiddleware.WrapFunctionCallAsync(
        RetryRequest(function, "continue"),
        _ =>
        {
            actionAttempts++;
            throw new InvalidOperationException("must not replay");
        },
        CancellationToken.None);
    return 11;
}
catch (InvalidOperationException exception) when (
    exception.Message == "must not replay" && actionAttempts == 1)
{
}

var updateDocument = JsonSerializer.Serialize(
    new UpdateAgentRequest
    {
        Config = new AgentConfigUpdate
        {
            Name = "AOT Updated Agent",
            MaxAgenticIterations = 20,
            ToolHarnesses = [],
            Clear = ["validation"]
        },
        ClearMetadata = true
    },
    HPDAgentApiJsonSerializerContext.Default.UpdateAgentRequest);
var restoredUpdate = JsonSerializer.Deserialize(
    updateDocument,
    HPDAgentApiJsonSerializerContext.Default.UpdateAgentRequest);
if (restoredUpdate?.Config?.Name != "AOT Updated Agent" ||
    restoredUpdate.Config.MaxAgenticIterations != 20 ||
    restoredUpdate.Config.ToolHarnesses?.Length != 0 ||
    restoredUpdate.Config.Clear.Single() != "validation" ||
    restoredUpdate.ClearMetadata != true)
{
    return 12;
}

return result as string == "worker:2" && harness.InvocationCount == 1 ? 0 : 2;

static FunctionRequest RetryRequest(AIFunction function, string? action = null)
{
    var state = AgentLoopState.InitialSafe([], "retry-run", "RetryAgent");
    return new FunctionRequest
    {
        Function = function,
        CallId = "retry-call",
        Arguments = new Dictionary<string, object?>(),
        State = state,
        InvocationMode = action is null
            ? null
            : new ResolvedFunctionInvocation
            {
                Action = action,
                Mode = AgentInvocationMode.Synchronous,
                Policy = AgentInvocationModePolicy.SynchronousOnly,
                Handling = AgentInvocationModeHandling.Runtime
            }
    };
}

static global::HPD.Agent.Middleware.FunctionExecutionContext CreateContext(
    AIFunction function,
    JsonElement? validatedAction = null,
    ResolvedFunctionInvocation? invocation = null)
{
    var state = AgentLoopState.InitialSafe([], "aot-run", "AotAgent");
    var session = new global::HPD.Agent.Session("aot-session");
    var thread = new global::HPD.Agent.Thread("aot-session", "AotAgent") { Id = "aot-thread" };
    var agentContext = new global::HPD.Agent.Middleware.AgentContext(
        "AotAgent",
        state,
        new EventCoordinator(),
        session,
        thread,
        CancellationToken.None);
    var before = agentContext.AsBeforeFunction(
        function,
        "aot-call",
        new Dictionary<string, object?>(),
        new AgentRunConfig(),
        toolharnessName: null,
        skillName: null);
    return global::HPD.Agent.Middleware.FunctionExecutionContext.CreateChild(
        before,
        new FunctionRequest
        {
            Function = function,
            CallId = "aot-call",
            Arguments = new Dictionary<string, object?>(),
            State = state,
            ResultMetadata = new ToolResultMetadata(),
            EventCoordinator = agentContext.EventCoordinator,
            InvocationMode = invocation ?? (validatedAction is { } action
                ? new ResolvedFunctionInvocation
                {
                    Action = "reviewer",
                    Mode = AgentInvocationMode.Synchronous,
                    Policy = AgentInvocationModePolicy.SynchronousOnly,
                    Handling = AgentInvocationModeHandling.ToolBody,
                    ValidatedAction = new ValidatedFunctionAction
                    {
                        Action = "reviewer",
                        CanonicalJson = action.Clone()
                    },
                    IngressProvenance = FunctionArgumentIngressProvenance.Original
                }
                : null)
        });
}

public sealed partial class ContractSmokeHarness
{
    public int InvocationCount { get; private set; }

    [AIFunction(Replay = ReplayPolicy.Idempotent)]
    public string Execute(OperationRequest request)
    {
        InvocationCount++;
        return request switch
        {
            LaunchRequest launch => $"{launch.Target}:{launch.Retries.Count}",
            ContinueRequest continueRequest => continueRequest.DebugTreeId,
            _ => throw new InvalidOperationException("Unsupported request.")
        };
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
[JsonDerivedType(typeof(LaunchRequest), "launch")]
[JsonDerivedType(typeof(ContinueRequest), "continue")]
public abstract record OperationRequest;

[AIFunctionAction("launch")]
public sealed record LaunchRequest(string Target, IReadOnlyList<int> Retries) : OperationRequest;

[AIFunctionAction("continue",
    InvocationModePolicy = AIFunctionActionInvocationModePolicy.ModelChoice,
    InvocationModeHandling = AIFunctionActionInvocationModeHandling.ToolBody,
    Replay = ActionReplayPolicy.Never)]
public sealed record ContinueRequest(string DebugTreeId, int? ThreadId = null) : OperationRequest;


public sealed partial class ConditionSmokeHarness
{
    [AIFunction]
    public string Check(Condition when) => Describe(when);

    private static string Describe(Condition condition) => condition switch
    {
        AllCondition all => "all(" + string.Join(",", all.All.Select(Describe)) + ")",
        NotCondition not => "not(" + Describe(not.Not) + ")",
        UpstreamCondition => "upstream",
        EqualsCondition => "equals",
        InCondition => "in",
        _ => "unknown"
    };
}

[AIKeyedUnion]
[AIRecursiveContract(MaxDepth = 4)]
[JsonDerivedType(typeof(AllCondition))]
[JsonDerivedType(typeof(NotCondition))]
[JsonDerivedType(typeof(UpstreamCondition))]
[JsonDerivedType(typeof(EqualsCondition))]
[JsonDerivedType(typeof(InCondition))]
public abstract record Condition;

public sealed record AllCondition : Condition
{
    [AIUnionKey] public required IReadOnlyList<Condition> All { get; init; }
}

public sealed record NotCondition : Condition
{
    [AIUnionKey] public required Condition Not { get; init; }
}

public sealed record UpstreamCondition : Condition
{
    [AIUnionKey] public required string Upstream { get; init; }
}

public sealed record EqualsCondition : Condition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("equals")] public required JsonElement Operands { get; init; }
}

public sealed record InCondition : Condition
{
    [AIUnionKey, AIJsonValue, JsonPropertyName("in")] public required JsonElement Operands { get; init; }
}
