using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.AI;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;

namespace HPD.Agent;

/// <summary>
/// A modern, unified AIFunctionFactory that prioritizes delegate-based invocation
/// for performance and AOT-compatibility.
/// </summary>
public static class HPDAIFunctionFactory
{
    private static readonly HPDAIFunctionFactoryOptions _defaultOptions = new();
    private static readonly JsonSerializerOptions _defaultSerializerOptions = HPDToolArgumentBinder.DefaultSerializerOptions;

    public static HPDAIFunction Create(
        Func<AIFunctionArguments, FunctionExecutionContext, CancellationToken, Task<object?>> invocation,
        HPDAIFunctionFactoryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return new HPDAIFunction(
            invocation,
            options ?? _defaultOptions);
    }

    /// <summary>Imports one plain function with an explicit host-owned permission status.</summary>
    public static HPDAIFunction Import(AIFunction function, AIFunctionPermissionBinding? permission = null,
        bool explicitlyUngoverned = false)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (function is DelegatingAIFunction or ApprovalRequiredAIFunction)
            throw new InvalidOperationException("UnsupportedFunctionWrapper: register the underlying function.");
        if (function is HPDAIFunction) throw new InvalidOperationException("Function is already normalized.");
        if ((permission is null) == !explicitlyUngoverned)
            throw new InvalidOperationException("UnsupportedFunctionPermissionStatus: choose a binding or explicitly ungoverned.");
        var properties = function.AdditionalProperties.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (properties.Keys.Any(key => key is "RequiresPermission" or "PermissionPolicy" or "PermissionAuthority" or
                "ClientToolDefinition" or "OperationContract"))
            throw new InvalidOperationException("UnsupportedFunctionMetadata: imported security metadata is not trusted.");
        var importedSchema = function.JsonSchema.Clone();
        var returnSchema = function.ReturnJsonSchema?.Clone();
        return Create(async (arguments, _, token) => await function.InvokeAsync(arguments, token).ConfigureAwait(false), new()
        {
            Name = function.Name, Description = function.Description, SchemaProvider = () => importedSchema,
            ReturnJsonSchema = returnSchema, UnderlyingMethod = function.UnderlyingMethod,
            PreserveImportedMetadata = true, SerializerOptions = function.JsonSerializerOptions,
            InputContractKind = FunctionInputContractKind.ExternalOwned,
            AdditionalProperties = properties,
            FunctionPermission = permission is null ? null : new()
            {
                RequiresPermission = true, Authority = permission.Authority,
                PolicyDescriptorId = permission.PolicyDescriptorId, Source = PermissionDeclarationSource.FrameworkDefault
            }
        });
    }

    internal static HPDAIFunction Project(AIFunction function, Dictionary<string, object?> metadata)
    {
        if (function is not HPDAIFunction hpd)
            throw new InvalidOperationException("UnsupportedFunctionPermissionStatus: normalize external tools before projection.");
        return hpd.ProjectMetadata(metadata);
    }

    /// <summary>Creates a reflection-backed function whose permission definitions are generated into the application catalog.</summary>
    /// <remarks>Generated registration remains the Native-AOT path.</remarks>
    /// <param name="method">The attributed function method.</param>
    /// <param name="instance">The target instance for an instance method.</param>
    /// <param name="serializerOptions">Runtime reflection serializer options.</param>
    [RequiresUnreferencedCode("Reflection function registration inspects method attributes and runtime JSON metadata.")]
    [RequiresDynamicCode("Reflection function registration invokes runtime methods and JSON metadata.")]
    public static HPDAIFunction CreateReflection(
        MethodInfo method,
        object? instance,
        JsonSerializerOptions? serializerOptions = null) =>
        ReflectionToolFactory.CreateExplicitFunction(
            method,
            instance,
            serializerOptions ?? HPDToolArgumentBinder.DefaultSerializerOptions);

    /// <summary>Creates an action function from one fully verified runtime composition.</summary>
    /// <param name="invocation">The admitted function body.</param>
    /// <param name="composition">The immutable action schema, policy, and structural input contract.</param>
    /// <param name="options">The remaining function metadata.</param>
    /// <returns>The composed action function.</returns>
    public static HPDAIFunction CreateComposedAction(
        Func<AIFunctionArguments, FunctionExecutionContext, CancellationToken, Task<object?>> invocation,
        VerifiedAIFunctionActionComposition composition,
        HPDAIFunctionFactoryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(composition);
        options ??= new HPDAIFunctionFactoryOptions();
        options.VerifiedActionComposition = composition;
        return Create(invocation, options);
    }


    /// <summary>
    /// Modern AIFunction implementation using delegate-based invocation with validation.
    /// </summary>
    public sealed class HPDAIFunction : AIFunction
    {
        private readonly Func<AIFunctionArguments, FunctionExecutionContext, CancellationToken, Task<object?>> _invocationHandler;
        private readonly MethodInfo? _method;

        // Constructor for the modern, delegate-based approach
        public HPDAIFunction(
            Func<AIFunctionArguments, FunctionExecutionContext, CancellationToken, Task<object?>> invocationHandler,
            HPDAIFunctionFactoryOptions options)
        {
            _invocationHandler = invocationHandler ?? throw new ArgumentNullException(nameof(invocationHandler));
            _method = options.PreserveImportedMetadata ? options.UnderlyingMethod : options.UnderlyingMethod ?? invocationHandler.Method;
            options = SnapshotOptions(options);
            if (!Enum.IsDefined(options.Replay))
            {
                throw new InvalidOperationException(
                    $"Function '{options.Name ?? _method?.Name ?? "Unknown"}' has an unsupported replay policy.");
            }
            if (options.OperationContract is not null &&
                options.AdditionalProperties?.TryGetValue("Kind", out var kind) == true &&
                string.Equals(kind?.ToString(), "Output", StringComparison.Ordinal))
                throw new InvalidOperationException("Output tools cannot declare an action invocation contract.");
            if (options.VerifiedActionComposition is { } verified)
            {
                options.OperationContract = NormalizeOperationContract(verified.OperationContract);
                options.SchemaProvider = () => verified.JsonSchema;
                options.ArgumentBinder = verified.FinalArgumentBinder;
            }
            else if (options.OperationContract is { } declaredContract)
            {
                options.OperationContract = NormalizeOperationContract(declaredContract);
            }
            HPDOptions = options;

            var methodSchema = options.SchemaProvider?.Invoke() ?? default;
            if (!Enum.IsDefined(options.InputContractKind))
                throw new InvalidOperationException("Unsupported function input-contract ownership.");
            if (options.InputContractKind == FunctionInputContractKind.ExternalOwned &&
                (options.OperationContract is not null || options.VerifiedActionComposition is not null || options.ArgumentBinder is not null))
                throw new InvalidOperationException("External input contracts cannot declare HPD-owned action or argument binders.");
            var external = options.InputContractKind == FunctionInputContractKind.ExternalOwned;
            var actionContract = options.OperationContract;
            UsesInvocationEnvelope = actionContract is not null
                ? actionContract.Actions.Values.Any(policy => policy.InvocationModePolicy == AgentInvocationModePolicy.ModelChoice)
                : options.InvocationModePolicy == AgentInvocationModePolicy.ModelChoice;
            var domainSchema = options.VerifiedActionComposition is { } composition
                ? composition.JsonSchema
                : actionContract is not null
                    ? AgentInvocationModes.CreateActionSchema(methodSchema, actionContract)
                    : external ? methodSchema : EnsureStrictObjectSchemas(methodSchema);
            JsonSchema = UsesInvocationEnvelope
                ? FunctionInvocationEnvelope.CreateSchema(domainSchema)
                : domainSchema;
            if (!external && !options.PreserveImportedMetadata) JsonSchema = EnsureStrictObjectSchemas(JsonSchema);
            Name = options.Name ?? _method?.Name ?? "Unknown";
            Description = options.Description ?? "";
            ContractDescriptor = JsonSchema.ValueKind == JsonValueKind.Undefined
                ? null
                : AIFunctionContractDescriptor.Create(
                    Name,
                    JsonSchema,
                    options.OperationContract,
                    options.FunctionPermission,
                    options.Replay,
                    options.AskedPermissions);
            CanonicalInputContract = external ? null : options.VerifiedActionComposition?.InputContract ??
                (JsonSchema.ValueKind == JsonValueKind.Undefined
                    ? null
                    : CanonicalJsonInputContract.Create(UsesInvocationEnvelope
                        ? domainSchema
                        : options.PreserveImportedMetadata ? EnsureStrictObjectSchemas(JsonSchema) : JsonSchema));
        }

        /// <summary>The input schema the model is to be shown in place of <see cref="JsonSchema"/>; null when it is that.</summary>
        internal JsonElement? ShownSchema { get; private set; }

        /// <summary>
        /// The same function, shown to the model with a smaller input schema: for middleware that leaves out what this agent or run would be refused, such as an action its settings turn off.
        /// Put it into the request's tools in the function's place (<see cref="HPD.Agent.Middleware.BeforeIterationContext.Options"/>). What the function accepts, how a call is checked and its
        /// permissions do not change, and <see cref="HPD.Agent.AgentConfig.ToolInputs"/> still decides how much of it is sent.
        /// </summary>
        /// <param name="schema">A JSON Schema whose calls this function accepts too.</param>
        public HPDAIFunction ShownAs(JsonElement schema)
        {
            if (schema.ValueKind != JsonValueKind.Object) throw new ArgumentException("An input schema is an object.", nameof(schema));
            var shown = (HPDAIFunction)MemberwiseClone();
            shown.ShownSchema = schema.Clone();
            return shown;
        }

        private static JsonElement EnsureStrictObjectSchemas(JsonElement schema)
        {
            if (schema.ValueKind == JsonValueKind.Undefined)
                return schema;

            var node = JsonNode.Parse(schema.GetRawText());
            Normalize(node);
            using var document = JsonDocument.Parse(node?.ToJsonString() ?? "null");
            return document.RootElement.Clone();

            static void Normalize(JsonNode? current)
            {
                if (current is JsonArray array)
                {
                    foreach (var item in array)
                        Normalize(item);
                    return;
                }
                if (current is not JsonObject obj)
                    return;

                var declaresObject = obj["type"] is JsonValue typeValue &&
                    typeValue.TryGetValue<string>(out var type) &&
                    string.Equals(type, "object", StringComparison.Ordinal);
                if (declaresObject && !obj.ContainsKey("additionalProperties"))
                    obj["additionalProperties"] = false;

                foreach (var property in obj)
                    Normalize(property.Value);
            }
        }

        private static HPDAIFunctionFactoryOptions SnapshotOptions(HPDAIFunctionFactoryOptions source) => new()
        {
            Name = source.Name,
            ReturnJsonSchema = source.ReturnJsonSchema?.Clone(),
            UnderlyingMethod = source.UnderlyingMethod,
            PreserveImportedMetadata = source.PreserveImportedMetadata,
            InputContractKind = source.InputContractKind,
            PermissionSourceRevision = source.PermissionSourceRevision,
            Description = source.Description,
            ParameterDescriptions = source.ParameterDescriptions is null
                ? null
                : new Dictionary<string, string>(source.ParameterDescriptions, StringComparer.Ordinal),
            FunctionPermission = source.FunctionPermission,
            AskedPermissions = [.. source.AskedPermissions],
            SerializerOptions = source.SerializerOptions,
            ResultType = source.ResultType,
            ContentProjectionPlan = source.ContentProjectionPlan,
            MarshalResult = source.MarshalResult,
            InvocationModePolicy = source.InvocationModePolicy,
            InvocationModeHandling = source.InvocationModeHandling,
            Replay = source.Replay,
            ReadOnly = source.ReadOnly,
            OperationContract = source.OperationContract,
            VerifiedActionComposition = source.VerifiedActionComposition,
            OperationNotification = source.OperationNotification,
            Validator = source.Validator,
            ArgumentBinder = source.ArgumentBinder,
            SchemaProvider = source.SchemaProvider,
            InputSchema = source.InputSchema,
            AdditionalProperties = source.AdditionalProperties is null
                ? null
                : new Dictionary<string, object?>(source.AdditionalProperties, StringComparer.Ordinal)
        };

        private static AIFunctionOperationContract NormalizeOperationContract(
            AIFunctionOperationContract contract)
        {
            if (string.IsNullOrWhiteSpace(contract.ActionArgumentName) ||
                string.IsNullOrWhiteSpace(contract.Discriminator) || contract.Actions.Count == 0)
                throw new InvalidOperationException("The function action contract is incomplete.");
            var actions = new Dictionary<string, AIFunctionActionPolicy>(StringComparer.Ordinal);
            foreach (var (action, policy) in contract.Actions)
            {
                if (string.IsNullOrWhiteSpace(action) || policy is null || !actions.TryAdd(action, policy))
                    throw new InvalidOperationException("Function actions must have unique non-empty discriminators.");
                if (!Enum.IsDefined(policy.InvocationModePolicy) ||
                    !Enum.IsDefined(policy.InvocationModeHandling) ||
                    !Enum.IsDefined(policy.Replay))
                    throw new InvalidOperationException($"Function action '{action}' has an unsupported invocation policy.");
            }
            return contract with
            {
                Actions = new ReadOnlyDictionary<string, AIFunctionActionPolicy>(actions)
            };
        }

        internal HPDAIFunction ProjectMetadata(Dictionary<string, object?> metadata)
        {
            var options = SnapshotOptions(HPDOptions);
            options.AdditionalProperties = metadata;
            options.UnderlyingMethod = _method;
            return new HPDAIFunction(_invocationHandler, options);
        }

        internal HPDAIFunctionFactoryOptions HPDOptions { get; }

        /// <summary>Gets the immutable function-level permission declaration snapshot.</summary>
        public AIFunctionPermissionDeclaration? PermissionDeclaration => HPDOptions.FunctionPermission;

        /// <summary>Gets the immutable function-level replay eligibility snapshot.</summary>
        public ReplayPolicy Replay => HPDOptions.Replay;

        /// <summary>Gets the immutable function-level read-only declaration snapshot.</summary>
        public bool ReadOnly => HPDOptions.ReadOnly;

        /// <summary>Gets the immutable normalized closed-action contract snapshot.</summary>
        public AIFunctionOperationContract? OperationContract => HPDOptions.OperationContract;

        /// <summary>Gets the immutable function-level invocation-mode policy snapshot.</summary>
        public AgentInvocationModePolicy InvocationModePolicy => HPDOptions.InvocationModePolicy;

        /// <summary>Gets the immutable function-level invocation handling snapshot.</summary>
        public AgentInvocationModeHandling InvocationModeHandling => HPDOptions.InvocationModeHandling;

        /// <summary>Gets bounded parameter descriptions declared by the function.</summary>
        public IReadOnlyDictionary<string, string> ParameterDescriptions =>
            HPDOptions.ParameterDescriptions ?? new Dictionary<string, string>();

        /// <summary>Gets the deferred generated final argument binder, when one is installed.</summary>
        public Func<JsonElement, AIFunctionBindingResult>? ArgumentBinder => HPDOptions.ArgumentBinder;
        public override string Name { get; }
        public override string Description { get; }
        public override JsonElement JsonSchema { get; }
        public override MethodInfo? UnderlyingMethod => _method;
        public override JsonElement? ReturnJsonSchema => HPDOptions.ReturnJsonSchema;
        public override JsonSerializerOptions JsonSerializerOptions => HPDOptions.SerializerOptions ?? _defaultSerializerOptions;

        /// <summary>Gets the immutable composed contract published by this generated function.</summary>
        public AIFunctionContractDescriptor? ContractDescriptor { get; }

        internal bool UsesInvocationEnvelope { get; }

        internal IAIInputContract? CanonicalInputContract { get; }

        public ValueTask<object?> InvokeAsync(
            AIFunctionArguments arguments,
            FunctionExecutionContext functionContext,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(functionContext);
            return InvokeCoreAsync(arguments, functionContext, normalizeResult: true, cancellationToken);
        }

        internal ValueTask<object?> InvokeRawAsync(
            AIFunctionArguments arguments,
            FunctionExecutionContext functionContext,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(functionContext);
            return InvokeCoreAsync(arguments, functionContext, normalizeResult: false, cancellationToken);
        }

        public override IReadOnlyDictionary<string, object?> AdditionalProperties
        {
            get
            {
                if (HPDOptions.AdditionalProperties == null)
                    return base.AdditionalProperties;

                // Return the dictionary as IReadOnlyDictionary
                return HPDOptions.AdditionalProperties;
            }
        }

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => throw new InvalidOperationException("HPD functions require FunctionExecutionContext. Invoke them through the agent runtime or call InvokeAsync(arguments, functionContext, cancellationToken).");

        /// <summary>The error with the shape the refused object should have had, when the schema and the arguments decide it.</summary>
        /// <param name="error">The error.</param>
        /// <param name="arguments">The refused arguments, without an invocation envelope.</param>
        internal ValidationError WithExpected(ValidationError error, JsonElement arguments)
        {
            error.Expected ??= InputSchemaText.Expected(JsonSchema, arguments, error.Property, UsesInvocationEnvelope);
            return error;
        }

        private async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            FunctionExecutionContext functionContext,
            bool normalizeResult,
            CancellationToken cancellationToken)
        {
            var resolvedInvocation = functionContext.InvocationMode;
            if (UsesInvocationEnvelope && resolvedInvocation is null)
                throw new InvalidOperationException(
                    "Model-choice functions require an invocation prepared by the agent execution pipeline.");

            // 1. Robustly get the JSON arguments for validation.
            JsonElement jsonArgs;
            var existingJson = arguments.GetJson();
            if (existingJson.ValueKind != JsonValueKind.Undefined)
            {
                jsonArgs = existingJson;
            }
            else
            {
                if (HPDOptions.ArgumentBinder is not null)
                {
                    return CreateValidationError(
                        string.Empty,
                        "raw_json_required",
                        "Generated AI functions require the original JSON argument object.");
                }

                // If no raw JSON is available, serialize the arguments dictionary.
                var argumentsDict = arguments
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                var jsonString = JsonSerializer.Serialize(argumentsDict, HPDJsonContext.Default.DictionaryStringObject);
                jsonArgs = JsonDocument.Parse(jsonString).RootElement;
            }

            arguments.SetJson(jsonArgs);
            arguments.SetJsonSerializerOptions(JsonSerializerOptions);
            var serializerOptions = JsonSerializerOptions;
            var runtimeHandlesInvocationMode =
                (resolvedInvocation?.Handling ?? HPDOptions.InvocationModeHandling) ==
                AgentInvocationModeHandling.Runtime;
            var validationJsonArgs = jsonArgs;

            // 2. Bind generated contracts once, or use the validator for external/manual functions.
            arguments.ClearBoundInput();
            IReadOnlyList<ValidationError>? validationErrors;
            if (HPDOptions.ArgumentBinder is not null)
            {
                var binding = HPDOptions.ArgumentBinder(validationJsonArgs);
                validationErrors = binding.Errors;
                if (binding.Value is not null && binding.Errors.Count == 0)
                    arguments.SetBoundInput(new AIFunctionBoundInput(binding.Value, binding.EffectiveJson.Clone()));
            }
            else
            {
                validationErrors = HPDOptions.Validator?.Invoke(validationJsonArgs, serializerOptions);
            }

            // TODO: Add container-specific parameter validation
            // Edge case: LLMs sometimes try to invoke containers with parameters like Math({function: "Add", a: 5, b: 10})
            // instead of first expanding the container with Math() then calling Add(5, 10).
            // Future work: Detect IsContainer metadata and reject any parameter invocations with helpful retry guidance.

            if (validationErrors != null && validationErrors.Count > 0)
            {
                // 3. Return structured error on failure.
                var errorResponse = new ValidationErrorResponse();
                foreach (var error in validationErrors)
                {
                    errorResponse.Errors.Add(WithExpected(error, validationJsonArgs));
                }
                return JsonSerializer.SerializeToElement(errorResponse, HPDJsonContext.Default.ValidationErrorResponse);
            }

            // 4. Invoke the function using the delegate approach only.
            if (!runtimeHandlesInvocationMode)
            {
                var directResult = await _invocationHandler(
                    arguments,
                    functionContext,
                    cancellationToken).ConfigureAwait(false);
                if (!normalizeResult)
                    return directResult;
                var normalized = await ToolResultNormalizer.NormalizeAsync(
                    directResult, HPDOptions.ResultType, serializerOptions, cancellationToken).ConfigureAwait(false);
                return normalized.ToModelResult();
            }

            var invocation = await FunctionInvocationRuntime.InvokeAsync(
                new FunctionInvocationRuntime.FunctionInvocationRequest
                {
                    Name = Name,
                    Arguments = arguments,
                    ParentContext = functionContext,
                    InvocationModePolicy = HPDOptions.InvocationModePolicy,
                    ResolvedInvocation = resolvedInvocation,
                    OperationNotification = HPDOptions.OperationNotification,
                    InvokeFunctionAsync = InvokeFunctionBodyAsync
                },
                cancellationToken).ConfigureAwait(false);

            return invocation.ToToolResult();

            async Task<object?> InvokeFunctionBodyAsync(
                AIFunctionArguments invocationArguments,
                FunctionExecutionContext invocationContext,
                CancellationToken invocationToken)
            {
                var result = await _invocationHandler(
                    invocationArguments,
                    invocationContext,
                    invocationToken).ConfigureAwait(false);
                if (!normalizeResult)
                    return result;
                var normalized = await ToolResultNormalizer.NormalizeAsync(
                    result, HPDOptions.ResultType, serializerOptions, invocationToken).ConfigureAwait(false);
                return normalized.ToModelResult();
            }
        }
    }

    private static JsonElement CreateValidationError(string property, string errorCode, string message)
    {
        var response = new ValidationErrorResponse();
        response.Errors.Add(new ValidationError
        {
            Property = property,
            ErrorCode = errorCode,
            ErrorMessage = message
        });
        return JsonSerializer.SerializeToElement(response, HPDJsonContext.Default.ValidationErrorResponse);
    }

}

