using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// The <c>execute_tool_graph</c> function (048 section 3): an ordinary tool of an agent whose definition sets
/// <see cref="AgentConfig.ToolGraph"/>. Its body checks the plan (<see cref="ToolGraphPlanValidator"/>), compiles and runs it
/// through the invocation handle of its own call (<see cref="ToolGraphRun"/>), so every step is an ordinary child call under the
/// same hooks and permissions, and returns the run result. The model may run it in the background (invocation mode
/// <c>ModelChoice</c>, unless <see cref="ToolGraphConfig.AllowBackground"/> is off): the handle is then the operation's own, which ends with the operation.
/// </summary>
internal static class ToolGraphTool
{
    /// <summary>The model-facing name.</summary>
    public const string Name = "execute_tool_graph";

    /// <summary>The tools no plan may call: this one, and the channel of a subagent to its parent.</summary>
    private static readonly string[] AlwaysExcluded = [Name, "Parent"];

    /// <summary>
    /// Creates the function for an agent. The input schema and the description follow <paramref name="config"/> and the host
    /// functions; the same functions and operator set are what the plan check and the run use, so what the model is shown, what
    /// is checked and what runs cannot differ.
    /// </summary>
    /// <param name="config">The agent's ToolGraph settings; a run's <see cref="AgentRunConfig.ToolGraph"/> overrides its limits.</param>
    /// <param name="hostFunctions">The expression functions the runtime registered (<see cref="AgentRuntimeBuilder.WithToolGraphFunction"/>).</param>
    public static AIFunction Create(ToolGraphConfig config, IReadOnlyList<IGraphFunction> hostFunctions)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(hostFunctions);
        var operators = new ToolGraphOperatorSet(config.IncludeMathOperators);
        var registry = RegistryOf(hostFunctions);
        var schema = ToolGraphSchema.Compose(
            ToolGraphPlan.AIContract.JsonSchema, hostFunctions, includeDescriptions: false, operators,
            config.FullSchema ? ToolGraphSchemaMode.Full : ToolGraphSchemaMode.Minimal);

