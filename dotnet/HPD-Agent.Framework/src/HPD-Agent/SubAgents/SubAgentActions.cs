using System.Collections.ObjectModel;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>Immutable pre-filter catalog of every subagent declaration admitted by an agent build.</summary>
internal sealed record SubAgentDeclarationCatalog
{
    /// <summary>Gets the stable revision fingerprint of the declarations.</summary>
    public required string Revision { get; init; }

    /// <summary>Gets declarations keyed by their generated capability identity.</summary>
    public required IReadOnlyDictionary<CapabilityId, SubAgentActionDescriptor> Declarations { get; init; }

    /// <summary>Creates and validates a catalog before any visibility filtering is applied.</summary>
    /// <param name="declarations">All materialized subagent declarations.</param>
    /// <returns>A canonical immutable catalog.</returns>
    public static SubAgentDeclarationCatalog Create(IEnumerable<SubAgentActionDescriptor> declarations)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        var ordered = declarations
            .OrderBy(static value => value.CapabilityId.Value, StringComparer.Ordinal)
            .ThenBy(static value => value.ParentToolHarness, StringComparer.Ordinal)
            .ThenBy(static value => value.Action, StringComparer.Ordinal)
            .ToArray();
        var map = new Dictionary<CapabilityId, SubAgentActionDescriptor>();
        foreach (var declaration in ordered)
        {
            if (map.TryGetValue(declaration.CapabilityId, out var existing))
                throw new InvalidOperationException(
                    $"Duplicate subagent capability '{declaration.CapabilityId.Value}' is declared by " +
                    $"'{existing.ParentToolHarness}' and '{declaration.ParentToolHarness}'.");
            map.Add(declaration.CapabilityId, declaration);
        }
        var canonical = string.Join("\n", ordered.Select(static value => string.Join('|',
            value.CapabilityId.Value,
            value.DeclarationIdentity?.CanonicalValue,
            value.ParentToolHarness,
            value.RequiresToolHarnessActivation,
            value.Action,
            value.Definition.AgentId,
            value.Definition.Name,
            value.Description,
            value.InvocationModePolicy,
            value.InvocationModeHandling,
            value.ContextPolicy,
            value.RequiresPermission,
            value.Definition.Availability.MaximumChildDepth)));
        return new SubAgentDeclarationCatalog
        {
            Revision = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(canonical))),
            Declarations = new ReadOnlyDictionary<CapabilityId, SubAgentActionDescriptor>(map)
        };
    }

}

internal sealed record SubAgentDeclarationCatalogPin(
    IReadOnlyList<SubAgentActionDescriptor> Actions,
    SubAgentDeclarationCatalog Catalog);

/// <summary>Immutable generated declaration for one model-facing subagent creation action.</summary>
public sealed record SubAgentActionDescriptor
{
    /// <summary>Gets the generated source member used for declaration-based selection.</summary>
    public string? DeclarationMemberName { get; init; }

    /// <summary>Gets the structured declaration identity established by the owning harness.</summary>
    public SubAgentDeclarationIdentity? DeclarationIdentity { get; init; }

    /// <summary>Gets the declaring ToolHarness model identity used for creation visibility.</summary>
    public required string ParentToolHarness { get; init; }
    /// <summary>Gets whether creation requires the declaring ToolHarness to be expanded.</summary>
    public required bool RequiresToolHarnessActivation { get; init; }
    /// <summary>Gets the exact closed-union discriminator.</summary>
    public required string Action { get; init; }
    /// <summary>Gets the model-facing role description.</summary>
    public required string Description { get; init; }
    /// <summary>Gets the stable generated capability identity.</summary>
    public required CapabilityId CapabilityId { get; init; }
    /// <summary>Gets the frozen durable child definition.</summary>
    public required SubAgent Definition { get; init; }
    /// <summary>Gets the effective invocation-mode policy.</summary>
    public required AgentInvocationModePolicy InvocationModePolicy { get; init; }
    /// <summary>Gets the effective invocation-mode handling.</summary>
    public required AgentInvocationModeHandling InvocationModeHandling { get; init; }
    /// <summary>Gets the declaration's child-context policy.</summary>
    public required SubAgentContextPolicy ContextPolicy { get; init; }
    /// <summary>Gets whether permission is required before this branch is bound.</summary>
    public required bool RequiresPermission { get; init; }
    /// <summary>Gets the generated exact final binder for this admitted role branch.</summary>
    public Func<JsonElement, AIFunctionBindingResult>? BranchBinder { get; init; }
}