/// <summary>Describes the immutable composed JSON contract exposed by an HPD AI function.</summary>
public sealed record AIFunctionContractDescriptor
{
    /// <summary>Gets the published function name.</summary>
    public required string FunctionName { get; init; }

    /// <summary>Gets the lowercase SHA-256 fingerprint of the canonical composed schema.</summary>
    public required string CanonicalSchemaFingerprint { get; init; }

    /// <summary>Gets a detached copy of the canonical composed schema.</summary>
    public required JsonElement CanonicalSchema { get; init; }

    internal static AIFunctionContractDescriptor Create(
        string functionName,
        JsonElement schema,
        AIFunctionOperationContract? operationContract = null,
        AIFunctionPermissionDeclaration? functionPermission = null,
        ReplayPolicy functionReplay = ReplayPolicy.Never,
        IReadOnlyList<AIFunctionPermissionDeclaration>? asked = null)
    {
        var canonical = new StringBuilder(schema.GetRawText());
        if (operationContract is not null)
        {
            canonical.Append('|').Append(operationContract.ActionArgumentName)
                .Append('|').Append(operationContract.Discriminator);
            foreach (var (action, policy) in operationContract.Actions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                canonical.Append('|').Append(action).Append(':')
                    .Append((int)policy.InvocationModePolicy).Append(':')
                    .Append((int)policy.InvocationModeHandling).Append(':')
                    .Append((int)policy.Replay);
                AppendPermission(canonical, policy.Permission);
            }
        }
        canonical.Append("|replay:").Append((int)functionReplay);
        AppendPermission(canonical, functionPermission);
        foreach (var permission in asked ?? []) AppendPermission(canonical.Append("|asks"), permission);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))
            .ToLowerInvariant();
        return new AIFunctionContractDescriptor
        {
            FunctionName = functionName,
            CanonicalSchemaFingerprint = fingerprint,
            CanonicalSchema = schema.Clone()
        };

        static void AppendPermission(StringBuilder builder, AIFunctionPermissionDeclaration? permission)
        {
            if (permission is null) return;
            builder.Append("|permission:").Append(permission.RequiresPermission ? '1' : '0')
                .Append(':').Append(permission.Authority)
                .Append(':').Append(permission.PolicyDescriptorId)
                .Append(':').Append((int)permission.Source);
        }
    }
}

