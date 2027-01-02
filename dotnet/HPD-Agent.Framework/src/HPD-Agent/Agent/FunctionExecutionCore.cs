using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.ClientTools;
using Microsoft.Extensions.AI;
using System.Text.Json;

namespace HPD.Agent;

internal sealed record FunctionExecutionOutcome(
    string CallId,
    string? FunctionName,
    AIFunction? Function,
    object? Result,
    ToolResultPayload ResultPayload,
    Exception? Exception,
    FunctionInvocationOutcome Outcome,
    FunctionBodySettlement Settlement,
    bool ShouldTerminate,
    string? ToolHarnessName,
    ToolCallType? CallType,
    ToolResultMetadata ResultMetadata,
    ToolInvocationInfo? Invocation = null,
    InvocationIdentity? Identity = null);

internal sealed record FunctionExecutionPreparation(
    FunctionCallContent FunctionCall,
    ToolInvocationInfo? Invocation,
    AIFunction? Function,
    IReadOnlyDictionary<string, object?> Arguments,
    ResolvedFunctionInvocation? ResolvedInvocation,
    FunctionAuthorityStamp? AuthorityStamp,
    BeforeFunctionContext? BeforeFunctionContext,
    FunctionExecutionOutcome? ImmediateOutcome,
    string? ToolHarnessName,
    ToolCallType? CallType);

internal sealed record FunctionAuthorityStamp(
    AIFunction Function,
    string ContractFingerprint,
    string Action,
    JsonElement CanonicalAction,
    AgentInvocationMode Mode,
    AgentInvocationModePolicy Policy,
    AgentInvocationModeHandling Handling);

internal sealed record FunctionBodyExecutionResult(
    FunctionExecutionPreparation Preparation,
    object? Result,
    ToolResultMetadata ResultMetadata,
    Exception? Exception,
    FunctionInvocationOutcome Outcome,
    FunctionBodySettlement Settlement,
    CommittedToolBodyOperation? CommittedToolBodyOperation = null);

/// <summary>Per-call phases of function execution. <see cref="InvocationCoordinator"/> orchestrates them for a group.</summary>
internal sealed class FunctionExecutionCore
{
    private readonly AgentMiddlewarePipeline _middlewarePipeline;
    private readonly ErrorHandlingConfig? _errorHandlingConfig;
    private readonly IList<AITool>? _serverConfiguredTools;
    private readonly AgenticLoopConfig? _agenticLoopConfig;

    public FunctionExecutionCore(
        AgentMiddlewarePipeline middlewarePipeline,
        ErrorHandlingConfig? errorHandlingConfig = null,
        IList<AITool>? serverConfiguredTools = null,
        AgenticLoopConfig? agenticLoopConfig = null)
    {
        _middlewarePipeline = middlewarePipeline ?? throw new ArgumentNullException(nameof(middlewarePipeline));
        _errorHandlingConfig = errorHandlingConfig;
        _serverConfiguredTools = serverConfiguredTools;
        _agenticLoopConfig = agenticLoopConfig;
    }

    public Dictionary<string, AIFunction>? BuildMergedMap(IList<AITool>? requestTools) =>
        BuildMergedMap(_serverConfiguredTools, requestTools);

    internal static Dictionary<string, AIFunction>? BuildMergedMap(
        IList<AITool>? serverTools,
        IList<AITool>? requestTools)
    {
        if (serverTools is not { Count: > 0 } &&
            requestTools is not { Count: > 0 })
        {
            return null;
        }

        var map = new Dictionary<string, AIFunction>(StringComparer.Ordinal);

        if (serverTools is { Count: > 0 })
        {
            for (int i = 0; i < serverTools.Count; i++)
            {
                if (serverTools[i] is AIFunction af)
                {
                    Add(af);
                }
            }
        }

        if (requestTools is { Count: > 0 })
        {
            for (int i = 0; i < requestTools.Count; i++)
            {
                if (requestTools[i] is AIFunction af)
                {
                    Add(af);
                }
            }
        }

        return map.Count > 0 ? map : null;

        void Add(AIFunction function)
        {
            if (function is DelegatingAIFunction or ApprovalRequiredAIFunction)
                throw new InvalidOperationException("UnsupportedFunctionWrapper: register the underlying function.");
            if (function is not HPDAIFunctionFactory.HPDAIFunction)
                throw new InvalidOperationException("UnsupportedFunctionPermissionStatus: import with explicit host permission status.");
            if (map.TryGetValue(function.Name, out var existing) && !ReferenceEquals(existing, function))
                throw new InvalidOperationException("Function names must uniquely identify registered capabilities.");
            map[function.Name] = function;
        }
    }

    /// <summary>Finds the single registered middleware of a type in this core's pipeline.</summary>
    internal T? FindMiddleware<T>() where T : class =>
        _middlewarePipeline.Middlewares.OfType<T>().SingleOrDefault();

    public static AIFunction? FindFunction(
        string name,
        Dictionary<string, AIFunction>? map)
    {
        return map?.TryGetValue(name, out var func) == true ? func : null;
    }

    public bool IsOutputToolByName(string? functionName, IList<AITool>? tools)
    {
        if (string.IsNullOrEmpty(functionName))
            return false;

        var functionMap = BuildMergedMap(tools);
        var function = FindFunction(functionName, functionMap);
        return IsOutputTool(function);
    }

    public static bool IsOutputTool(AIFunction? function)
    {
        return function?.AdditionalProperties?.TryGetValue("Kind", out var kind) == true
               && kind?.ToString() == "Output";
    }

    public string? LookupToolHarnessName(string? functionName, IList<AITool>? tools)
    {
        if (string.IsNullOrEmpty(functionName))
            return null;

        var functionMap = BuildMergedMap(tools);
        var function = FindFunction(functionName, functionMap);
        return LookupToolHarnessName(function);
    }