/// <summary>Normalizes and resolves the run-configuration target collection.</summary>
internal static class SubAgentRunConfigurations
{
    internal static IReadOnlyList<SubAgentRunConfig>? Normalize(
        IReadOnlyList<SubAgentRunConfig>? entries,
        ProviderComposition? composition,
        SubAgentDeclarationCatalog? catalog)
    {
        if (entries is null)
            return null;

        var result = new List<SubAgentRunConfig>(entries.Count);
        var exactTargets = new HashSet<string>(StringComparer.Ordinal);
        var hasAll = false;
        foreach (var entry in entries)
        {
            if (entry is null)
                throw TargetError("subagent_target_missing", "Subagent run configuration entries cannot be null.");
            if (entry.Target is AllSubAgentTarget)
            {
                if (hasAll)
                    throw TargetError("subagent_target_duplicate", "Only one SubAgentTarget.All baseline is allowed.");
                hasAll = true;
            }
            else
            {
                var matches = ResolveMatches(entry.Target, catalog);
                var declaration = AssertUnique(entry.Target, matches);
                var identity = declaration.DeclarationIdentity
                    ?? throw TargetError("subagent_declaration_identity_missing",
                        $"Subagent declaration '{declaration.CapabilityId.Value}' has no structured identity.");
                if (!exactTargets.Add(identity.CanonicalValue))
                    throw TargetError("subagent_target_duplicate",
                        $"Subagent target '{entry.Target.CanonicalKey}' resolves more than once.");
            }
            result.Add(AgentRunConfigSnapshot.Capture(entry, composition)
                ?? throw TargetError("subagent_target_invalid", "Subagent run configuration could not be snapshotted."));
        }
        return result.AsReadOnly();
    }

    internal static SubAgentActionDescriptor? ResolveExact(
        SubAgentTarget target,
        SubAgentDeclarationCatalog? catalog)
    {
        if (target is AllSubAgentTarget)
            return null;
        return AssertUnique(target, ResolveMatches(target, catalog));
    }