/// <summary>
/// Extensions to AIFunctionArguments for JSON handling.
/// </summary>
public static class AIFunctionArgumentsExtensions
{
    private sealed class ArgumentMetadata
    {
        internal JsonElement Json;
        internal JsonSerializerOptions? SerializerOptions;
        internal AIFunctionBoundInput? BoundInput;
        internal FunctionArgumentIngressProvenance Provenance = FunctionArgumentIngressProvenance.Original;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AIFunctionArguments, ArgumentMetadata>
        Metadata = new();

    internal static void SetIngressProvenance(
        this AIFunctionArguments arguments,
        FunctionArgumentIngressProvenance provenance) => Metadata.GetOrCreateValue(arguments).Provenance = provenance;

    internal static FunctionArgumentIngressProvenance GetIngressProvenance(this AIFunctionArguments arguments) =>
        Metadata.TryGetValue(arguments, out var metadata) ? metadata.Provenance : FunctionArgumentIngressProvenance.Original;

    /// <summary>Gets the authoritative JSON associated with the arguments, when available.</summary>
    public static JsonElement GetJson(this AIFunctionArguments arguments) =>
        Metadata.TryGetValue(arguments, out var metadata) ? metadata.Json : default;

    /// <summary>Associates authoritative JSON with the arguments without adding a tool argument.</summary>
    public static void SetJson(this AIFunctionArguments arguments, JsonElement json) =>
        Metadata.GetOrCreateValue(arguments).Json = json;

