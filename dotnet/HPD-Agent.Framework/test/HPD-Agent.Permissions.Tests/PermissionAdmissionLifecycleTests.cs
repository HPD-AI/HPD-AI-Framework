using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Serialization;
using HPD.Events;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests;

public sealed class PermissionAdmissionLifecycleTests
{
    [Fact]
    public async Task SessionApprovalIsResolvedThenCheckpointedAndReusedWithoutAnotherPrompt()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stateFactories = AgentGeneratedRegistry.Snapshot().States
            .ToDictionary(factory => factory.FullyQualifiedName, StringComparer.Ordinal);
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var admission = fixture.Admit("first", timeout.Token);
        var request = await inbox.Reader.ReadAsync(timeout.Token);
        Assert.Contains(request.Choices, choice => choice.Id == "allow_session");
        Assert.Equal("write", request.FunctionName);
        Assert.NotNull(request.Invocation);
        Assert.Equal(AgentInvocationMode.Synchronous, request.Invocation.Mode);
        Assert.Equal(PermissionInputValidation.None, request.Invocation.Validation);
        Assert.Equal(FunctionArgumentIngressProvenance.Canonicalized, request.Invocation.IngressProvenance);
        Assert.Equal(request.Invocation, request.GetPrompt().Invocation);
        Assert.Equal(System.Text.Json.JsonValueKind.Object,
            request.Arguments!.Value.ValueKind);
        var response = new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_session");
        var accepted = await fixture.Events.RespondAsync(request.RequestId, response,
            async (value, token) => await fixture.Publisher.CommitAndPublishAsync(fixture.Key, (AgentEvent)value, token));
        Assert.True(accepted.Accepted);
        Assert.IsType<Invoke>(await admission);
        Assert.True(PermissionStateCheckpoint.IsPending(fixture.Context));
        Assert.Throws<InvalidOperationException>(() => PermissionStateCheckpoint.EnsureSaved(fixture.Context));
        await PermissionStateCheckpoint.SaveAsync(fixture.Context, stateFactories, timeout.Token);
        Assert.False(PermissionStateCheckpoint.IsPending(fixture.Context));
        Assert.Contains(PermissionDecisionIndex.StateKey, fixture.Session.MiddlewareState.Keys);
        var second = Assert.IsType<Invoke>(await fixture.Admit("second", timeout.Token));
        Assert.Equal(PermissionGrantSource.StoredDecision, second.Grant!.Source);
        Assert.False(PermissionStateCheckpoint.IsPending(fixture.Context));
        var events = await fixture.Journal();
        var persistedRequest = Assert.Single(events.OfType<PermissionRequestEvent>());
        Assert.Equal("write", persistedRequest.FunctionName);
        Assert.Equal(request.Invocation, persistedRequest.Invocation);
        Assert.Equal(System.Text.Json.JsonValueKind.Object,
            persistedRequest.Arguments!.Value.ValueKind);
        Assert.Single(events.OfType<PermissionResponseEvent>());
        Assert.Equal(2, events.OfType<PermissionResolvedEvent>().Count());
        Assert.Equal(2, events.OfType<PermissionEvaluatedEvent>().Count());
    }

    [Fact]
    public async Task SessionApprovalForSynchronousCallDoesNotAuthorizeBackgroundCall()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var first = fixture.Admit("first", timeout.Token);
        var firstRequest = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(firstRequest.RequestId, firstRequest.SourceName, "allow_session"));
        Assert.IsType<Invoke>(await first);
        await PermissionStateCheckpoint.SaveAsync(fixture.Context, UnifiedPermissionModelTests.Factories(), timeout.Token);
        var background = new ResolvedFunctionInvocation
        {
            Mode = AgentInvocationMode.Background, Policy = AgentInvocationModePolicy.ModelChoice,
            Handling = AgentInvocationModeHandling.Runtime
        };

        var second = fixture.Admit("second", timeout.Token, invocation: background);
        var secondRequest = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(secondRequest.RequestId, secondRequest.SourceName, "deny_once"));

        Assert.IsType<Reject>(await second);
        Assert.NotEqual(firstRequest.RequestId, secondRequest.RequestId);
    }

    [Fact]
    public async Task SessionApprovalDoesNotCarryOverToChangedSourceRevision()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        static AIFunction CreateFunction(string revision) => HPDAIFunctionFactory.Create(
            (_, _, _) => Task.FromResult<object?>("ok"), new()
            {
                Name = "write", PermissionSourceRevision = revision,
                FunctionPermission = AIFunctionPermissionDeclaration.Required("write"),
                SchemaProvider = () => JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone()
            });
        fixture.Function = CreateFunction("endpoint-a");
        var first = fixture.Admit("first", timeout.Token);
        var firstRequest = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(firstRequest.RequestId, firstRequest.SourceName, "allow_session"));
        Assert.IsType<Invoke>(await first);
        await PermissionStateCheckpoint.SaveAsync(fixture.Context, UnifiedPermissionModelTests.Factories(), timeout.Token);

        fixture.Function = CreateFunction("endpoint-b");
        var second = fixture.Admit("second", timeout.Token);
        var secondRequest = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(secondRequest.RequestId, secondRequest.SourceName, "deny_once"));
        Assert.IsType<Reject>(await second);
    }

    [Fact]
    public async Task ReusableApprovalRemainsAvailableBeyondFormerRecordCap()
    {
        await using var fixture = await Fixture.Create();
        var state = new PermissionDecisionStateData();
        for (var index = 0; index < 300; index++)
        {
            var key = new PermissionDecisionKey("coding", $"other/{index}", null, "v1")
            {
                Scope = new("source", $"function/{index}", "schema-1", "1", AgentInvocationMode.Synchronous,
                    FunctionInputContractKind.HpdOwned, PermissionInputValidation.HpdCanonical,
                    FunctionArgumentIngressProvenance.Original)
            };
            state = PermissionDecisionIndex.Apply(state, new PermissionDecisionRecord
            {
                RecordId = PermissionRecordIdentity.Create(key, PermissionPersistenceKind.Session),
                RequestId = $"previous-{index}",
                Key = key,
                Persistence = PermissionPersistenceKind.Session,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        fixture.Context.UpdateState(value => value with
        {
            MiddlewareState = value.MiddlewareState.SetState(
                PermissionDecisionIndex.StateKey, state)
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var admission = fixture.Admit("uncapped", timeout.Token);
        var request = await inbox.Reader.ReadAsync(timeout.Token);
        Assert.Contains(request.Choices, choice => choice.Id == "allow_session");
        Assert.Null(request.PersistenceUnavailableReason);
        var accepted = await fixture.Events.RespondAsync(request.RequestId,
            new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_session"),
            async (value, token) => await fixture.Publisher.CommitAndPublishAsync(
                fixture.Key, (AgentEvent)value, token));
        Assert.True(accepted.Accepted);
        Assert.IsType<Invoke>(await admission);
        await PermissionStateCheckpoint.SaveAsync(
            fixture.Context, UnifiedPermissionModelTests.Factories(), timeout.Token);
        Assert.Equal(301, fixture.Context.State.MiddlewareState
            .GetState<PermissionDecisionStateData>(PermissionDecisionIndex.StateKey)!
            .Decisions.Length);
    }

    [Fact]
    public async Task UnversionedPolicyWithOnlyReusableAllowFailsClosed()
    {
        var policy = new PermissionPolicyResult
        {
            Outcome = new PermissionAsk("Confirm", null, null,
            [
                new PermissionChoice("allow_session", "Allow for session", PermissionDecisionKind.Allow),
                new PermissionChoice("deny_once", "Deny", PermissionDecisionKind.Deny)
            ]),
            PersistenceByChoice = new Dictionary<string, PermissionPersistenceProposal>
            {
                ["allow_session"] = new() { Kind = PermissionPersistenceKind.Session }
            }
        };
        await using var fixture = await Fixture.Create(policyResult: policy, semanticVersion: null);

        var result = await fixture.Admit("unversioned", CancellationToken.None);

        Assert.IsType<ContinueAfterFeedback>(result);
        Assert.False(PermissionStateCheckpoint.IsPending(fixture.Context));
        Assert.Empty((await fixture.Journal()).OfType<PermissionRequestEvent>());
    }

    [Fact]
    public async Task MissingStableIdStripsReusableChoicesAndDenialDoesNotCreateState()
    {
        await using var fixture = await Fixture.Create(stableId: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var admission = fixture.Admit("call", timeout.Token);
        var request = await inbox.Reader.ReadAsync(timeout.Token);
        Assert.Equal(PersistenceUnavailableReason.NoStableAgentId, request.PersistenceUnavailableReason);
        Assert.DoesNotContain(request.Choices, choice => choice.Id == "allow_session");
        fixture.Events.Respond(new PermissionResponseEvent(request.RequestId, request.SourceName, "deny_once"));
        Assert.IsType<Reject>(await admission);
        Assert.False(PermissionStateCheckpoint.IsPending(fixture.Context));
        Assert.Null(fixture.Context.State.MiddlewareState.GetState<PermissionDecisionStateData>(PermissionDecisionIndex.StateKey));
    }

    [Fact]
    public async Task AutoapprovalEvaluatesAndResolvesWithoutRememberingAnything()
    {
        await using var fixture = await Fixture.Create();
        var config = new AgentRunConfig { Security = new() { Approval = AgentApprovalPolicy.AutoApprove } };
        var result = Assert.IsType<Invoke>(await fixture.Admit("automatic", CancellationToken.None, config));
        Assert.Equal(PermissionGrantSource.HostAutoApprove, result.Grant!.Source);
        Assert.Null(result.Grant.ChoiceId);
        Assert.False(PermissionStateCheckpoint.IsPending(fixture.Context));
        var events = await fixture.Journal();
        Assert.Single(events.OfType<PermissionEvaluatedEvent>());
        Assert.Single(events.OfType<PermissionResolvedEvent>());
        Assert.Empty(events.OfType<PermissionRequestEvent>());
    }

    [Fact]
    public async Task RequiredSerializerFailureBlocksCurrentAndLaterUseOfFailedSessionObject()
    {
        await using var fixture = await Fixture.Create();
        fixture.Context.UpdateState(state => state with
        { MiddlewareState = state.MiddlewareState.SetState(PermissionDecisionIndex.StateKey, new PermissionDecisionStateData()) });
        PermissionStateCheckpoint.MarkPending(fixture.Context);
        var factories = UnifiedPermissionModelTests.Factories().ToDictionary(pair => pair.Key, pair => pair.Value);
        factories[PermissionDecisionIndex.StateKey] = factories[PermissionDecisionIndex.StateKey] with
        { Serialize = _ => throw new InvalidOperationException("serializer failed") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => PermissionStateCheckpoint.SaveAsync(fixture.Context, factories, CancellationToken.None));
        Assert.True(PermissionStateCheckpoint.IsPending(fixture.Context));
        Assert.Throws<InvalidOperationException>(() => PermissionStateCheckpoint.EnsureSaved(fixture.Context));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PermissionStateCheckpoint.SaveAsync(fixture.NewContext(),
            UnifiedPermissionModelTests.Factories(), CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ExecutionDriverSavesOnceAfterAdmissionBeforeAnyBody(int calls)
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var bodies = 0;
        var function = HPDAIFunctionFactory.Create((_, _, _) =>
        {
            Assert.Equal(2, fixture.Store.SaveCount); // initial session + one checkpoint
            PermissionStateCheckpoint.EnsureSaved(fixture.Context);
            Interlocked.Increment(ref bodies);
            return Task.FromResult<object?>("ok");
        }, new() { Name = "write", FunctionPermission = AIFunctionPermissionDeclaration.Required("write"),
            SchemaProvider = () => JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}").RootElement.Clone() });
        var pipeline = new AgentMiddlewarePipeline(new IAgentMiddleware[] { fixture.Middleware });
        var core = new FunctionExecutionCore(pipeline);
        var processor = new FunctionCallProcessor(fixture.Events, pipeline, core, 10,
            stateFactories: UnifiedPermissionModelTests.Factories());
        var execution = processor.ExecuteToolsAsync([], Enumerable.Range(0, calls)
            .Select(index => new FunctionCallContent("call-" + index, "write", new Dictionary<string, object?>())).ToList(),
            new ChatOptions { Tools = [function] }, fixture.Context.State, new(), fixture.Context, timeout.Token);
        var request = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_session"));
        await execution;
        Assert.Equal(calls, bodies);
        Assert.Equal(2, fixture.Store.SaveCount);
        Assert.Single((await fixture.Journal()).OfType<PermissionRequestEvent>());
    }

    [Fact]
    public async Task StoreFailurePreventsEveryBatchBody()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var bodies = 0;
        var function = HPDAIFunctionFactory.Create((_, _, _) =>
        { bodies++; return Task.FromResult<object?>("ok"); }, new()
        { Name = "write", FunctionPermission = AIFunctionPermissionDeclaration.Required("write"),
          SchemaProvider = () => JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}").RootElement.Clone() });
        var pipeline = new AgentMiddlewarePipeline(new IAgentMiddleware[] { fixture.Middleware });
        var processor = new FunctionCallProcessor(fixture.Events, pipeline, new FunctionExecutionCore(pipeline), 10,
            stateFactories: UnifiedPermissionModelTests.Factories());
        var execution = processor.ExecuteToolsAsync([], [new("one", "write", new Dictionary<string, object?>()),
            new("two", "write", new Dictionary<string, object?>())], new ChatOptions { Tools = [function] },
            fixture.Context.State, new(), fixture.Context, timeout.Token);
        var request = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Store.FailSave = true;
        fixture.Events.Respond(new PermissionResponseEvent(request.RequestId, request.SourceName, "allow_session"));
        await Assert.ThrowsAsync<IOException>(() => execution);
        Assert.Equal(0, bodies);
        Assert.True(PermissionStateCheckpoint.IsPending(fixture.Context));
    }

    [Fact]
    public async Task UnrelatedSerializerFailureDoesNotBlockRequiredApprovalSave()
    {
        await using var fixture = await Fixture.Create();
        fixture.Context.UpdateState(state => state with { MiddlewareState = state.MiddlewareState
            .SetState(PermissionDecisionIndex.StateKey, new PermissionDecisionStateData()).SetState("other", new object()) });
        fixture.Session.MiddlewareState["other"] = "previous";
        PermissionStateCheckpoint.MarkPending(fixture.Context);
        var factories = UnifiedPermissionModelTests.Factories().ToDictionary(pair => pair.Key, pair => pair.Value);
        factories["other"] = new("other", typeof(object), "other", 1, true, StateScope.Session,
            _ => new object(), _ => throw new InvalidOperationException("unrelated serializer"));
        await PermissionStateCheckpoint.SaveAsync(fixture.Context, factories, CancellationToken.None);
        Assert.False(PermissionStateCheckpoint.IsPending(fixture.Context));
        Assert.Equal("previous", fixture.Session.MiddlewareState["other"]);
    }

    [Fact]
    public async Task InterruptingDenialPreventsApprovedAndUnadmittedBatchBodies()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var bodies = 0;
        var function = HPDAIFunctionFactory.Create((_, _, _) =>
        { bodies++; return Task.FromResult<object?>("ok"); }, new()
        { Name = "write", FunctionPermission = AIFunctionPermissionDeclaration.Required("write"),
          SchemaProvider = () => JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}").RootElement.Clone() });
        var pipeline = new AgentMiddlewarePipeline(new IAgentMiddleware[] { fixture.Middleware });
        var processor = new FunctionCallProcessor(fixture.Events, pipeline, new FunctionExecutionCore(pipeline), 10,
            stateFactories: UnifiedPermissionModelTests.Factories());
        var execution = processor.ExecuteToolsAsync([], Enumerable.Range(0, 3)
            .Select(i => new FunctionCallContent("call-" + i, "write", new Dictionary<string, object?>())).ToList(),
            new ChatOptions { Tools = [function] }, fixture.Context.State, new(), fixture.Context, timeout.Token);
        var first = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(first.RequestId, first.SourceName, "allow_once"));
        var second = await inbox.Reader.ReadAsync(timeout.Token);
        fixture.Events.Respond(new PermissionResponseEvent(second.RequestId, second.SourceName, "deny_once"));
        await execution;
        Assert.Equal(0, bodies);
        Assert.True(fixture.Context.State.IsTerminated);
        Assert.Equal(2, (await fixture.Journal()).OfType<PermissionRequestEvent>().Count());
    }

    [Theory]
    [InlineData(PermissionDeniedBehavior.InterruptTurn)]
    [InlineData(PermissionDeniedBehavior.ReturnToModel)]
    public async Task PolicyDenialOutranksAutoapprovalAndHonorsBehavior(PermissionDeniedBehavior behavior)
    {
        await using var fixture = await Fixture.Create(policyResult: new()
        { Outcome = new PermissionDeny("Prohibited", behavior) });
        var result = await fixture.Admit("denied", CancellationToken.None,
            new() { Security = new() { Approval = AgentApprovalPolicy.AutoApprove } });
        if (behavior == PermissionDeniedBehavior.InterruptTurn) Assert.IsType<Reject>(result);
        else Assert.IsType<ContinueAfterFeedback>(result);
        var terminal = Assert.Single((await fixture.Journal()).OfType<PermissionResolvedEvent>());
        Assert.Equal(PermissionGrantSource.PolicyDecision, terminal.DecisionSource);
        Assert.Equal(PermissionDecisionKind.Deny, terminal.DecisionKind);
    }

    [Theory]
    [InlineData(PermissionDeniedBehavior.InterruptTurn)]
    [InlineData(PermissionDeniedBehavior.ReturnToModel)]
    public async Task PolicyDenialBlocksTheCallAsDenied(PermissionDeniedBehavior behavior)
    {
        await using var fixture = await Fixture.Create(policyResult: new()
        { Outcome = new PermissionDeny("Prohibited", behavior) });
        var config = new AgentRunConfig();
        var context = fixture.Context.AsBeforeFunction(fixture.Function, "denied", new Dictionary<string, object?>(), config);
        context.ResolvedFunction = fixture.Middleware.ResolveFunction(fixture.Function, null, config, agentConfig: null);

        await fixture.Middleware.BeforeFunctionAsync(context, CancellationToken.None);

        Assert.True(context.IsBlocked);
        Assert.Equal(FunctionInvocationDisposition.Denied, context.BlockOutcome!.Disposition);
        Assert.Equal("permission_denied", context.BlockOutcome.ReasonCode);
        Assert.Equal(FunctionBodySettlement.NotStarted, context.BlockSettlement);
        // Rejection interrupts the turn; feedback returns the denial to the model and the turn continues.
        Assert.Equal(behavior == PermissionDeniedBehavior.InterruptTurn, fixture.Context.State.IsTerminated);
    }

    [Fact]
    public async Task ConstructionBypassSkipsPolicyAndRecordsOneResolution()
    {
        await using var fixture = await Fixture.Create(policyResult: new()
        { Outcome = new PermissionDeny("Prohibited") }, mode: AuthorizationMode.Bypass);
        var result = Assert.IsType<Invoke>(await fixture.Admit("bypass", CancellationToken.None));
        Assert.Equal(PermissionGrantSource.HostBypass, result.Grant!.Source);
        var journal = await fixture.Journal();
        Assert.Single(journal.OfType<PermissionResolvedEvent>());
        Assert.Empty(journal.OfType<PermissionEvaluatedEvent>());
        Assert.Empty(journal.OfType<PermissionRequestEvent>());
    }

    [Fact]
    public async Task PermissionGrantBindsExecutionModeAndFunctionContract()
    {
        await using var fixture = await Fixture.Create(mode: AuthorizationMode.Bypass);
        var mode = new ResolvedFunctionInvocation
        {
            Mode = AgentInvocationMode.Background,
            Policy = AgentInvocationModePolicy.ModelChoice,
            Handling = AgentInvocationModeHandling.ToolBody
        };
        var config = new AgentRunConfig();
        using var one = JsonDocument.Parse("1");
        using var onePointZero = JsonDocument.Parse("1.0");
        var arguments = new Dictionary<string, object?> { ["value"] = one.RootElement.Clone() };
        var context = fixture.Context.AsBeforeFunction(fixture.Function, "mode-call", arguments, config);
        var resolved = fixture.Middleware.ResolveFunction(fixture.Function, mode, config, agentConfig: null);
        var admission = Assert.IsType<Invoke>(await fixture.Middleware.AuthorizeCallAsync(
            context, resolved, "mode-call", arguments, mode, config, CancellationToken.None));
        var stamp = admission.Grant!.Authority;

        Assert.Equal(AgentInvocationMode.Background, stamp.Mode);
        Assert.Equal(AgentInvocationModePolicy.ModelChoice, stamp.InvocationPolicy);
        Assert.Equal(AgentInvocationModeHandling.ToolBody, stamp.InvocationHandling);
        var function = Assert.IsType<HPDAIFunctionFactory.HPDAIFunction>(fixture.Function);
        Assert.Equal(function.ContractDescriptor?.CanonicalSchemaFingerprint, stamp.ContractFingerprint);

        context.PermissionGrant = admission.Grant;
        context.PermissionRequired = true;
        var call = new FunctionCallContent("mode-call", fixture.Function.Name, arguments);
        var preparation = new FunctionExecutionPreparation(call, null, fixture.Function, arguments,
            mode, null, context, null, null, null);
        var request = new FunctionRequest
        {
            Function = fixture.Function, CallId = call.CallId, Arguments = arguments,
            State = fixture.Context.State, PermissionGrant = admission.Grant,
            PermissionRequired = true, InvocationMode = mode
        };
        FunctionExecutionCore.VerifyPreparedAuthority(preparation, request);
        var altered = request with { InvocationMode = mode with { Mode = AgentInvocationMode.Synchronous } };
        var error = Assert.Throws<InvalidOperationException>(
            () => FunctionExecutionCore.VerifyPreparedAuthority(preparation, altered));
        Assert.Contains("permission_authority_drift", error.Message);
        var changedNumber = request with
        {
            Arguments = new Dictionary<string, object?> { ["value"] = onePointZero.RootElement.Clone() }
        };
        Assert.Throws<InvalidOperationException>(() =>
            FunctionExecutionCore.VerifyPreparedAuthority(preparation, changedNumber));
    }

    [Fact]
    public async Task PlanDerivedInputBindsPermissionToFrozenArgumentsAndRejectsAChangeAfterAdmission()
    {
        await using var fixture = await Fixture.Create(mode: AuthorizationMode.Bypass);
        var config = new AgentRunConfig();
        var mode = new ResolvedFunctionInvocation
        {
            Mode = AgentInvocationMode.Synchronous,
            Policy = AgentInvocationModePolicy.SynchronousOnly,
            Handling = AgentInvocationModeHandling.Runtime,
            IngressProvenance = FunctionArgumentIngressProvenance.Canonicalized
        };
        var derived = FunctionExecutionCore.FreezeDerivedPlanInput(new FunctionCallContent(
            "derived-call", fixture.Function.Name, new Dictionary<string, object?> { ["value"] = 1 }));
        var arguments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(derived.Arguments);
        var context = fixture.Context.AsBeforeFunction(fixture.Function, "derived-call", arguments, config);
        var resolved = fixture.Middleware.ResolveFunction(fixture.Function, mode, config, agentConfig: null);
        var admission = Assert.IsType<Invoke>(await fixture.Middleware.AuthorizeCallAsync(
            context, resolved, "derived-call", arguments, mode, config, CancellationToken.None));
        Assert.Equal(FunctionArgumentIngressProvenance.Canonicalized, admission.Grant!.Key.Scope!.IngressProvenance);

        context.PermissionGrant = admission.Grant;
        context.PermissionRequired = true;
        var preparation = new FunctionExecutionPreparation(derived, null, fixture.Function, arguments,
            mode, null, context, null, null, null);
        var request = new FunctionRequest
        {
            Function = fixture.Function, CallId = derived.CallId, Arguments = arguments,
            State = fixture.Context.State, PermissionGrant = admission.Grant,
            PermissionRequired = true, InvocationMode = mode
        };
        FunctionExecutionCore.VerifyPreparedAuthority(preparation, request);

        var changed = request with
        {
            Arguments = new Dictionary<string, object?> { ["value"] = JsonDocument.Parse("2").RootElement.Clone() }
        };
        var error = Assert.Throws<InvalidOperationException>(
            () => FunctionExecutionCore.VerifyPreparedAuthority(preparation, changed));
        Assert.Contains("permission_authority_drift", error.Message);
    }

    // ---- the approval-wait signal of a plan's calls (048 6.7b) ----

    private static BeforeFunctionContext PlanCall(AgentContext context, AIFunction function, string call, string? planId)
    {
        var arguments = new Dictionary<string, object?>();
        var step = context.AsBeforeFunction(function, call, arguments, new());
        var identity = new InvocationIdentity("i-" + call, "e", null, call, "g", 0, planId is null ? null : new PlanLink(planId, "s", null, 1));
        step.SetGroup(new InvocationGroupView("g", InvocationGroupKind.Single,
            [new InvocationGroupCall(identity, call, function.Name, function, arguments, null)], 0, null));
        return step;
    }

    [Theory]
    [InlineData("allow_once")]
    [InlineData("deny_once")]
    public async Task AWaitOfAPlanCallIsSignalledAtItsStartAndItsEnd_WhetherApprovedOrDenied(string choice)
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var signal = new List<bool>();
        using var watch = fixture.Context.ApprovalWaits.Watch("plan-1", open => { lock (signal) signal.Add(open); return ValueTask.CompletedTask; });
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var step = PlanCall(fixture.Context, fixture.Function, "c1", "plan-1");
        var admission = fixture.Middleware.AuthorizeCallAsync(step, fixture.Middleware.ResolveFunction(fixture.Function, null, new(), null), "c1",
            new Dictionary<string, object?>(), null, new(), timeout.Token).AsTask();

        var request = await inbox.Reader.ReadAsync(timeout.Token);
        Assert.Equal([true], signal.ToArray());
        fixture.Events.Respond(new PermissionResponseEvent(request.RequestId, request.SourceName, choice));
        await admission;

        Assert.Equal([true, false], signal.ToArray());
    }

    [Fact]
    public async Task AWaitCancelledWithItsExecutionIsSignalledAsEnded()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var execution = new CancellationTokenSource();
        var context = new AgentContext("coding", AgentLoopState.Initial([], Guid.NewGuid().ToString(), "coding"), fixture.Events,
            fixture.Session, fixture.Thread, execution.Token, fixture.Publisher, services: new EmptyServices());
        var signal = new List<bool>();
        using var watch = context.ApprovalWaits.Watch("plan-1", open => { lock (signal) signal.Add(open); return ValueTask.CompletedTask; });
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();
        var step = PlanCall(context, fixture.Function, "c1", "plan-1");
        var admission = fixture.Middleware.AuthorizeCallAsync(step, fixture.Middleware.ResolveFunction(fixture.Function, null, new(), null), "c1",
            new Dictionary<string, object?>(), null, new(), timeout.Token).AsTask();
        await inbox.Reader.ReadAsync(timeout.Token);
        Assert.Equal([true], signal.ToArray());

        execution.Cancel();
        await admission;

        Assert.Equal([true, false], signal.ToArray());
    }

    [Fact]
    public async Task ACallOfNoPlan_OrOfAnotherPlan_IsNotSignalled()
    {
        await using var fixture = await Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var signal = new List<bool>();
        using var watch = fixture.Context.ApprovalWaits.Watch("plan-1", open => { lock (signal) signal.Add(open); return ValueTask.CompletedTask; });
        await using var inbox = fixture.Events.CreateInbox<PermissionRequestEvent>();

        foreach (var planId in new string?[] { null, "plan-2" })
        {
            var step = PlanCall(fixture.Context, fixture.Function, "c-" + planId, planId);
            var admission = fixture.Middleware.AuthorizeCallAsync(step, fixture.Middleware.ResolveFunction(fixture.Function, null, new(), null),
                "c-" + planId, new Dictionary<string, object?>(), null, new(), timeout.Token).AsTask();
            var request = await inbox.Reader.ReadAsync(timeout.Token);
            fixture.Events.Respond(new PermissionResponseEvent(request.RequestId, request.SourceName, "deny_once"));
            await admission;
        }

        Assert.Empty(signal);
    }

    private sealed class ConstantPolicy(PermissionPolicyResult result) : IPermissionPolicy
    {
        public ValueTask<PermissionPolicyResult> EvaluateAsync(PreparedPermissionInput input,
            PermissionEvaluationContext context, CancellationToken token) => ValueTask.FromResult(result);
    }
    private sealed class EmptyServices : IServiceProvider { public object? GetService(Type type) => null; }

    private sealed class CountingStore(ISessionStore inner) : ISessionStore
    {
        internal int SaveCount;
        internal bool FailSave;
        public AgentEventCodec EventCodec => inner.EventCodec;
        public Task<HPD.Agent.Session?> LoadSessionAsync(string id, CancellationToken ct = default) => inner.LoadSessionAsync(id, ct);
        public Task SaveSessionAsync(HPD.Agent.Session session, CancellationToken ct = default)
        { if (FailSave) throw new IOException("injected save failure"); SaveCount++; return inner.SaveSessionAsync(session, ct); }
        public ValueTask<bool> TryCreateSessionAsync(HPD.Agent.Session session, CancellationToken ct = default) => inner.TryCreateSessionAsync(session, ct);
        public Task<List<string>> ListSessionIdsAsync(CancellationToken ct = default) => inner.ListSessionIdsAsync(ct);
        public Task DeleteSessionAsync(string id, CancellationToken ct = default) => inner.DeleteSessionAsync(id, ct);
        public ValueTask<ThreadEventAppendResult> AppendThreadEventsAsync(ThreadKey key, IReadOnlyList<AgentEvent> events, ThreadAppendCondition condition = default, CancellationToken ct = default) => inner.AppendThreadEventsAsync(key, events, condition, ct);
        public ValueTask<ThreadDescriptor?> GetThreadAsync(ThreadKey key, CancellationToken ct = default) => inner.GetThreadAsync(key, ct);
        public IAsyncEnumerable<ThreadDescriptor> ListThreadsAsync(string id, ThreadListRequest request, CancellationToken ct = default) => inner.ListThreadsAsync(id, request, ct);
        public IAsyncEnumerable<ThreadExecutionStart> ListExecutionStartsAsync(ThreadExecutionQuery query, CancellationToken ct = default) => inner.ListExecutionStartsAsync(query, ct);
        public ValueTask<InputReceiptRecording> RecordInputReceiptAsync(string sessionId, InputReceipt receipt, InputReceiptRetention retention, CancellationToken ct = default) => inner.RecordInputReceiptAsync(sessionId, receipt, retention, ct);
        public ValueTask<ThreadEventHead?> GetThreadEventHeadAsync(ThreadKey key, CancellationToken ct = default) => inner.GetThreadEventHeadAsync(key, ct);
        public IAsyncEnumerable<ThreadEventBatch> ReadThreadEventsAsync(ThreadKey key, ThreadEventReadRequest request, CancellationToken ct = default) => inner.ReadThreadEventsAsync(key, request, ct);
        public IAsyncEnumerable<ThreadEventBatch> ObserveThreadEventsAsync(ThreadKey key, ThreadJournalCursor cursor, ThreadObservationOptions options, CancellationToken ct = default) => inner.ObserveThreadEventsAsync(key, cursor, options, ct);
        public Task DeleteThreadAsync(string session, string thread, CancellationToken ct = default) => inner.DeleteThreadAsync(session, thread, ct);
        public Task<int> DeleteInactiveSessionsAsync(TimeSpan age, bool dryRun = false, CancellationToken ct = default) => inner.DeleteInactiveSessionsAsync(age, dryRun, ct);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        internal required CountingStore Store;
        internal required HPD.Agent.Session Session;
        internal required HPD.Agent.Thread Thread;
        internal required EventCoordinator Events;
        internal required AgentEventPublisher Publisher;
        internal required PermissionMiddleware Middleware;
        internal required AIFunction Function;
        internal required AgentContext Context;
        internal ThreadKey Key => new(Session.Id, Thread.Id);
        internal Task<CallDisposition> Admit(string call, CancellationToken token, AgentRunConfig? config = null,
            ResolvedFunctionInvocation? invocation = null) =>
            Middleware.AuthorizeCallAsync(Context.AsBeforeFunction(Function, call, new Dictionary<string, object?>(), config ?? new(), invocationMode: invocation),
                Middleware.ResolveFunction(Function, invocation, config ?? new(), agentConfig: null), call, new Dictionary<string, object?>(), invocation, config ?? new(), token).AsTask();
        internal AgentContext NewContext() => new("coding",
            AgentLoopState.Initial([], Guid.NewGuid().ToString(), "coding"), Events, Session, Thread,
            CancellationToken.None, Publisher);
        internal async Task<List<AgentEvent>> Journal()
        {
            var head = (await Store.GetThreadEventHeadAsync(Key))!;
            var values = new List<AgentEvent>();
            await foreach (var batch in Store.ReadThreadEventsAsync(Key,
                new ThreadEventReadRequest(ThreadJournalCursor.Start, head.ThreadSequenceNumber))) values.AddRange(batch.Events);
            return values;
        }
        internal static async Task<Fixture> Create(bool stableId = true, PermissionPolicyResult? policyResult = null,
            AuthorizationMode mode = AuthorizationMode.Enforce, string? semanticVersion = "1")
        {
            Assert.True(AgentEventCompositionHost.TryComposeRegisteredModules(out var composition));
            var store = new CountingStore(new InMemorySessionStore(composition.Codec));
            var session = new HPD.Agent.Session(Guid.NewGuid().ToString()) { Store = store };
            var thread = session.CreateThread("main");
            await store.SaveSessionAsync(session);
            await store.SaveInitialThreadAsync(session.Id, thread);
            var events = new EventCoordinator();
            var publisher = new AgentEventPublisher(store, events);
            var function = HPDAIFunctionFactory.Create((_, _, _) => Task.FromResult<object?>("ok"), new()
            {
                Name = "write", FunctionPermission = AIFunctionPermissionDeclaration.Required("write") with
                { PolicyDescriptorId = policyResult is null ? null : "test.policy.v1" },
                SchemaProvider = () => JsonDocument.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}").RootElement.Clone()
            });
            var context = new AgentContext("coding",
                AgentLoopState.Initial([], "run", "coding"), events, session, thread, CancellationToken.None, publisher, services: new EmptyServices());
            return new() { Store = store, Session = session, Thread = thread, Events = events, Publisher = publisher,
                Function = function, Context = context, Middleware = new(agentId: stableId ? "coding" : null, agentName: "coding",
                    descriptorCatalog: new PermissionDescriptorCatalog(policyResult is null ? [] :
                    [new AIFunctionPermissionDescriptor { DescriptorId = "test.policy.v1", SemanticVersion = semanticVersion, PolicyFactory = _ => new ConstantPolicy(policyResult) }]),
                    authorizationMode: mode) };
        }
        public ValueTask DisposeAsync() { Events.Dispose(); return ValueTask.CompletedTask; }
    }
}