        return HPDAIFunctionFactory.Create(
            (arguments, context, cancellationToken) => RunAsync(config, operators, registry, arguments, context, cancellationToken),
            new HPDAIFunctionFactoryOptions
            {
                Name = Name,
                Description = ToolGraphInstructions.Render(operators, hostFunctions, config.AllowBackground, config.MaxSteps),
                // The plan check owns the input contract: a malformed plan is an invalid_plan error with a correction, not a binder error.
                InputContractKind = FunctionInputContractKind.ExternalOwned,
                SchemaProvider = () => schema,
                // The steps carry the permissions (each is an ordinary call); the outer call asks for none of its own.
                FunctionPermission = new AIFunctionPermissionDeclaration
                {
                    RequiresPermission = false,
                    Authority = "function/" + Name,
                    Source = PermissionDeclarationSource.FrameworkDefault
                },
                // A whole plan is never replayed and is not read-only; its steps carry their own policies (048 9.10).
                Replay = ReplayPolicy.Never,
                ReadOnly = false,
                // By default the model chooses per call ({arguments, invocation}). A background plan runs as an operation whose own
                // invocation handle (BodyInvocationScope.ForOperation) submits the steps; the body does not tell the two apart.
                // With AllowBackground off the input is the plan itself (the envelope exists only for the model's choice).
                InvocationModePolicy = config.AllowBackground
                    ? AgentInvocationModePolicy.ModelChoice
                    : AgentInvocationModePolicy.SynchronousOnly,
                AdditionalProperties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    // The plan's own deadline replaces the per-call timeout; its steps keep theirs.
                    [FunctionTimeoutMiddleware.ExemptKey] = true
                }
            });
    }

    /// <summary>The expression registry of the runtime's host functions: the one the plan check, the schema and the run share.</summary>
    internal static ExpressionRegistry RegistryOf(IReadOnlyList<IGraphFunction> hostFunctions) =>
        hostFunctions.Count == 0 ? ExpressionRegistry.BuiltIn : ExpressionRegistry.Create(hostFunctions);

    private static async Task<object?> RunAsync(
        ToolGraphConfig agentConfig,
        ToolGraphOperatorSet operators,
        ExpressionRegistry registry,
        AIFunctionArguments arguments,
        FunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var scope = context.BodyInvocations
            ?? throw new InvalidOperationException("execute_tool_graph runs only as a call of an agent turn.");
        var config = context.RunConfig?.ToolGraph is { } overrides ? overrides.Apply(agentConfig, "RunConfig.ToolGraph") : agentConfig;
        var plan = arguments.GetJson();
        var catalog = new BodyToolGraphCatalog(scope);
        var excluded = config.ExcludedTools is { IsDefaultOrEmpty: false } extra
            ? new HashSet<string>(AlwaysExcluded.Concat(extra), StringComparer.Ordinal)
            : new HashSet<string>(AlwaysExcluded, StringComparer.Ordinal);

        var validation = await ToolGraphPlanValidator.ValidateAsync(
            plan, catalog, new BodyToolGraphActivation(scope), config, excluded, cancellationToken, registry, operators).ConfigureAwait(false);
        if (!validation.IsValid)
            return ErrorsToJson(validation.Errors);

        var result = await ToolGraphRun.RunAsync(
            plan, catalog, scope,
            new ToolGraphRunOptions
            {
                Compile = new ToolGraphCompileOptions { Config = config, Registry = registry },
                PlanId = context.CallId,
                IsTerminated = () => scope.IsTerminated,
                ApprovalWaiting = ApprovalWaitingOf(scope.OperationId, context.OperationRegistry),
                // A plan that runs as a background operation is durable: a restart carries it on from its journals (048 9.10).
                Durable = await DurabilityOfAsync(scope, context, plan, config, cancellationToken).ConfigureAwait(false)
            },
            cancellationToken).ConfigureAwait(false);
        return result.ToJson();
    }

    // The journals and the record of a plan that runs as an operation of a thread: nothing for a plan of a turn's call (it ends with the turn).
    private static async Task<ToolGraphDurability?> DurabilityOfAsync(
        BodyInvocationScope scope, FunctionExecutionContext context, JsonElement plan, ToolGraphConfig config, CancellationToken cancellationToken)
    {
        if (scope.OperationId is not { } operationId || scope.SessionStore is not { } sessions || context.SessionId is not { } sessionId || context.ThreadId is not { } threadId)
            return null;
        var identity = context.InvocationIdentity;
        var store = ToolGraphJournals.For(sessions);
        var owner = $"{sessionId}/{threadId}";
        var ledger = await ToolGraphPlanLedger.CreateAsync(store, new ToolGraphPlanRecord
        {
            OperationId = operationId,
            PlanId = context.CallId,
            Plan = plan.GetRawText(),
            Policy = ToolGraphPlanRecord.WritePolicy(config),
            StartedAt = DateTimeOffset.UtcNow,
            FunctionName = Name,
            AgentId = context.AgentId,
            SessionId = sessionId,
            ThreadId = threadId,
            ThreadExecutionId = context.ThreadExecutionId,
            TraceId = context.TraceId,
            InvocationId = identity.InvocationId,
            IdentityExecutionId = identity.ExecutionId,
            ProviderCallId = identity.ProviderCallId,
            GroupId = identity.GroupId,
            GroupOrder = identity.GroupOrder
        }, owner, cancellationToken).ConfigureAwait(false);
        return new ToolGraphDurability { Store = store, Ledger = ledger, OwnerKey = owner };
    }

    /// <summary>
    /// For a plan that runs as a background operation: shows the operation as waiting for input while a call of the plan waits for an
    /// approval (the transition a parent question makes), and as running again after. Null for a plan of a turn's call.
    /// </summary>
    internal static Func<bool, ValueTask>? ApprovalWaitingOf(string? operationId, AgentOperationRegistry? operations) =>
        operationId is not null && operations is not null
            ? async waiting => await operations.TransitionAsync(operationId,
                new AgentOperationTransition { ProviderStatus = waiting ? AgentOperationProviderStatus.InputRequired : AgentOperationProviderStatus.Running },
                CancellationToken.None).ConfigureAwait(false)
            : null;

    /// <summary>
    /// <c>{errors: [{code, path, message, hint?, corrected?, affectedSteps?, activations?}]}</c>: what a rejected plan returns.
    /// Nothing ran.
    /// </summary>
    internal static JsonElement ErrorsToJson(IReadOnlyList<ToolGraphPlanError> errors)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("errors");
            foreach (var error in errors)
            {
                writer.WriteStartObject();
                writer.WriteString("code", error.Code);
                writer.WriteString("path", error.Path);
                writer.WriteString("message", error.Message);
                if (error.Hint is not null)
                    writer.WriteString("hint", error.Hint);
                if (error.Corrected is { } corrected)
                {
                    writer.WritePropertyName("corrected");
                    corrected.WriteTo(writer);
                }
                if (error.AffectedSteps is { Count: > 0 } affected)
                {
                    writer.WriteStartArray("affectedSteps");
                    foreach (var path in affected)
                        writer.WriteStringValue(path);
                    writer.WriteEndArray();
                }
                if (error.Activations is { Count: > 0 } activations)
                {
                    writer.WriteStartArray("activations");
                    foreach (var activation in activations)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("capability", activation.Capability);
                        writer.WriteString("status", activation.Status switch
                        {
                            ActivationStatus.Activated => "activated",
                            ActivationStatus.AlreadyActive => "already_active",
                            _ => "failed"
                        });
                        if (activation.ReasonCode is not null)
                            writer.WriteString("reason", activation.ReasonCode);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
}