    /// <summary>Gets the serializer options associated with the arguments.</summary>
    public static JsonSerializerOptions GetJsonSerializerOptions(this AIFunctionArguments arguments) =>
        Metadata.TryGetValue(arguments, out var metadata) && metadata.SerializerOptions is { } options
            ? options : HPDToolArgumentBinder.DefaultSerializerOptions;

    /// <summary>Associates serializer options without adding a tool argument.</summary>
    public static void SetJsonSerializerOptions(this AIFunctionArguments arguments, JsonSerializerOptions options) =>
        Metadata.GetOrCreateValue(arguments).SerializerOptions = options;

    /// <summary>Stores the complete one-shot result produced by an input binder.</summary>
    public static void SetBoundInput(this AIFunctionArguments arguments, AIFunctionBoundInput value) =>
        Metadata.GetOrCreateValue(arguments).BoundInput = value;

    internal static void ClearBoundInput(this AIFunctionArguments arguments) =>
        Metadata.GetOrCreateValue(arguments).BoundInput = null;

    internal static void CopyBoundInputTo(this AIFunctionArguments source, AIFunctionArguments target)
    {
        if (Metadata.TryGetValue(source, out var metadata) && metadata.BoundInput is { } input)
            target.SetBoundInput(input);
    }

    /// <summary>Gets the complete one-shot bound input produced before invocation.</summary>
    public static AIFunctionBoundInput GetBoundInput(this AIFunctionArguments arguments) =>
        Metadata.TryGetValue(arguments, out var metadata) && metadata.BoundInput is { } input
            ? input : throw new InvalidOperationException("AI-function arguments were not bound before invocation.");