    internal static SubAgentRunConfig Merge(
        SubAgentRunConfig? shared,
        SubAgentRunConfig? exact,
        ProviderComposition? composition)
    {
        if (shared is null)
            return AgentRunConfigSnapshot.Capture(exact, composition) ?? new SubAgentRunConfig();
        var merged = AgentRunConfigSnapshot.Capture(shared, composition) ?? new SubAgentRunConfig();
        if (exact is null)
            return merged;

        merged.Target = exact.Target;
        merged.Harnesses.AddRange(exact.Harnesses.Select(static value => value.Capture()));
        merged.Middlewares.AddRange(exact.Middlewares.Select(static value => value.Capture()));
        if (exact.RuntimeMiddleware is { Count: > 0 } middleware)
            merged.RuntimeMiddleware = [.. merged.RuntimeMiddleware ?? [], .. middleware];
        merged.Evaluations = exact.Evaluations ?? merged.Evaluations;
        merged.ToolOutputs = ToolOutputSettings.Layer(merged.ToolOutputs, exact.ToolOutputs, "the shared sub-agent run config", "the exact sub-agent run config");
        merged.AllowUserQuestions = exact.AllowUserQuestions ?? merged.AllowUserQuestions;
        merged.EnableParentCommunication = exact.EnableParentCommunication ?? merged.EnableParentCommunication;
        if (!SubAgentRuntime.IsDefaultSecurity(exact.Security))
            merged.Security = exact.Security;
        merged.SystemInstructions = exact.SystemInstructions ?? merged.SystemInstructions;
        merged.Tools = exact.Tools ?? merged.Tools;
        merged.Context = exact.Context ?? merged.Context;
        merged.Workspace = exact.Workspace ?? merged.Workspace;
        merged.Streaming = exact.Streaming ?? merged.Streaming;
        merged.UploadStrategy = exact.UploadStrategy != UploadStrategy.Auto
            ? exact.UploadStrategy
            : merged.UploadStrategy;
        merged.Voice = VoiceSettings.Layer(merged.Voice, exact.Voice, "the shared sub-agent run config", "the exact sub-agent run config");
        merged.FeatureRunConfigs = exact.FeatureRunConfigs ?? merged.FeatureRunConfigs;
        merged.Compaction = CompactionSettings.Layer(merged.Compaction, exact.Compaction, "the shared sub-agent run config", "the exact sub-agent run config");
        merged.Goals = exact.Goals ?? merged.Goals;
        merged.Collapsing = CollapsingSettings.Layer(merged.Collapsing, exact.Collapsing, "the shared sub-agent run config", "the exact sub-agent run config");
        merged.ToolGraph = exact.ToolGraph ?? merged.ToolGraph;
        merged.StructuredOutput = exact.StructuredOutput ?? merged.StructuredOutput;
        merged.HandoffCompaction = exact.HandoffCompaction ?? merged.HandoffCompaction;
        merged.DescendantDefaults = MergeDescendantDefaults(
            merged.DescendantDefaults,
            exact.DescendantDefaults);
        merged.ClientInheritance = MergeInheritance(merged.ClientInheritance, exact.ClientInheritance);
        if (exact.ClientPropagation is not DirectSubAgentClientPropagation)
            merged.ClientPropagation = exact.ClientPropagation;
        merged.PropagationScopes.AddRange(exact.PropagationScopes.Select(static scope => scope with
        {
            Client = (ChatClientConfig)ProviderClientConfigSnapshot.Clone(scope.Client)
        }));
        merged.Clients = MergeClients(merged.Clients, exact.Clients);
        merged.HarnessOverrideLayers = AgentRunConfigSnapshot.CloneHarnessOverrideLayers(
            (merged.HarnessOverrideLayers ?? [])
            .Concat(exact.HarnessOverrideLayers ?? [])
            .ToList());
        return merged;
    }

    private static AgentClientInheritance MergeInheritance(
        AgentClientInheritance shared,
        AgentClientInheritance exact) => shared with
    {
        Chat = Choose(shared.Chat, exact.Chat),
        Realtime = Choose(shared.Realtime, exact.Realtime),
        ImageGeneration = Choose(shared.ImageGeneration, exact.ImageGeneration),
        Embeddings = Choose(shared.Embeddings, exact.Embeddings),
        TextToSpeech = Choose(shared.TextToSpeech, exact.TextToSpeech),
        SpeechToText = Choose(shared.SpeechToText, exact.SpeechToText),
        HostedFiles = Choose(shared.HostedFiles, exact.HostedFiles),
        VoiceActivityDetection = Choose(shared.VoiceActivityDetection, exact.VoiceActivityDetection),
        EndOfTurnDetection = Choose(shared.EndOfTurnDetection, exact.EndOfTurnDetection),
        Decision = Choose(shared.Decision, exact.Decision),
        ModelCatalog = Choose(shared.ModelCatalog, exact.ModelCatalog)
    };

    private static ClientFamilyInheritanceMode Choose(
        ClientFamilyInheritanceMode shared,
        ClientFamilyInheritanceMode exact) =>
        exact == ClientFamilyInheritanceMode.UseOwn ? exact : shared;