    public static string? LookupToolHarnessName(AIFunction? function)
    {
        if (function == null)
            return null;

        if (function.AdditionalProperties?.TryGetValue("ParentToolHarness", out var parentToolHarness) == true
            && parentToolHarness is string pt)
        {
            return pt;
        }

        if (function.AdditionalProperties?.TryGetValue("ToolHarnessName", out var toolharnessName) == true
            && toolharnessName is string tn)
        {
            return tn;
        }

        return null;
    }

    public ToolCallType? LookupToolCallType(string? functionName, IList<AITool>? tools)
    {
        if (string.IsNullOrEmpty(functionName))
            return null;

        var functionMap = BuildMergedMap(tools);
        var function = FindFunction(functionName, functionMap);
        return LookupToolCallType(function);
    }

    public static ToolCallType? LookupToolCallType(AIFunction? function)
    {
        if (function?.AdditionalProperties?.TryGetValue(
                HPDCapabilityMetadata.AdditionalPropertiesKey,
                out var typedValue) == true &&
            typedValue is HPDCapabilityMetadata metadata)
        {
            return metadata.Kind switch
            {
                HPDCapabilityKind.SkillActivation => ToolCallType.Skill,
                HPDCapabilityKind.SubAgent => ToolCallType.SubAgent,
                HPDCapabilityKind.Workflow => ToolCallType.Workflow,
                HPDCapabilityKind.Mcp => ToolCallType.McpServer,
                HPDCapabilityKind.OpenApi => ToolCallType.OpenApi,
                HPDCapabilityKind.Function or
                HPDCapabilityKind.SkillResource or
                HPDCapabilityKind.SkillScript or
                HPDCapabilityKind.FunctionActivation or
                HPDCapabilityKind.ToolHarnessActivation => ToolCallType.Function,
                _ => null
            };
        }

        if (function?.AdditionalProperties?.TryGetValue("CapabilityType", out var capType) != true
            || capType is not string capTypeStr)
            return null;

        return capTypeStr switch
        {
            "Function"   => ToolCallType.Function,
            "Skill"      => ToolCallType.Skill,
            "SubAgent"   => ToolCallType.SubAgent,
            "Workflow" => ToolCallType.Workflow,
            "MCPServer"  => ToolCallType.McpServer,
            "OpenApi"    => ToolCallType.OpenApi,
            _            => null,
        };
    }

    /// <summary>Resolves the target against the options' tools, freezes the canonical input and builds the admission context. Never admits.</summary>
    internal FunctionExecutionPreparation PrepareFunction(
        FunctionCallContent functionCall,
        ChatOptions? options,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        ToolInvocationInfo? invocation,
        CancellationToken cancellationToken) =>
        PrepareFunction(functionCall, options, runConfig, agentContext, invocation,
            derivedPlanInput: false, planStep: false, cancellationToken);

    /// <summary>
    /// Resolves the target against the options' tools, freezes the canonical input and builds the admission context.
    /// Never admits. With <paramref name="planStep"/> the call is a step of a plan: it always runs synchronously, whatever its tool's mode policy or the call asks for.
    /// With <paramref name="derivedPlanInput"/> the bound arguments are detached and deep-frozen. They are tagged
    /// <see cref="FunctionArgumentIngressProvenance.Canonicalized"/>, the same as any other reconstructed arguments, so
    /// a nested call is an ordinary call everywhere (permission scopes included); only its parent link differs.
    /// </summary>
    internal FunctionExecutionPreparation PrepareFunction(
        FunctionCallContent functionCall,
        ChatOptions? options,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        ToolInvocationInfo? invocation,
        bool derivedPlanInput,
        bool planStep,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(functionCall.Name))
        {
            var outcome = new FunctionExecutionOutcome(
                functionCall.CallId,
                functionCall.Name,
                Function: null,
                Result: null,
                ResultPayload: ToolResultPayload.FromResult(null),
                Exception: null,
                Outcome: FunctionInvocationOutcome.UnknownTarget("missing_function_name"),
                Settlement: FunctionBodySettlement.NotStarted,
                ShouldTerminate: false,
                ToolHarnessName: null,
                CallType: null,
                ResultMetadata: new ToolResultMetadata(),
                Invocation: invocation);

            return new FunctionExecutionPreparation(
                functionCall,
                invocation,
                Function: null,
                Arguments: new Dictionary<string, object?>(),
                ResolvedInvocation: null,
                AuthorityStamp: null,
                BeforeFunctionContext: null,
                ImmediateOutcome: outcome,
                ToolHarnessName: null,
                CallType: null);
        }

        var functionMap = BuildMergedMap(options?.Tools);
        var function = FindFunction(functionCall.Name, functionMap);
        var toolharnessName = LookupToolHarnessName(function);
        var callType = LookupToolCallType(function);
        if (derivedPlanInput)
            functionCall = FreezeDerivedPlanInput(functionCall);

        if (IsOutputTool(function))
        {
            var outcome = new FunctionExecutionOutcome(
                functionCall.CallId,
                functionCall.Name,
                function,
                Result: null,
                ResultPayload: ToolResultPayload.FromResult(null),
                Exception: null,
                Outcome: FunctionInvocationOutcome.OutputToolTerminated(),
                Settlement: FunctionBodySettlement.NotStarted,
                ShouldTerminate: false,
                ToolHarnessName: toolharnessName,
                CallType: callType,
                ResultMetadata: new ToolResultMetadata(),
                Invocation: invocation);

            return new FunctionExecutionPreparation(
                functionCall,
                invocation,
                function,
                Arguments: new Dictionary<string, object?>(),
                ResolvedInvocation: null,
                AuthorityStamp: null,
                BeforeFunctionContext: null,
                ImmediateOutcome: outcome,
                ToolHarnessName: toolharnessName,
                CallType: callType);
        }