    /// <summary>Gets the one-shot result produced by a generated argument binder.</summary>
    public static T GetBoundArguments<T>(this AIFunctionArguments arguments) =>
        Metadata.TryGetValue(arguments, out var metadata) && metadata.BoundInput is { Value: T typed }
            ? typed : throw new InvalidOperationException("Generated AI-function arguments were not bound before invocation.");

}

/// <summary>Contains the CLR value and effective canonical JSON produced by successful input binding.</summary>
/// <param name="Value">The generated CLR value or private argument carrier.</param>
/// <param name="EffectiveJson">The detached effective JSON document.</param>
public sealed record AIFunctionBoundInput(object Value, JsonElement EffectiveJson);

public static class HPDToolArgumentBinder
{
    public static JsonSerializerOptions DefaultSerializerOptions { get; } = CreateDefaultSerializerOptions();

    public static bool TryGetProperty(JsonElement json, string name, out JsonElement value)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        return json.TryGetProperty(name, out value) ||
            json.TryGetProperty(ToCamelCase(name), out value) ||
            json.TryGetProperty(name.ToLowerInvariant(), out value);
    }

    public static T BindRequired<T>(JsonElement json, string name, JsonSerializerOptions serializerOptions)
    {
        if (!TryGetProperty(json, name, out var property))
        {
            throw new HPDToolArgumentException(
                name,
                $"Required property '{name}' is missing.",
                "missing_required_property");
        }

        if (property.ValueKind == JsonValueKind.Null)
        {
            throw new HPDToolArgumentException(
                name,
                $"Property '{name}' is required and cannot be null.",
                "null_required_property",
                attemptedValue: property);
        }

        return BindValue<T>(property, name, serializerOptions);
    }