    private static SubAgentRunDefaults? MergeDescendantDefaults(
        SubAgentRunDefaults? shared,
        SubAgentRunDefaults? exact)
    {
        if (shared is null)
            return exact?.Snapshot();
        if (exact is null)
            return shared.Snapshot();
        var sharedSnapshot = shared.Snapshot();
        var exactSnapshot = exact.Snapshot();
        return new SubAgentRunDefaults
        {
            AllowUserQuestions = exactSnapshot.AllowUserQuestions || sharedSnapshot.AllowUserQuestions,
            Harnesses = sharedSnapshot.Harnesses.Select(static value => value.Capture())
                .Concat(exactSnapshot.Harnesses.Select(static value => value.Capture()))
                .ToList(),
            ToolOutputs = ToolOutputSettings.Layer(sharedSnapshot.ToolOutputs, exactSnapshot.ToolOutputs, "the shared sub-agent defaults", "the exact sub-agent defaults"),
            Context = exactSnapshot.Context ?? sharedSnapshot.Context,
            Collapsing = CollapsingSettings.Layer(sharedSnapshot.Collapsing, exactSnapshot.Collapsing, "the shared sub-agent defaults", "the exact sub-agent defaults"),
            ToolGraph = exactSnapshot.ToolGraph ?? sharedSnapshot.ToolGraph,
            Compaction = CompactionSettings.Layer(sharedSnapshot.Compaction, exactSnapshot.Compaction, "the shared sub-agent defaults", "the exact sub-agent defaults"),
            HandoffCompaction = exactSnapshot.HandoffCompaction ?? sharedSnapshot.HandoffCompaction,
            Security = SubAgentRuntime.IsDefaultSecurity(exactSnapshot.Security)
                ? sharedSnapshot.Security
                : exactSnapshot.Security
        };
    }

    private static AgentClientsConfig MergeClients(AgentClientsConfig shared, AgentClientsConfig exact)
    {
        var result = SubAgentClientSelections.CloneClients(shared);
        result.Transport = exact.Transport ?? shared.Transport;
        foreach (var family in Enum.GetValues<ProviderClientFamily>())
        {
            var overlay = exact.GetFamilyConfig(family);
            if (overlay is null)
                continue;
            var inherited = result.GetFamilyConfig(family);
            result.SetFamilyConfig(family, inherited is null
                ? ProviderClientConfigSnapshot.Clone(overlay)
                : EffectiveProviderClientConfigResolver.OverlayResolvedInheritance(inherited, overlay));
        }
        return result;
    }

    private static IReadOnlyList<SubAgentActionDescriptor> ResolveMatches(
        SubAgentTarget target,
        SubAgentDeclarationCatalog? catalog)
    {
        if (catalog is null)
            throw TargetError("subagent_target_catalog_required",
                "Exact subagent targets require an admitted declaration catalog.");
        var declarations = catalog.Declarations.Values;
        return target switch
        {
            AgentIdSubAgentTarget agent => declarations
                .Where(value => string.Equals(value.Definition.AgentId, agent.AgentId, StringComparison.Ordinal))
                .ToArray(),
            DeclaredSubAgentTarget declared => declarations
                .Where(value => value.DeclarationIdentity is { } identity &&
                    string.Equals(identity.OwnerHarnessIdentity, declared.OwnerHarnessIdentity, StringComparison.Ordinal) &&
                    string.Equals(identity.MemberName, declared.MemberName, StringComparison.Ordinal))
                .ToArray(),
            _ => throw TargetError("subagent_target_invalid", $"Unsupported subagent target '{target.GetType().Name}'.")
        };
    }

    private static SubAgentActionDescriptor AssertUnique(
        SubAgentTarget target,
        IReadOnlyList<SubAgentActionDescriptor> matches)
    {
        if (matches.Count == 0)
            throw TargetError("subagent_target_not_found",
                $"Subagent target '{target.CanonicalKey}' matched no direct-child declaration.");
        if (matches.Count > 1)
            throw TargetError("subagent_target_ambiguous",
                $"Subagent target '{target.CanonicalKey}' matched multiple declarations. " +
                "Use SubAgentTarget.Declared<T>(nameof(Member)). Candidates: " +
                string.Join(", ", matches.Select(static value =>
                    value.DeclarationIdentity?.OwnerHarnessIdentity + "." +
                    value.DeclarationIdentity?.MemberName)));
        return matches[0];
    }

    private static AgentRunConfigurationException TargetError(string code, string message) =>
        new(code, "subAgentRunConfigs", message);
}

/// <summary>Builds the one reserved closed <c>SubAgents</c> action function.</summary>
internal static class SubAgentsFunctionFactory
{
    /// <summary>The reserved model-facing function name.</summary>
    public const string FunctionName = "SubAgents";

    private static readonly string[] ReservedActions =
        ["continue", "list", "wait", "sendMessage", "cancel", "answer"];