        if (function == null && _agenticLoopConfig?.TerminateOnUnknownCalls == true)
        {
            agentContext.UpdateState(s => s with { IsTerminated = true });

            var outcome = new FunctionExecutionOutcome(
                functionCall.CallId,
                functionCall.Name,
                Function: null,
                Result: null,
                ResultPayload: ToolResultPayload.FromResult(null),
                Exception: null,
                Outcome: FunctionInvocationOutcome.UnknownTarget("unknown_function_terminated"),
                Settlement: FunctionBodySettlement.NotStarted,
                ShouldTerminate: true,
                ToolHarnessName: null,
                CallType: null,
                ResultMetadata: new ToolResultMetadata(),
                Invocation: invocation);

            return new FunctionExecutionPreparation(
                functionCall,
                invocation,
                Function: null,
                Arguments: new Dictionary<string, object?>(),
                ResolvedInvocation: null,
                AuthorityStamp: null,
                BeforeFunctionContext: null,
                ImmediateOutcome: outcome,
                ToolHarnessName: null,
                CallType: null);
        }

        IReadOnlyDictionary<string, object?> arguments = (IReadOnlyDictionary<string, object?>?)(functionCall.Arguments ?? new Dictionary<string, object?>())
            ?? new Dictionary<string, object?>();
        ResolvedFunctionInvocation? resolvedInvocation = null;
        FunctionAuthorityStamp? authorityStamp = null;
        if (function is HPDAIFunctionFactory.HPDAIFunction hpdFunction)
        {
            var ingressProvenance = FunctionArgumentIngressProvenance.Original;
            AIFunctionArguments source;
            if (ContainerMiddleware.OpensWithoutItsArguments(agentContext.State, functionCall.CallId))
            {
                source = CreateInvocationArguments(new Dictionary<string, object?>());
                ingressProvenance = FunctionArgumentIngressProvenance.Canonicalized;
            }
            else if (functionCall.Arguments is AIFunctionArguments supplied &&
                supplied.GetJson().ValueKind != JsonValueKind.Undefined)
            {
                source = supplied;
                ingressProvenance = supplied.GetIngressProvenance();
            }
            else
            {
                if (hpdFunction.HPDOptions.OperationContract is not null)
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        new ValidationError
                        {
                            ErrorCode = "raw_json_required",
                            ErrorMessage = "Action-contracted functions require authoritative raw JSON arguments."
                        });
                source = CreateInvocationArguments(arguments);
                ingressProvenance = FunctionArgumentIngressProvenance.Canonicalized;
            }
            AgentInvocationMode? envelopeMode = null;
            if (hpdFunction.UsesInvocationEnvelope)
            {
                try
                {
                    source = FunctionInvocationEnvelope.Unwrap(source, out envelopeMode);
                }
                catch (InvalidOperationException exception)
                {
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        new ValidationError { ErrorCode = "invalid_invocation_envelope", ErrorMessage = exception.Message });
                }
            }
            if (hpdFunction.HPDOptions.InputContractKind == FunctionInputContractKind.ExternalOwned)
            {
                var structural = ExternalFunctionInput.Prepare(source.GetJson());
                if (structural.Errors.Count != 0)
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        structural.Errors[0]);
                var frozen = new AIFunctionArguments(structural.EffectiveJson.EnumerateObject()
                    .ToDictionary(property => property.Name, property => (object?)property.Value.Clone(), StringComparer.Ordinal));
                frozen.SetJson(structural.EffectiveJson);
                frozen.SetJsonSerializerOptions(source.GetJsonSerializerOptions());
                frozen.SetIngressProvenance(ingressProvenance);
                source = frozen;
            }
            if (hpdFunction.CanonicalInputContract is { } canonicalContract)
            {
                var validation = canonicalContract.Bind(source.GetJson());
                if (validation.Errors.Count != 0)
                {
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        hpdFunction.WithExpected(validation.Errors[0], source.GetJson()));
                }
                var canonical = new AIFunctionArguments(validation.EffectiveJson.EnumerateObject()
                    .ToDictionary(property => property.Name, property => (object?)property.Value.Clone(), StringComparer.Ordinal));
                canonical.SetIngressProvenance(source.GetIngressProvenance());
                canonical.SetJsonSerializerOptions(source.GetJsonSerializerOptions());
                canonical.SetJson(validation.EffectiveJson);
                source = canonical;
            }
            if (hpdFunction.HPDOptions.OperationContract is { } operationContract)
            {
                AIFunctionArguments sanitized;
                try
                {
                    resolvedInvocation = AgentInvocationModes.ResolveAction(
                        source, operationContract, out sanitized, ingressProvenance, envelopeMode) with
                    {
                        InputContractKind = hpdFunction.HPDOptions.InputContractKind,
                        InputValidation = hpdFunction.CanonicalInputContract is not null
                            ? PermissionInputValidation.HpdCanonical : PermissionInputValidation.None
                    };
                    // A step of a plan is never a background operation of its own, whatever its tool's policy or the step asks for.
                    if (planStep)
                        resolvedInvocation = resolvedInvocation with { Mode = AgentInvocationMode.Synchronous };
                }
                catch (InvalidOperationException exception)
                {
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        new ValidationError
                        {
                            ErrorCode = "invalid_function_action",
                            ErrorMessage = exception.Message
                        });
                }
                arguments = new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(sanitized
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
                authorityStamp = new FunctionAuthorityStamp(
                    function,
                    hpdFunction.ContractDescriptor?.CanonicalSchemaFingerprint
                        ?? throw new InvalidOperationException("Action functions require a canonical contract fingerprint."),
                    resolvedInvocation.Action!, resolvedInvocation.ValidatedAction!.CanonicalJson.Clone(),
                    resolvedInvocation.Mode, resolvedInvocation.Policy, resolvedInvocation.Handling);
            }
            else
            {
                AIFunctionArguments sanitized;
                AgentInvocationMode? requested;
                AgentInvocationMode mode;
                sanitized = source;
                requested = envelopeMode;
                ClientToolResolvedOperation? clientOperation = null;
                var effectivePolicy = hpdFunction.HPDOptions.InvocationModePolicy;
                try
                {
                    if (hpdFunction.AdditionalProperties?.TryGetValue("ClientToolDefinition", out var metadata) == true &&
                        metadata is ClientToolDefinition clientTool)
                    {
                        clientOperation = clientTool.ResolveOperation(sanitized);
                        effectivePolicy = (clientOperation?.Policy ?? ClientToolPolicy.Resolve(clientTool.DefaultPolicy)).InvocationModePolicy!.Value;
                        if (requested is not null && effectivePolicy != AgentInvocationModePolicy.ModelChoice)
                            throw new ArgumentException("This client tool action does not allow model-selected invocation mode.");
                    }
                    // A step of a plan is never a background operation of its own, whatever its tool's policy or the step asks for:
                    // only the call of the plan as a whole is.
                    mode = planStep
                        ? AgentInvocationMode.Synchronous
                        : AgentInvocationModes.Resolve(effectivePolicy, requested);
                }
                catch (ArgumentException exception)
                {
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        new ValidationError { ErrorCode = "invalid_client_tool_action", ErrorMessage = exception.Message });
                }
                catch (InvalidOperationException exception)
                {
                    return CreatePreparationRejection(functionCall, invocation, function, toolharnessName, callType,
                        new ValidationError { ErrorCode = "invalid_invocation_mode", ErrorMessage = exception.Message });
                }
                resolvedInvocation = new ResolvedFunctionInvocation
                {
                    Action = clientOperation?.Action,
                    RequestedMode = requested,
                    Mode = mode,
                    Policy = effectivePolicy,
                    Handling = hpdFunction.HPDOptions.InvocationModeHandling,
                    InputContractKind = hpdFunction.HPDOptions.InputContractKind,
                    InputValidation = hpdFunction.HPDOptions.InputContractKind == FunctionInputContractKind.ExternalOwned
                        ? PermissionInputValidation.StructuralOnly
                        : hpdFunction.CanonicalInputContract is not null
                            ? PermissionInputValidation.HpdCanonical : PermissionInputValidation.None,
                    IngressProvenance = ingressProvenance
                };
                var domainArguments = sanitized.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                arguments = new System.Collections.ObjectModel.ReadOnlyDictionary<string, object?>(domainArguments);
            }
        }

        agentContext.RuntimeCapabilities.TryGet<IClientToolOperationRegistry>(
            out var clientToolOperations);
        var beforeFunctionContext = agentContext.AsBeforeFunction(
            function: function!,
            callId: functionCall.CallId,
            arguments: arguments,
            runConfig: runConfig,
            invocationMode: resolvedInvocation,
            toolharnessName: toolharnessName,
            skillName: null,
            invocation: invocation,
            clientToolOperations: clientToolOperations);

        var permissionMiddleware = _middlewarePipeline.Middlewares.OfType<PermissionMiddleware>().SingleOrDefault();
        var resolvedFunction = function is null ||
            PermissionBindingResolver.IsPermissionExemptContainer(function)
            ? null
            : permissionMiddleware?.ResolveFunction(function, resolvedInvocation, runConfig, agentContext.AgentConfig);
        if (resolvedFunction?.Permission is not null && permissionMiddleware is null)
            throw new InvalidOperationException("PermissionMiddlewareMissing: governed call has no framework gate.");
        if (resolvedFunction is not null)
            beforeFunctionContext.ResolvedFunction = resolvedFunction;
        beforeFunctionContext.Decider = permissionMiddleware?.Decider;

        return new FunctionExecutionPreparation(
            functionCall,
            invocation,
            function,
            arguments,
            resolvedInvocation,
            authorityStamp,
            beforeFunctionContext,
            ImmediateOutcome: null,
            ToolHarnessName: toolharnessName,
            CallType: callType);
    }

    internal async Task<FunctionExecutionPreparation> AdmitPreparedFunctionAsync(
        FunctionExecutionPreparation preparation,
        CancellationToken cancellationToken)
    {
        if (preparation.ImmediateOutcome is not null)
            return preparation;
        var beforeFunctionContext = preparation.BeforeFunctionContext
            ?? throw new InvalidOperationException("Authority preparation is missing BeforeFunction context.");

        await _middlewarePipeline.ExecuteBeforeFunctionAsync(
            beforeFunctionContext, cancellationToken).ConfigureAwait(false);

        if (beforeFunctionContext.BlockOutcome is { } blockOutcome)
        {
            var outcome = new FunctionExecutionOutcome(
                preparation.FunctionCall.CallId,
                preparation.FunctionCall.Name,
                preparation.Function,
                Result: beforeFunctionContext.BlockResult,
                ResultPayload: ToolResultPayload.FromResult(beforeFunctionContext.BlockResult),
                Exception: null,
                Outcome: blockOutcome,
                Settlement: beforeFunctionContext.BlockSettlement,
                ShouldTerminate: beforeFunctionContext.State.IsTerminated,
                ToolHarnessName: preparation.ToolHarnessName,
                CallType: preparation.CallType,
                ResultMetadata: new ToolResultMetadata(),
                Invocation: preparation.Invocation);

            return preparation with { ImmediateOutcome = outcome };
        }

        return preparation;
    }

    private static FunctionExecutionPreparation CreatePreparationRejection(
        FunctionCallContent functionCall,
        ToolInvocationInfo? invocation,
        AIFunction function,
        string? toolharnessName,
        ToolCallType? callType,
        ValidationError error)
    {
        var response = new ValidationErrorResponse();
        response.Errors.Add(error);
        var result = JsonSerializer.SerializeToElement(response, HPDJsonContext.Default.ValidationErrorResponse);
        var outcome = new FunctionExecutionOutcome(
            functionCall.CallId, functionCall.Name, function, result, ToolResultPayload.FromResult(result),
            Exception: null, FunctionInvocationOutcome.InvalidInput(error.ErrorCode), FunctionBodySettlement.NotStarted,
            ShouldTerminate: false, toolharnessName, callType, new ToolResultMetadata(), invocation);
        return new FunctionExecutionPreparation(
            functionCall, invocation, function, new Dictionary<string, object?>(), null, null, null,
            outcome, toolharnessName, callType);
    }

    internal async Task<FunctionBodyExecutionResult> ExecuteFunctionBodyAsync(
        FunctionExecutionPreparation preparation,
        AgentContext agentContext,
        CancellationToken cancellationToken,
        IToolInvocationScope? invocations = null)
    {
        PermissionStateCheckpoint.EnsureSaved(agentContext);
        if (preparation.ImmediateOutcome is { } immediateOutcome)
        {
            return new FunctionBodyExecutionResult(
                preparation,
                immediateOutcome.Result,
                immediateOutcome.ResultMetadata,
                immediateOutcome.Exception,
                immediateOutcome.Outcome,
                immediateOutcome.Settlement);
        }

        var functionCall = preparation.FunctionCall;
        var beforeFunctionContext = preparation.BeforeFunctionContext
            ?? throw new InvalidOperationException("Function preparation is missing BeforeFunction context.");
        FunctionOperationCommitGate? operationCommitGate = null;

        try
        {
            if (preparation.Function is null)
            {
                var notFoundResult = beforeFunctionContext.UnknownTargetResult
                    ?? $"Function '{functionCall.Name ?? "Unknown"}' not found.";
                return new FunctionBodyExecutionResult(
                    preparation,
                    notFoundResult,
                    new ToolResultMetadata(),
                    Exception: null,
                    FunctionInvocationOutcome.UnknownTarget(beforeFunctionContext.UnknownTargetReasonCode ?? "unknown_function"),
                    FunctionBodySettlement.NotStarted);
            }

            var resultMetadata = new ToolResultMetadata();
            var bodyDisposition = new FunctionBodyDisposition();
            operationCommitGate = preparation.ResolvedInvocation is
                { Mode: AgentInvocationMode.Background, Handling: AgentInvocationModeHandling.ToolBody }
                ? new FunctionOperationCommitGate()
                : null;
            var functionRequest = new Middleware.FunctionRequest
            {
                ExecutionContext = agentContext,
                OperationCommitGate = operationCommitGate,
                BodyDisposition = bodyDisposition,
                Function = preparation.Function,
                CallId = functionCall.CallId,
                Arguments = preparation.Arguments,
                State = agentContext.State,
                RunConfig = beforeFunctionContext.RunConfig,
                SubAgentRunConfigs = beforeFunctionContext.SubAgentRunConfigs,
                Invocation = preparation.Invocation,
                InvocationMode = preparation.ResolvedInvocation,
                PermissionGrant = beforeFunctionContext.PermissionGrant,
                PermissionRequired = beforeFunctionContext.PermissionRequired,
                ResultMetadata = resultMetadata,
                ToolHarnessName = preparation.ToolHarnessName,
                SkillName = null,
                EventCoordinator = agentContext.EventCoordinator,
                EventPublisher = agentContext.PublishAsync,
                StructEvents = agentContext.StructEvents
            };

            var backgroundGate = preparation.ResolvedInvocation?.Mode == AgentInvocationMode.Background
                ? new SemaphoreSlim(1, 1)
                : null;
            object? committedBackgroundResult = null;
            Exception? committedBackgroundException = null;
            JsonElement committedBackgroundRequest = default;
            var backgroundCommitted = false;
            var executionResult = await _middlewarePipeline.ExecuteFunctionCallAsync(
                functionRequest,
                coreHandler: async (req) =>
                {
                    VerifyPreparedAuthority(preparation, req);
                    if (backgroundGate is null)
                        return await InvokePreparedCoreAsync(req).ConfigureAwait(false);
                    await backgroundGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var canonicalRequest = JsonSerializer.SerializeToElement(
                            req.Arguments.ToDictionary(
                                static pair => pair.Key,
                                static pair => pair.Value,
                                StringComparer.Ordinal),
                            HPDJsonContext.Default.DictionaryStringObject);
                        if (backgroundCommitted)
                        {
                            if (!PermissionRecordIdentity.CanonicalEquals(committedBackgroundRequest, canonicalRequest))
                                throw new InvalidOperationException("background_invocation_already_committed");
                            if (committedBackgroundException is not null)
                                throw committedBackgroundException;
                            return committedBackgroundResult;
                        }
                        try
                        {
                            var result = await InvokePreparedCoreAsync(req).ConfigureAwait(false);
                            committedBackgroundRequest = canonicalRequest.Clone();
                            committedBackgroundResult = result;
                            backgroundCommitted = true;
                            return result;
                        }
                        catch (Exception exception) when (operationCommitGate?.CommittedReceipt is not null)
                        {
                            committedBackgroundRequest = canonicalRequest.Clone();
                            committedBackgroundException = exception;
                            backgroundCommitted = true;
                            throw;
                        }
                    }
                    finally { backgroundGate.Release(); }

                    async Task<object?> InvokePreparedCoreAsync(Middleware.FunctionRequest effectiveRequest)
                    {
                        // A call of a plan tells the plan its body is about to run (from here its effect may exist).
                        if (beforeFunctionContext.Group.Current.Identity.Plan is { } plan)
                            await agentContext.ApprovalWaits.BodyStartingAsync(plan.PlanId, effectiveRequest.CallId).ConfigureAwait(false);
                        var functionContext = FunctionExecutionContext.CreateChild(
                            beforeFunctionContext, effectiveRequest, beforeFunctionContext.Group.Current.Identity,
                            invocations);
                        var args = CreateInvocationArguments(
                            effectiveRequest.Arguments,
                            preparation.ResolvedInvocation is null
                                ? functionCall.Arguments as AIFunctionArguments
                                : null);
                        if (preparation.ResolvedInvocation is { } preparedInvocation)
                            args.SetIngressProvenance(preparedInvocation.IngressProvenance);
                        using var limits = RunLimits.Enter(effectiveRequest.RunConfig);
                        return effectiveRequest.Function is HPDAIFunctionFactory.HPDAIFunction hpdFunction
                            ? await hpdFunction.InvokeRawAsync(args, functionContext, effectiveRequest.CancellationToken ?? cancellationToken).ConfigureAwait(false)
                            : await effectiveRequest.Function.InvokeAsync(args, effectiveRequest.CancellationToken ?? cancellationToken).ConfigureAwait(false);
                    }
                },
                cancellationToken).ConfigureAwait(false);

            return new FunctionBodyExecutionResult(
                preparation,
                executionResult,
                resultMetadata,
                Exception: null,
                bodyDisposition.Outcome ?? FunctionInvocationOutcome.Success,
                bodyDisposition.Outcome is null ? FunctionBodySettlement.Settled : bodyDisposition.Settlement,
                CommittedToolBodyOperation: operationCommitGate?.CommittedReceipt is { } committedReceipt
                    ? new CommittedToolBodyOperation
                    {
                        Receipt = committedReceipt,
                        FunctionName = preparation.Function.Name,
                        CallId = functionCall.CallId
                    }
                    : null);
        }
        catch (Exception ex)
        {
            var errorResult = $"Error executing function '{functionCall.Name}': {ex.Message}";
            var (failureOutcome, settlement) = ClassifyBodyException(ex, cancellationToken);
            return new FunctionBodyExecutionResult(
                preparation,
                errorResult,
                new ToolResultMetadata(),
                ex,
                failureOutcome,
                settlement,
                operationCommitGate?.CommittedReceipt is { } committedReceipt
                    ? new CommittedToolBodyOperation
                    {
                        Receipt = committedReceipt,
                        FunctionName = preparation.Function?.Name ?? functionCall.Name ?? "unknown",
                        CallId = functionCall.CallId
                    }
                    : null);
        }
    }

    /// <summary>
    /// Maps an exception that ended a function body to its typed outcome and settlement. A timeout ends the wait,
    /// not the body: the settlement is <see cref="FunctionBodySettlement.Unsettled"/> unless the body task has finished.
    /// </summary>
    internal static (FunctionInvocationOutcome Outcome, FunctionBodySettlement Settlement) ClassifyBodyException(
        Exception exception,
        CancellationToken cancellationToken)
    {
        return exception switch
        {
            Middleware.Function.FunctionTimeoutException timeout =>
                (FunctionInvocationOutcome.TimedOut("function_timeout"), timeout.Settlement),
            OperationCanceledException when cancellationToken.IsCancellationRequested =>
                (FunctionInvocationOutcome.Cancelled("cancellation_requested"), FunctionBodySettlement.Settled),
            _ => (FunctionInvocationOutcome.Failed(), FunctionBodySettlement.Settled)
        };
    }

    internal static void VerifyPreparedAuthority(
        FunctionExecutionPreparation preparation,
        Middleware.FunctionRequest request)
    {
        if (request.PermissionRequired && request.PermissionGrant is null)
            throw new InvalidOperationException("Permission grant is missing for a governed invocation.");
        if (preparation.BeforeFunctionContext?.PermissionGrant is { } grant)
        {
            if (!ReferenceEquals(preparation.Function, request.Function) ||
                request.PermissionGrant != grant ||
                !string.Equals(grant.CallId, preparation.FunctionCall.CallId, StringComparison.Ordinal) ||
                !string.Equals(grant.FunctionName, request.Function.Name, StringComparison.Ordinal))
                throw new InvalidOperationException("permission_authority_drift: wrapping middleware replaced the invocation grant.");
            var actualArguments = JsonSerializer.SerializeToElement(
                request.Arguments.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
                HPDJsonContext.Default.DictionaryStringObject);
            if (!PermissionRecordIdentity.CanonicalEquals(grant.Authority.CanonicalArguments, actualArguments))
                throw new InvalidOperationException("permission_authority_drift: wrapping middleware changed protected arguments.");
            if (request.Function is not HPDAIFunctionFactory.HPDAIFunction grantedFunction ||
                !Equals(ResolvePermissionDeclaration(grantedFunction, grant.Action), grant.Authority.Declaration))
                throw new InvalidOperationException("permission_authority_drift: the effective permission declaration changed after approval.");
            var mode = request.InvocationMode;
            if (!string.Equals(mode?.Action, grant.Action, StringComparison.Ordinal) ||
                !string.Equals(grant.Authority.PolicyDescriptorId, grant.Key.PolicyDescriptorId, StringComparison.Ordinal) ||
                (mode?.Mode ?? AgentInvocationMode.Synchronous) != grant.Authority.Mode ||
                (mode?.Policy ?? AgentInvocationModePolicy.SynchronousOnly) != grant.Authority.InvocationPolicy ||
                (mode?.Handling ?? AgentInvocationModeHandling.Runtime) != grant.Authority.InvocationHandling ||
                !string.Equals(grantedFunction.ContractDescriptor?.CanonicalSchemaFingerprint,
                    grant.Authority.ContractFingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("permission_authority_drift: invocation mode or function contract changed after approval.");
        }
        if (preparation.BeforeFunctionContext is { } permissionContext &&
            request.PermissionRequired != permissionContext.PermissionRequired)
            throw new InvalidOperationException("permission_authority_drift: wrapping middleware changed the effective permission requirement.");

        if (preparation.AuthorityStamp is not { } stamp ||
            preparation.Function is not HPDAIFunctionFactory.HPDAIFunction prepared ||
            prepared.HPDOptions.OperationContract is not { } contract)
            return;
        if (!ReferenceEquals(stamp.Function, request.Function) ||
            !string.Equals(prepared.ContractDescriptor?.CanonicalSchemaFingerprint,
                stamp.ContractFingerprint, StringComparison.Ordinal) ||
            preparation.ResolvedInvocation is not { } invocation ||
            invocation.Action != stamp.Action || invocation.Mode != stamp.Mode ||
            invocation.Policy != stamp.Policy || invocation.Handling != stamp.Handling)
            throw new InvalidOperationException("function_authority_drift: wrapping middleware replaced the authorized function.");
        if (!preparation.Arguments.TryGetValue(contract.ActionArgumentName, out var expected) ||
            !request.Arguments.TryGetValue(contract.ActionArgumentName, out var actual))
            throw new InvalidOperationException("function_authority_drift: wrapping middleware removed the authorized action.");
        var expectedJson = stamp.CanonicalAction;
        var actualJson = ToCanonicalElement(actual);
        if (!PermissionRecordIdentity.CanonicalEquals(expectedJson, actualJson))
            throw new InvalidOperationException("function_authority_drift: wrapping middleware changed the authorized action.");
    }

    private static AIFunctionPermissionDeclaration? ResolvePermissionDeclaration(
        HPDAIFunctionFactory.HPDAIFunction function,
        string? action) =>
        PermissionBindingResolver.ResolveDeclaration(function, action);

    private static JsonElement ToCanonicalElement(object? value) => value switch
    {
        JsonElement element => element.Clone(),
        JsonDocument document => document.RootElement.Clone(),
        null => JsonSerializer.SerializeToElement<object?>(null, HPDJsonContext.Default.Object),
        _ => JsonSerializer.SerializeToElement(
            value,
            HPDJsonContext.Default.Options.GetTypeInfo(value.GetType())
                ?? throw new InvalidOperationException(
                    $"No source-generated JSON metadata is available for '{value.GetType()}'."))
    };

    /// <summary>
    /// Detaches a call's arguments from their source and deep-freezes them: every value becomes an immutable
    /// <see cref="JsonElement"/> clone and the document is tagged
    /// <see cref="FunctionArgumentIngressProvenance.Canonicalized"/>. Nothing the producer still holds can change them.
    /// </summary>
    internal static FunctionCallContent FreezeDerivedPlanInput(FunctionCallContent call)
    {
        JsonElement json;
        if (call.Arguments is AIFunctionArguments supplied && supplied.GetJson().ValueKind != JsonValueKind.Undefined)
        {
            json = supplied.GetJson().Clone();
        }
        else
        {
            json = JsonSerializer.SerializeToElement(
                (call.Arguments ?? new Dictionary<string, object?>())
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                HPDJsonContext.Default.DictionaryStringObject);
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (json.ValueKind == JsonValueKind.Object)
            foreach (var property in json.EnumerateObject())
                values[property.Name] = property.Value.Clone();
        var frozen = new AIFunctionArguments(values);
        frozen.SetJson(json);
        if (call.Arguments is AIFunctionArguments source)
            frozen.SetJsonSerializerOptions(source.GetJsonSerializerOptions());
        frozen.SetIngressProvenance(FunctionArgumentIngressProvenance.Canonicalized);
        return new FunctionCallContent(call.CallId, call.Name, frozen);
    }

    internal static AIFunctionArguments CreateInvocationArguments(
        IReadOnlyDictionary<string, object?> arguments,
        AIFunctionArguments? sourceArguments = null)
    {
        var invocationArguments = new AIFunctionArguments(
            new Dictionary<string, object?>(arguments));
        var sourceJson = sourceArguments?.GetJson() ?? default;
        invocationArguments.SetJson(sourceJson.ValueKind == JsonValueKind.Undefined
            ? JsonSerializer.SerializeToElement(
                arguments.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                HPDJsonContext.Default.DictionaryStringObject)
            : sourceJson.Clone());
        invocationArguments.SetIngressProvenance(
            sourceArguments?.GetIngressProvenance() ?? FunctionArgumentIngressProvenance.Canonicalized);
        return invocationArguments;
    }

    /// <summary>
    /// Normalizes a function call received directly from a model provider into HPD's trusted
    /// canonical invocation representation.
    /// </summary>
    /// <param name="providerCall">The function call emitted by the active model provider.</param>
    /// <returns>
    /// The original call when it already carries authoritative JSON; otherwise, a call whose parsed
    /// arguments carry canonicalized provenance. Duplicate-property evidence cannot be recovered
    /// after an upstream provider adapter has parsed the JSON object.
    /// </returns>
    internal static FunctionCallContent NormalizeProviderFunctionCall(FunctionCallContent providerCall)
    {
        ArgumentNullException.ThrowIfNull(providerCall);
        if (providerCall.Arguments is AIFunctionArguments supplied &&
            supplied.GetJson().ValueKind != JsonValueKind.Undefined)
        {
            return providerCall;
        }

        return new FunctionCallContent(
            providerCall.CallId,
            providerCall.Name,
            CreateInvocationArguments(
                (IReadOnlyDictionary<string, object?>)(providerCall.Arguments ??
                    new Dictionary<string, object?>())));
    }

    internal async Task<FunctionExecutionOutcome> CompleteFunctionAsync(
        FunctionBodyExecutionResult bodyResult,
        InvocationIdentity identity,
        InvocationGroupView group,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        var preparation = bodyResult.Preparation;
        var functionCall = preparation.FunctionCall;

        if (preparation.ImmediateOutcome is { } immediateOutcome)
            return immediateOutcome;

        if (bodyResult.Exception is { } ex)
        {
            await agentContext.PublishAsync(new MiddlewareErrorEvent(
                "FunctionExecution",
                $"Error executing function '{functionCall.Name}': {ex.Message}") { Exception = ex });

            try
            {
                await MiddlewareErrorRouter.ReportAsync(
                        agentContext,
                        _middlewarePipeline,
                        ex,
                        ErrorSource.ToolCall,
                        cancellationToken,
                        runConfig)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Preserve the original function exception if error handlers fail.
            }
        }

        var afterFunctionContext = agentContext.AsAfterFunction(
            function: preparation.Function,
            callId: functionCall.CallId,
            result: bodyResult.Result,
            exception: bodyResult.Exception,
            runConfig: runConfig,
            invocationMode: preparation.ResolvedInvocation,
            toolharnessName: preparation.ToolHarnessName,
            skillName: null,
            invocation: preparation.Invocation,
            resultMetadata: bodyResult.ResultMetadata,
            outcome: bodyResult.Outcome,
            settlement: bodyResult.Settlement);
        afterFunctionContext.SetCommittedToolBodyOperation(bodyResult.CommittedToolBodyOperation);
        afterFunctionContext.SetInvocation(identity, group);

        try
        {
            await _middlewarePipeline.ExecuteAfterFunctionAsync(
                afterFunctionContext, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception afterEx) when (afterEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await agentContext.PublishAsync(new MiddlewareErrorEvent(
                "AfterFunctionMiddleware",
                $"Error in AfterFunction middleware: {afterEx.Message}") { Exception = afterEx });
        }

        if (preparation.ResolvedInvocation is { } resolved)
        {
            var audit = new FunctionInvocationAuditProjection
            {
                FunctionName = functionCall.Name,
                CallId = functionCall.CallId,
                Action = resolved.Action,
                RequestedMode = resolved.RequestedMode,
                ResolvedMode = resolved.Mode,
                Policy = resolved.Policy,
                Handling = resolved.Handling,
                IngressProvenance = resolved.IngressProvenance
            };
            await agentContext.PublishAsync(new FunctionInvocationAuditedEvent
            {
                Invocation = audit
            }).ConfigureAwait(false);
            if (bodyResult.CommittedToolBodyOperation is { } committed &&
                afterFunctionContext.Exception is { } committedFailure)
            {
                await agentContext.PublishAsync(new ToolBodyOperationCommittedFailureEvent
                {
                    Invocation = audit,
                    CommittedOperation = committed,
                    ErrorMessage = BoundDurableMessage(committedFailure.Message)
                }).ConfigureAwait(false);
            }
        }

        // Everything downstream (normalization, offloading, events, payload, model message) is built from the value
        // after AfterFunction, never from the raw body result.
        var normalizedResult = await NormalizeResultAsync(
            preparation, afterFunctionContext.Result, runConfig, agentContext, cancellationToken).ConfigureAwait(false);
        return new FunctionExecutionOutcome(
            functionCall.CallId,
            functionCall.Name,
            preparation.Function,
            Result: normalizedResult.ToModelResult(),
            ResultPayload: normalizedResult.ToPayload(),
            Exception: afterFunctionContext.Exception,
            Outcome: afterFunctionContext.Outcome,
            Settlement: afterFunctionContext.Settlement,
            ShouldTerminate: false,
            ToolHarnessName: preparation.ToolHarnessName,
            CallType: preparation.CallType,
            ResultMetadata: afterFunctionContext.ResultMetadata,
            Invocation: preparation.Invocation);
    }

    private static async ValueTask<NormalizedToolResult> NormalizeResultAsync(
        FunctionExecutionPreparation preparation,
        object? result,
        AgentRunConfig runConfig,
        AgentContext agentContext,
        CancellationToken cancellationToken)
    {
        var hpdFunction = preparation.Function as HPDAIFunctionFactory.HPDAIFunction;
        var declaredResultType = hpdFunction?.HPDOptions.ResultType;
        var serializerOptions = hpdFunction?.JsonSerializerOptions ?? HPDToolArgumentBinder.DefaultSerializerOptions;
        try
        {
            var normalized = await ToolResultNormalizer.NormalizeAsync(
                result, declaredResultType, serializerOptions, cancellationToken).ConfigureAwait(false);
            return await ContentRuntime.ProjectAsync(
                normalized, hpdFunction, preparation, runConfig, agentContext, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolResultNormalizationException exception)
        {
            return new NormalizedToolResult(
                [new NormalizedToolErrorPart(exception.Code, exception.Message)],
                declaredResultType?.FullName);
        }
    }

    private static string BoundDurableMessage(string value) =>
        value.Length <= 1024 ? value : value[..1024];

    public static FunctionResultContent ToFunctionResultContent(FunctionExecutionOutcome outcome)
    {
        return FunctionResultOutcomes.Stamp(
            new FunctionResultContent(outcome.CallId, outcome.Result)
            {
                Exception = outcome.Exception
            },
            outcome.Outcome);
    }
}