    public static T BindOptional<T>(JsonElement json, string name, T defaultValue, JsonSerializerOptions serializerOptions)
    {
        return TryGetProperty(json, name, out var property)
            ? BindValue<T>(property, name, serializerOptions)
            : defaultValue;
    }

    public static T BindValue<T>(JsonElement property, string name, JsonSerializerOptions serializerOptions)
    {
        if (property.ValueKind == JsonValueKind.Null)
        {
            var nullableType = Nullable.GetUnderlyingType(typeof(T));
            if (typeof(T).IsValueType && nullableType is null)
            {
                throw new HPDToolArgumentException(
                    name,
                    $"Property '{name}' is required and cannot be null.",
                    "null_required_property",
                    attemptedValue: property);
            }

            return default!;
        }

        var targetType = typeof(T);
        var enumType = Nullable.GetUnderlyingType(targetType) ?? (targetType.IsEnum ? targetType : null);
        if (enumType is not null)
        {
            return BindEnum<T>(property, name, enumType);
        }

        try
        {
            var typeInfo = serializerOptions.GetTypeInfo(typeof(T));
            return (T)JsonSerializer.Deserialize(property, typeInfo)!;
        }
        catch (JsonException ex)
        {
            throw new HPDToolArgumentException(name, ex.Message, "type_conversion_error", ex, property);
        }
        catch (NotSupportedException ex)
        {
            throw new HPDToolArgumentException(name, ex.Message, "unsupported_parameter_type", ex, property);
        }
    }

    public static void ValidateNoUnmappedProperties(
        JsonElement json,
        JsonSerializerOptions serializerOptions,
        params string[] expectedNames)
    {
        if (serializerOptions.UnmappedMemberHandling != JsonUnmappedMemberHandling.Disallow ||
            json.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in json.EnumerateObject())
        {
            if (!IsExpectedPropertyName(property.Name, expectedNames))
            {
                throw new HPDToolArgumentException(
                    property.Name,
                    $"Property '{property.Name}' does not correspond to any tool parameter.",
                    "unmapped_property",
                    attemptedValue: property.Value);
            }
        }
    }