    /// <summary>Creates exactly one function from all currently effective role descriptors.</summary>
    public static AIFunction Create(IReadOnlyList<SubAgentActionDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        var ordered = descriptors
            .OrderBy(static descriptor => descriptor.CapabilityId.Value, StringComparer.Ordinal)
            .ThenBy(static descriptor => descriptor.Action, StringComparer.Ordinal)
            .ToArray();
        Validate(ordered);
        var schema = ComposeSchema(ordered);
        var policies = new Dictionary<string, AIFunctionActionPolicy>(StringComparer.Ordinal);
        foreach (var descriptor in ordered)
        {
            policies.Add(descriptor.Action, new AIFunctionActionPolicy
            {
                InvocationModePolicy = descriptor.InvocationModePolicy,
                InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
                Permission = new AIFunctionPermissionDeclaration
                {
                    RequiresPermission = descriptor.RequiresPermission,
                    Authority = $"function/{FunctionName}/action/{Uri.EscapeDataString(descriptor.Action)}",
                    Source = PermissionDeclarationSource.ActionOverride
                }
            });
        }
        foreach (var action in ReservedActions)
        {
            policies.Add(action, new AIFunctionActionPolicy
            {
                InvocationModePolicy = action == "continue"
                    ? AgentInvocationModePolicy.ModelChoice
                    : AgentInvocationModePolicy.SynchronousOnly,
                InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
                Permission = new AIFunctionPermissionDeclaration
                {
                    RequiresPermission = action != "answer",
                    Authority = $"function/{FunctionName}/action/{Uri.EscapeDataString(action)}",
                    Source = PermissionDeclarationSource.ActionOverride
                }
            });
        }
        var contract = new AIFunctionOperationContract
        {
            ActionArgumentName = "request",
            Discriminator = "action",
            Actions = new ReadOnlyDictionary<string, AIFunctionActionPolicy>(policies)
        };
        var roles = ordered.ToDictionary(static descriptor => descriptor.Action, StringComparer.Ordinal);
        var composition = new VerifiedAIFunctionActionComposition(
            schema, contract, root => BindFinalBranch(root, roles));
        return HPDAIFunctionFactory.CreateComposedAction(
            (arguments, context, cancellationToken) =>
                SubAgentOperationDispatcher.DispatchAsync(roles, arguments, context, cancellationToken),
            composition,
            new HPDAIFunctionFactoryOptions
            {
                Name = FunctionName,
                Description = "Create and control durable subagents owned by this conversation.",
                FunctionPermission = new AIFunctionPermissionDeclaration
                {
                    RequiresPermission = true,
                    Authority = $"function/{FunctionName}",
                    Source = PermissionDeclarationSource.FunctionAttribute
                },
                InvocationModePolicy = AgentInvocationModePolicy.SynchronousOnly,
                InvocationModeHandling = AgentInvocationModeHandling.ToolBody,
                ResultType = typeof(SubAgentActionResult),
                AdditionalProperties = new Dictionary<string, object?>
                {
                    ["IsSubAgent"] = true,
                    ["ExecutionModel"] = "ThreadNative",
                    ["SubAgentActions"] = ordered
                }
            });
    }

    private static AIFunctionBindingResult BindFinalBranch(
        JsonElement root,
        IReadOnlyDictionary<string, SubAgentActionDescriptor> roles)
    {
        var actionJson = root.GetProperty("request");
        var action = actionJson.GetProperty("action").GetString()
            ?? throw new InvalidOperationException("SubAgents action discriminator is missing.");
        var branch = ProjectBranch(actionJson);
        if (roles.TryGetValue(action, out var role))
        {
            var bound = (role.BranchBinder ?? (json => SubAgentGeneratedBranchBinder.Bind(
                json, role.ContextPolicy == SubAgentContextPolicy.ModelChoice)))(branch);
            if (bound.Errors.Count > 0) return bound;
            return AIFunctionBindingResult.Success(new BoundSubAgentAction(action, bound.Value, branch), branch);
        }
        return AIFunctionBindingResult.Success(new BoundSubAgentAction(action, null, branch), branch);
    }

    internal static JsonElement ProjectBranch(JsonElement action)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in action.EnumerateObject())
            {
                if (!string.Equals(property.Name, "action", StringComparison.Ordinal) &&
                    !string.Equals(property.Name, "invocationMode", StringComparison.Ordinal))
                    property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void Validate(IReadOnlyList<SubAgentActionDescriptor> descriptors)
    {
        var owners = new Dictionary<string, CapabilityId>(StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Action);
            if (ReservedActions.Contains(descriptor.Action, StringComparer.Ordinal))
                throw new InvalidOperationException($"Subagent role '{descriptor.Action}' collides with a reserved framework action.");
            if (!owners.TryAdd(descriptor.Action, descriptor.CapabilityId))
                throw new InvalidOperationException(
                    $"Duplicate subagent action '{descriptor.Action}' is owned by '{owners[descriptor.Action]}' and '{descriptor.CapabilityId}'.");
        }
    }

    private static JsonElement ComposeSchema(IReadOnlyList<SubAgentActionDescriptor> descriptors)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WritePropertyName("properties"); writer.WriteStartObject();
            writer.WritePropertyName("request"); writer.WriteStartObject();
            writer.WritePropertyName("oneOf"); writer.WriteStartArray();
            foreach (var descriptor in descriptors)
                WriteRoleBranch(writer, descriptor);
            WriteControlBranch(writer, "continue", includeInput: true, includeMode: true);
            WriteControlBranch(writer, "list");
            WriteControlBranch(writer, "wait", wait: true);
            WriteControlBranch(writer, "sendMessage", includeInput: true);
            WriteControlBranch(writer, "cancel", cancel: true);
            WriteAnswerBranch(writer);
            writer.WriteEndArray(); writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WritePropertyName("required"); writer.WriteStartArray(); writer.WriteStringValue("request"); writer.WriteEndArray();
            writer.WriteBoolean("additionalProperties", false);
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteAnswerBranch(Utf8JsonWriter writer)
    {
        WriteBranchStart(writer, "answer", "Answer an outstanding Parent.ask request from a child. This resumes its existing execution.");
        WriteStringSchema(writer, "child", "Parent-local child ID.");
        WriteStringSchema(writer, "requestId", "The pending request ID.");
        WriteEnumSchema(writer, "outcome", "Answered", "Dismissed", "Discuss");
        writer.WritePropertyName("answers");
        using var document = JsonDocument.Parse("""
        {"type":"array","items":{"type":"object","properties":{
          "questionId":{"type":"string"},"selectedOptionIds":{"type":"array","items":{"type":"string"}},
          "customText":{"type":["string","null"]},"notes":{"type":["string","null"]}},
          "required":["questionId","selectedOptionIds"],"additionalProperties":false}}
        """);
        document.RootElement.WriteTo(writer);
        WriteBranchEnd(writer, "action", "child", "requestId", "outcome", "answers");
    }

    private static void WriteRoleBranch(Utf8JsonWriter writer, SubAgentActionDescriptor descriptor)
    {
        WriteBranchStart(writer, descriptor.Action, descriptor.Description);
        WriteStringSchema(writer, "input", "The complete task for the subagent.");
        if (descriptor.InvocationModePolicy == AgentInvocationModePolicy.ModelChoice)
            WriteEnumSchema(writer, "invocationMode", "synchronous", "background");
        if (descriptor.ContextPolicy == SubAgentContextPolicy.ModelChoice)
            WriteEnumSchema(writer, "context", "handoff", "fresh");
        WriteBranchEnd(writer, "action", "input");
    }

    private static void WriteControlBranch(
        Utf8JsonWriter writer, string action, bool includeInput = false, bool includeMode = false,
        bool wait = false, bool cancel = false)
    {
        WriteBranchStart(writer, action, null);
        if (action is not "list" and not "wait") WriteStringSchema(writer, "child", "A parent-local child identifier.");
        if (includeInput) WriteStringSchema(writer, "input", "The semantic input to deliver.");
        if (includeMode) WriteEnumSchema(writer, "invocationMode", "synchronous", "background");
        if (wait)
        {
            writer.WritePropertyName("children"); writer.WriteStartObject(); writer.WriteString("type", "array");
            writer.WritePropertyName("items"); writer.WriteStartObject(); writer.WriteString("type", "string"); writer.WriteEndObject(); writer.WriteEndObject();
            WriteEnumSchema(writer, "mode", "any", "all");
            writer.WritePropertyName("timeoutSeconds"); writer.WriteStartObject(); writer.WriteString("type", "integer"); writer.WriteNumber("minimum", 0); writer.WriteEndObject();
        }
        if (cancel) WriteStringSchema(writer, "reason", null);
        var required = new List<string> { "action" };
        if (action is not "list" and not "wait") required.Add("child");
        if (includeInput) required.Add("input");
        WriteBranchEnd(writer, required.ToArray());
    }

    private static void WriteBranchStart(Utf8JsonWriter writer, string action, string? description)
    {
        writer.WriteStartObject(); writer.WriteString("type", "object");
        writer.WritePropertyName("properties"); writer.WriteStartObject();
        writer.WritePropertyName("action"); writer.WriteStartObject(); writer.WriteString("type", "string");
        writer.WriteString("const", action); if (description is not null) writer.WriteString("description", description); writer.WriteEndObject();
    }

    private static void WriteBranchEnd(Utf8JsonWriter writer, params string[] required)
    {
        writer.WriteEndObject(); writer.WritePropertyName("required"); writer.WriteStartArray();
        foreach (var value in required) writer.WriteStringValue(value);
        writer.WriteEndArray(); writer.WriteBoolean("additionalProperties", false); writer.WriteEndObject();
    }

    private static void WriteStringSchema(Utf8JsonWriter writer, string name, string? description)
    {
        writer.WritePropertyName(name); writer.WriteStartObject(); writer.WriteString("type", "string");
        if (description is not null) writer.WriteString("description", description); writer.WriteEndObject();
    }

    private static void WriteEnumSchema(Utf8JsonWriter writer, string name, params string[] values)
    {
        writer.WritePropertyName(name); writer.WriteStartObject(); writer.WriteString("type", "string");
        writer.WritePropertyName("enum"); writer.WriteStartArray(); foreach (var value in values) writer.WriteStringValue(value);
        writer.WriteEndArray(); writer.WriteEndObject();
    }

}