    private static T BindEnum<T>(JsonElement property, string name, Type enumType)
    {
        try
        {
            object value = property.ValueKind switch
            {
                JsonValueKind.String => Enum.Parse(enumType, property.GetString() ?? "", ignoreCase: true),
                JsonValueKind.Number => Enum.ToObject(enumType, property.GetInt64()),
                _ => throw new JsonException($"Cannot convert {property.ValueKind} to {enumType.Name}.")
            };

            return (T)value;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or JsonException)
        {
            throw new HPDToolArgumentException(name, ex.Message, "type_conversion_error", ex, property);
        }
    }

    private static JsonSerializerOptions CreateDefaultSerializerOptions()
    {
        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
        {
            IncludeFields = true
        };
        options.TypeInfoResolverChain.Add(HPDJsonContext.Default);
        options.TypeInfoResolverChain.Add(Serialization.HpdAgentJsonUtilities.RegisteredResolver);
        Serialization.HpdAgentJsonUtilities.RegisterContentTypes(options);
        options.MakeReadOnly();
        return options;
    }

    private static bool IsExpectedPropertyName(string actualName, string[] expectedNames)
    {
        foreach (var expectedName in expectedNames)
        {
            if (string.Equals(actualName, expectedName, StringComparison.Ordinal) ||
                string.Equals(actualName, ToCamelCase(expectedName), StringComparison.Ordinal) ||
                string.Equals(actualName, expectedName.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string ToCamelCase(string value)
    {
        return string.IsNullOrEmpty(value) || char.IsLower(value[0])
            ? value
            : char.ToLowerInvariant(value[0]) + value.Substring(1);
    }
}

public sealed class HPDToolArgumentException : JsonException
{
    public HPDToolArgumentException(
        string propertyName,
        string message,
        string errorCode,
        Exception? innerException = null,
        JsonElement? attemptedValue = null,
        IReadOnlyList<string>? allowedValues = null)
        : base(message, innerException)
    {
        PropertyName = propertyName;
        ErrorCode = errorCode;
        AttemptedValue = attemptedValue?.Clone();
        AllowedValues = allowedValues?.ToArray();
    }

    public string PropertyName { get; }

    public string ErrorCode { get; }

    /// <summary>Gets the supplied JSON value that caused this validation failure.</summary>
    public JsonElement? AttemptedValue { get; }

    /// <summary>Gets the closed set of values accepted at the failed discriminator path.</summary>
    public IReadOnlyList<string>? AllowedValues { get; }

    public ValidationError ToValidationError() =>
        new()
        {
            Property = PropertyName,
            ErrorMessage = Message,
            ErrorCode = ErrorCode,
            AttemptedValue = AttemptedValue,
            AllowedValues = AllowedValues?.ToArray()
        };
}

/// <summary>Identifies the authority that owns a function's input schema.</summary>
public enum FunctionInputContractKind
{
    /// <summary>HPD owns and validates the function's canonical input contract.</summary>
    HpdOwned,
    /// <summary>The underlying external function owns the schema and validates its inputs.</summary>
    ExternalOwned,
    /// <summary>HPD projects the contract from an external specification.</summary>
    ProjectedSpecification
}

public class HPDAIFunctionFactoryOptions
{
    public JsonElement? ReturnJsonSchema { get; set; }
    public MethodInfo? UnderlyingMethod { get; set; }
    internal bool PreserveImportedMetadata { get; set; }
    /// <summary>Gets or sets which source owns the function's input contract.</summary>
    public FunctionInputContractKind InputContractKind { get; set; } = FunctionInputContractKind.HpdOwned;
    /// <summary>Gets or sets a stable, non-secret revision identifying the registered source and connection.</summary>
    /// <remarks>When supplied, remembered approvals are scoped to this revision.</remarks>
    public string? PermissionSourceRevision { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public Dictionary<string, string>? ParameterDescriptions { get; set; }
    /// <summary>Gets or sets the complete normalized function permission declaration.</summary>
    public AIFunctionPermissionDeclaration? FunctionPermission { get; set; }
    /// <summary>Gets or sets what the function asks permission for while it runs (<see cref="AsksPermissionAttribute"/>).</summary>
    public IReadOnlyList<AIFunctionPermissionDeclaration> AskedPermissions { get; set; } = [];

    public JsonSerializerOptions? SerializerOptions { get; set; }
    public Type? ResultType { get; set; }
    /// <summary>Gets or sets the generated native result offload projection.</summary>
    public ContentProjectionPlan? ContentProjectionPlan { get; set; }
    public Func<object?, Type?, CancellationToken, ValueTask<object?>>? MarshalResult { get; set; }
    public AgentInvocationModePolicy InvocationModePolicy { get; set; } =
        AgentInvocationModePolicy.SynchronousOnly;
    public AgentInvocationModeHandling InvocationModeHandling { get; set; } =
        AgentInvocationModeHandling.Runtime;

    /// <summary>Gets or sets whether the function is safe to replay automatically.</summary>
    public ReplayPolicy Replay { get; set; } = ReplayPolicy.Never;

    /// <summary>Gets or sets whether the function only reads state. Undeclared functions change state.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>Gets or sets the generated closed-union action contract for this function.</summary>
    public AIFunctionOperationContract? OperationContract { get; set; }

    /// <summary>Gets or sets the single verified composition used by an action function.</summary>
    public VerifiedAIFunctionActionComposition? VerifiedActionComposition { get; set; }
    public AgentOperationNotificationPolicy OperationNotification { get; set; } =
        new AgentOperationNotificationPolicy();

    // The validator now returns a list of detailed, structured errors.
    public Func<JsonElement, JsonSerializerOptions, List<ValidationError>>? Validator { get; set; }

    /// <summary>
    /// Gets or sets the generated one-shot structural validator and argument binder.
    /// A successful result is retained through invocation so CLR construction is not repeated.
    /// </summary>
    public Func<JsonElement, AIFunctionBindingResult>? ArgumentBinder { get; set; }

    public Func<JsonElement>? SchemaProvider { get; set; }

    /// <summary>Gets or sets how much of the input schema the model is sent. Null when the author says nothing: the agent's default applies.</summary>
    public InputSchemaMode? InputSchema { get; set; }

    // Additional metadata properties for ToolHarness Collapsing and other features
    public Dictionary<string, object?>? AdditionalProperties { get; set; }
}

/// <summary>
/// Holds an immutable, structurally verified closed-action schema and its exact runtime policy contract.
/// The same contract is used by generated functions and deterministic application composition.
/// </summary>
public sealed class VerifiedAIFunctionActionComposition
{
    /// <summary>Creates and verifies one closed action composition.</summary>
    /// <param name="jsonSchema">The complete schema including action controls.</param>
    /// <param name="operationContract">The exact discriminator-to-policy table.</param>
    /// <param name="finalArgumentBinder">An optional generated binder invoked only after permission admission.</param>
    public VerifiedAIFunctionActionComposition(
        JsonElement jsonSchema,
        AIFunctionOperationContract operationContract,
        Func<JsonElement, AIFunctionBindingResult>? finalArgumentBinder = null)
    {
        ArgumentNullException.ThrowIfNull(operationContract);
        JsonSchema = jsonSchema.Clone();
        OperationContract = operationContract with
        {
            Actions = new ReadOnlyDictionary<string, AIFunctionActionPolicy>(
                new Dictionary<string, AIFunctionActionPolicy>(operationContract.Actions, StringComparer.Ordinal))
        };
        AgentInvocationModes.ValidateActionSchema(JsonSchema, OperationContract);
        InputContract = CanonicalJsonInputContract.Create(JsonSchema);
        FinalArgumentBinder = finalArgumentBinder;
        CompositionFingerprint = AIFunctionContractDescriptor.Create(
            "<verified-action-composition>", JsonSchema, OperationContract).CanonicalSchemaFingerprint;
    }

    /// <summary>Gets the immutable canonical action schema.</summary>
    public JsonElement JsonSchema { get; }

    /// <summary>Gets the complete immutable action policy contract.</summary>
    public AIFunctionOperationContract OperationContract { get; }

    /// <summary>Gets the canonical structural input contract used before permission admission.</summary>
    public IAIInputContract InputContract { get; }

    /// <summary>
    /// Gets the generated author-CLR binder. The runtime invokes this binder only after permission
    /// admission, so denied calls cannot run author constructors, setters, or converters.
    /// </summary>
    internal Func<JsonElement, AIFunctionBindingResult>? FinalArgumentBinder { get; }

    /// <summary>Gets the stable canonical composition fingerprint.</summary>
    public string CompositionFingerprint { get; }

}

/// <summary>Contains either one bound input with effective JSON or structural validation errors.</summary>
public sealed record AIFunctionBindingResult(
    object? Value,
    JsonElement EffectiveJson,
    IReadOnlyList<ValidationError> Errors)
{
    /// <summary>Creates a successful binding result.</summary>
    public static AIFunctionBindingResult Success(object? value, JsonElement effectiveJson) =>
        new(value, effectiveJson.Clone(), Array.Empty<ValidationError>());

    /// <summary>Creates a failed binding result.</summary>
    public static AIFunctionBindingResult Failure(ValidationError error) =>
        new(null, default, new[] { error });
}

public sealed record HPDToolSerializationOptions(JsonSerializerOptions? SerializerOptions = null);

/// <summary>
/// A structured response sent to the AI when function argument validation fails.
/// </summary>
public class ValidationErrorResponse
{
    [JsonPropertyName("error_type")]
    public string ErrorType { get; set; } = "validation_error";

    [JsonPropertyName("errors")]
    public List<ValidationError> Errors { get; set; } = new();

    [JsonPropertyName("retry_guidance")]
    public string RetryGuidance { get; set; } = "The provided arguments are invalid. Please review the errors, correct the arguments based on the function schema, and try again.";
}

/// <summary>
/// Describes a single validation error for a specific property, matching pydantic-ai's structure.
/// </summary>
public class ValidationError
{
    [JsonPropertyName("property")]
    public string Property { get; set; } = "";

    [JsonPropertyName("attempted_value")]
    public JsonElement? AttemptedValue { get; set; }

    [JsonPropertyName("error_message")]
    public string ErrorMessage { get; set; } = "";

    [JsonPropertyName("error_code")]
    public string ErrorCode { get; set; } = "";

    /// <summary>Gets or sets the closed set of values accepted by a rejected discriminator.</summary>
    [JsonPropertyName("allowed_values")]
    public string[]? AllowedValues { get; set; }

    /// <summary>Gets or sets the shape of the object that holds the rejected property, as short type text; null when it is not known.</summary>
    [JsonPropertyName("expected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Expected { get; set; }
}