internal sealed record BoundSubAgentAction(string Action, object? Value, JsonElement Branch);

/// <summary>Strongly typed admitted input for one generated subagent role branch.</summary>
internal sealed record BoundSubAgentStartAction(string Input, string? Context);

/// <summary>Native-AOT-safe binder used by generated subagent role descriptors.</summary>
public static class SubAgentGeneratedBranchBinder
{
    /// <summary>Binds one discriminator-free role projection exactly once after permission admission.</summary>
    public static AIFunctionBindingResult Bind(JsonElement json, bool allowContext)
    {
        if (allowContext)
            HPDGeneratedToolArgumentBinder.ValidateProperties(json, "", "input", "context");
        else
            HPDGeneratedToolArgumentBinder.ValidateProperties(json, "", "input");
        var input = HPDGeneratedToolArgumentBinder.BindString(
            HPDGeneratedToolArgumentBinder.GetRequiredProperty(json, "input", ""), "input");
        string? context = null;
        if (allowContext && HPDGeneratedToolArgumentBinder.TryGetOptionalProperty(json, "context", "", out var value))
            context = HPDGeneratedToolArgumentBinder.BindString(value, "context");
        return AIFunctionBindingResult.Success(new BoundSubAgentStartAction(input, context), json);
    }
}

/// <summary>Stable model-facing status returned by unified subagent operations.</summary>
public enum SubAgentOperationStatus { Running, Completed, Failed, Cancelled, Unavailable, StoppedWithoutResult, NeedsAttention }

/// <summary>Stable structured subagent operation error.</summary>
public sealed record SubAgentOperationError(string Code, string Message);

/// <summary>Closed structured result union returned by the unified <c>SubAgents</c> function.</summary>
[System.Text.Json.Serialization.JsonPolymorphic(TypeDiscriminatorPropertyName = "$result")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(SubAgentOperationResult), "operation")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(SubAgentListResult), "list")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(SubAgentWaitResult), "wait")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(SubAgentAnswerResult), "answer")]
public abstract record SubAgentActionResult;

public sealed record SubAgentAnswerResult(AgentRespondResult Response) : SubAgentActionResult;

/// <summary>Structured result returned by every unified subagent action.</summary>
public sealed record SubAgentOperationResult : SubAgentActionResult
{
    /// <summary>Gets the current operation status.</summary>
    public required SubAgentOperationStatus Status { get; init; }
    /// <summary>Gets the parent-local child identifier, when registration succeeded.</summary>
    public string? Child { get; init; }
    /// <summary>Gets the semantic invocation identifier.</summary>
    public string? InvocationId { get; init; }
    /// <summary>Gets the exclusive child execution identifier.</summary>
    public string? ThreadExecutionId { get; init; }
    /// <summary>Gets the background operation identifier.</summary>
    public string? OperationId { get; init; }
    /// <summary>Gets the explicitly submitted report, if any, for this execution.</summary>
    public string? Output { get; init; }
    public IReadOnlyList<SubAgentPendingQuestion> Questions { get; init; } = [];
    /// <summary>Gets a stable actionable error.</summary>
    public SubAgentOperationError? Error { get; init; }
}

/// <summary>One bounded child summary returned by the <c>list</c> action.</summary>
public sealed record SubAgentListItem(
    string Child,
    string Role,
    DateTimeOffset CreatedAt,
    ThreadActivity? Activity);

/// <summary>Structured result returned by the <c>list</c> action.</summary>
public sealed record SubAgentListResult(IReadOnlyList<SubAgentListItem> Children) : SubAgentActionResult;

/// <summary>One exact execution observed by the <c>wait</c> action.</summary>
public sealed record SubAgentWaitItem(string Child, string? ThreadExecutionId, string Status)
{
    public IReadOnlyList<SubAgentPendingQuestion> Questions { get; init; } = [];
}

/// <summary>Structured observational result returned by the <c>wait</c> action.</summary>
public sealed record SubAgentWaitResult(
    bool TimedOut,
    IReadOnlyList<SubAgentWaitItem> Children) : SubAgentActionResult;

internal static class SubAgentOperationDispatcher
{
    internal static Task<object?> DispatchAsync(
        IReadOnlyDictionary<string, SubAgentActionDescriptor> roles,
        AIFunctionArguments arguments,
        FunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var validated = context.InvocationMode?.ValidatedAction
            ?? throw new InvalidOperationException("SubAgents requires one validated action.");
        var bound = arguments.GetBoundArguments<BoundSubAgentAction>();
        if (!string.Equals(bound.Action, validated.Action, StringComparison.Ordinal))
            throw new InvalidOperationException("SubAgents bound action does not match admitted action authority.");
        return roles.TryGetValue(bound.Action, out var descriptor)
            ? DispatchStartAsync(descriptor, (BoundSubAgentStartAction)bound.Value!, context, cancellationToken)
            : DispatchControlAsync(bound.Action, bound.Branch, context, cancellationToken);
    }

    private static async Task<object?> DispatchStartAsync(
        SubAgentActionDescriptor descriptor,
        BoundSubAgentStartAction branch,
        FunctionExecutionContext context,
        CancellationToken cancellationToken)
    {
        var input = branch.Input;
        SubAgentContext? requestedContext = branch.Context is null
            ? null
            : Enum.Parse<SubAgentContext>(branch.Context, ignoreCase: true);
        var result = await SubAgentRuntime.InvokeAsync(new SubAgentRuntime.SubAgentInvocationRequest
        {
            Definition = descriptor.Definition,
            Input = input,
            ParentContext = context,
            RequestedMode = context.InvocationMode?.RequestedMode,
            RequestedContext = requestedContext,
            CapabilityId = descriptor.CapabilityId
        }, cancellationToken).ConfigureAwait(false);
        return result.ToToolResult();
    }

    private static Task<object?> DispatchControlAsync(
        string action,
        JsonElement branch,
        FunctionExecutionContext context,
        CancellationToken cancellationToken) =>
        SubAgentRuntime.ControlAsync(action, branch, context, cancellationToken);

}
