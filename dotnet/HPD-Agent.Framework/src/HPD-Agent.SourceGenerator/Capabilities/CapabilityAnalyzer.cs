using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HPD.Agent.SourceGenerator.Contracts;

namespace HPD.Agent.SourceGenerator.Capabilities;

// ========== Workflow Diagnostics ==========
// These diagnostics are specific to [Workflow] capability analysis

/// <summary>
/// Result of capability analysis containing the capability (if valid) and any diagnostics.
/// </summary>
internal readonly struct CapabilityAnalysisResult
{
    public ICapability? Capability { get; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public CapabilityAnalysisResult(ICapability? capability, IReadOnlyList<Diagnostic>? diagnostics = null)
    {
        Capability = capability;
        Diagnostics = diagnostics ?? System.Array.Empty<Diagnostic>();
    }

    public static CapabilityAnalysisResult None => new(null);
    public static CapabilityAnalysisResult Success(ICapability capability) => new(capability);
    public static CapabilityAnalysisResult WithDiagnostic(Diagnostic diagnostic) => new(null, new[] { diagnostic });
    public static CapabilityAnalysisResult WithDiagnostics(ICapability? capability, params Diagnostic[] diagnostics) => new(capability, diagnostics);
}

internal static class WorkflowDiagnostics
{
    private const string Category = "HPDAgent.SourceGenerator";

    public static readonly DiagnosticDescriptor InvalidReturnType = new(
        "HPDAG0201", "Invalid Workflow return type",
        "[Workflow] method '{0}' must return GraphBuilder, GraphConfig, or WorkflowRef, or a Task of one, but returns '{1}'",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ConflictingAttributes = new(
        "HPDAG0202", "Conflicting capability attributes",
        "[Workflow] method '{0}' cannot be combined with [{1}]. Use only one capability attribute per method.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MissingDescription = new(
        "HPDAG0203", "Missing Workflow description",
        "[Workflow] method '{0}' has no description. Consider adding one to help the model understand when to use this workflow.",
        Category, DiagnosticSeverity.Warning, true);

    public static readonly DiagnosticDescriptor HasParameters = new(
        "HPDAG0204", "Workflow method must not have parameters",
        "[Workflow] method '{0}' has parameters, which are not supported. The workflow receives the tool call's input.",
        Category, DiagnosticSeverity.Error, true);
}

/// <summary>
/// Unified analyzer for all capability types (Functions, Skills, SubAgents, Workflows).
/// Provides attribute-based dispatch to the appropriate capability analyzer.
/// This replaces the fragmented analysis approach (inline functions, SkillAnalyzer, SubAgentAnalyzer).
/// </summary>
internal static class CapabilityAnalyzer
{
    /// <summary>
    /// Analyzes a method and returns the appropriate ICapability implementation
    /// based on which attribute it has ([AIFunction], [Skill], [SubAgent], or [Workflow]).
    ///
    /// This is the single entry point for all capability analysis, enabling polymorphic processing.
    /// </summary>
    /// <param name="method">The method declaration to analyze</param>
    /// <param name="semanticModel">The semantic model for symbol resolution</param>
    /// <param name="context">The generator syntax context (not used for diagnostics - use out parameter)</param>
    /// <param name="className">The name of the containing class</param>
    /// <param name="namespaceName">The namespace of the containing class</param>
    /// <returns>An ICapability instance, or null if the method is not a valid capability</returns>
    public static ICapability? AnalyzeMethod(
        MethodDeclarationSyntax method,
        SemanticModel semanticModel,
        GeneratorSyntaxContext context,
        string className,
        string namespaceName)
    {
        // Call the overload with diagnostics out parameter, but discard the diagnostics.
        return AnalyzeMethod(method, semanticModel, context, className, namespaceName, out _);
    }

    /// <summary>
    /// Analyzes a method and returns the appropriate ICapability implementation,
    /// also outputting any diagnostics generated during analysis.
    /// </summary>
    public static ICapability? AnalyzeMethod(
        MethodDeclarationSyntax method,
        SemanticModel semanticModel,
        GeneratorSyntaxContext context,
        string className,
        string namespaceName,
        out List<Diagnostic> diagnostics)
    {
        diagnostics = new List<Diagnostic>();

        var attrs = method.AttributeLists
            .SelectMany(al => al.Attributes)
            .ToList();

        // Generated registrations call capability members directly. Report an actionable skill
        // diagnostic instead of silently dropping an inaccessible declaration.
        if (!method.Modifiers.Any(SyntaxKind.PublicKeyword))
        {
            if (HasAttribute(attrs, "Skill"))
            {
                diagnostics.Add(Diagnostic.Create(
                    SkillDiagnostics.InaccessibleMember,
                    method.Identifier.GetLocation(),
                    method.Identifier.ValueText));
            }
            return null;
        }

        // Dispatch based on attribute type (priority order: Skill > SubAgent > AIFunction)
        // This order matters because a method could theoretically have multiple attributes

        // 1. Check for [Skill] attribute
        if (HasAttribute(attrs, "Skill"))
        {
            return AnalyzeSkillCapability(method, attrs, semanticModel, context, className, namespaceName, diagnostics);
        }

        // 2. Check for [SubAgent] attribute
        if (HasAttribute(attrs, "SubAgent"))
        {
            return AnalyzeSubAgentCapability(method, attrs, semanticModel, context, className, namespaceName, diagnostics);
        }

        // 3. Check for [Workflow] attribute
        if (HasAttribute(attrs, "Workflow"))
        {
            // Check for conflicting attributes (HPDAG0202)
            var conflictingAttr = GetConflictingCapabilityAttribute(attrs, "Workflow");
            if (conflictingAttr != null)
            {
                diagnostics.Add(Diagnostic.Create(
                    WorkflowDiagnostics.ConflictingAttributes,
                    method.Identifier.GetLocation(),
                    method.Identifier.ValueText,
                    conflictingAttr));
                return null;
            }

            return AnalyzeWorkflowCapability(method, attrs, semanticModel, className, namespaceName, diagnostics);
        }

        // 4. Check for [McpServer] attribute
        if (HasAttribute(attrs, "McpServer"))
        {
            // Check for conflicting attributes (HPDAG0302)
            var conflictingAttr = GetConflictingCapabilityAttribute(attrs, "McpServer");
            if (conflictingAttr != null)
            {
                diagnostics.Add(Diagnostic.Create(
                    MCPServerDiagnostics.ConflictingAttributes,
                    method.Identifier.GetLocation(),
                    method.Identifier.ValueText,
                    conflictingAttr));
                return null;
            }

            return AnalyzeMCPServerCapability(method, attrs, semanticModel, className, namespaceName, diagnostics);
        }

        // 5. Check for [OpenApi] attribute
        if (HasAttribute(attrs, "OpenApi"))
        {
            // Check for conflicting attributes (HPDAG0402)
            var conflictingAttr = GetConflictingCapabilityAttribute(attrs, "OpenApi");
            if (conflictingAttr != null)
            {
                diagnostics.Add(Diagnostic.Create(
                    OpenApiDiagnostics.ConflictingAttributes,
                    method.Identifier.GetLocation(),
                    method.Identifier.ValueText,
                    conflictingAttr));
                return null;
            }

            return AnalyzeOpenApiCapability(method, attrs, semanticModel, className, namespaceName, diagnostics);
        }

        // 6. Check for [AIFunction] attribute
        if (HasAttribute(attrs, "AIFunction"))
        {
            return AnalyzeFunctionCapability(method, attrs, semanticModel, context, className, namespaceName, diagnostics);
        }

        // Not a capability
        return null;
    }

    // ========== Skill Analysis ==========

    /// <summary>
    /// Analyzes a method with [Skill] attribute and creates a SkillCapability.
    /// Phase 5: Full implementation migrated from SkillAnalyzer.AnalyzeSkill().
    /// </summary>
    private static SkillCapability? AnalyzeSkillCapability(
        MethodDeclarationSyntax method,
        List<AttributeSyntax> attrs,
        SemanticModel semanticModel,
        GeneratorSyntaxContext context,
        string className,
        string namespaceName,
        List<Diagnostic> diagnostics)
    {
        // Validate return type is Skill
        var returnType = semanticModel.GetTypeInfo(method.ReturnType).Type;
        if (returnType == null || returnType.Name != "Skill")
        {
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.ReflectionDeclarationRejected,
                method.ReturnType.GetLocation(),
                method.Identifier.ValueText));
            return null;
        }

        var methodName = method.Identifier.ValueText;
        System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] Analyzing Skill method: {methodName}");

        // Find the well-known Skill.Create() invocation in the method body.
        var invocation = method.Body?.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .FirstOrDefault(inv => IsSkillCreate(inv, semanticModel));

        if (invocation == null)
        {
            // Check arrow expression body: => Skill.Create(...)
            invocation = method.ExpressionBody?.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .FirstOrDefault(inv => IsSkillCreate(inv, semanticModel));
        }

        if (invocation == null)
        {
            System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] No Skill.Create() found in {methodName}");
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.ReflectionDeclarationRejected,
                method.Identifier.GetLocation(),
                methodName));
            return null;
        }

        System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] Found Skill.Create() in {methodName}");

        var arguments = invocation.ArgumentList.Arguments;

        if (arguments.Count < 3)
        {
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.MissingInstructions,
                invocation.GetLocation(),
                methodName));
            return null;
        }

        // Extract required positional arguments (name, description)
        var name = ExtractStringLiteral(arguments[0].Expression, semanticModel);
        var description = ExtractStringLiteral(arguments[1].Expression, semanticModel);

        // Build a dictionary of named arguments for easy lookup
        var namedArgs = arguments
            .Where(a => a.NameColon != null)
            .ToDictionary(
                a => a.NameColon!.Name.Identifier.ValueText,
                a => a);

        var instructionArgument = namedArgs.TryGetValue("instructions", out var namedInstructions)
            ? namedInstructions
            : arguments[2];
        var instructionType = semanticModel.GetTypeInfo(instructionArgument.Expression).ConvertedType;
        if (instructionType is null || instructionType.Name != "SkillInstructionProvider")
        {
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.InvalidInstructionProvider,
                instructionArgument.GetLocation(),
                methodName));
            return null;
        }

        // Check for [AIDescription] attribute override (supports dynamic descriptions like Functions)
        var attributeDescription = GetDescription(attrs);
        if (!string.IsNullOrWhiteSpace(attributeDescription))
        {
            description = attributeDescription;
        }

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(description))
        {
            diagnostics.Add(Diagnostic.Create(
                string.IsNullOrWhiteSpace(description)
                    ? SkillDiagnostics.InvalidDescription
                    : SkillDiagnostics.UnsupportedMetadata,
                invocation.GetLocation(),
                methodName));
            return null;
        }

        if (!IsValidModelName(name))
        {
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.InvalidName,
                invocation.GetLocation(),
                name));
            return null;
        }

        // Extract symbol-analyzable function references from the capabilities argument.
        var references = new List<ReferenceInfo>();
        var capabilitiesArg = namedArgs.TryGetValue("capabilities", out var namedCapabilities)
            ? namedCapabilities
            : arguments.Count > 3 ? arguments[3] : null;
        if (capabilitiesArg is not null)
        {
            var childNames = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var capabilityInvocation in capabilitiesArg.Expression
                .DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                if (semanticModel.GetSymbolInfo(capabilityInvocation).Symbol is IMethodSymbol capabilitySymbol &&
                    capabilitySymbol.ContainingType.Name == "SkillCapabilities" &&
                    capabilitySymbol.Name is "Resource" or "Script")
                {
                    var capabilityArguments = capabilityInvocation.ArgumentList.Arguments;
                    var capabilityName = capabilityArguments.Count > 0
                        ? ExtractStringLiteral(capabilityArguments[0].Expression, semanticModel)
                        : null;
                    var capabilityDescription = capabilityArguments.Count > 1
                        ? ExtractStringLiteral(capabilityArguments[1].Expression, semanticModel)
                        : null;
                    if (string.IsNullOrWhiteSpace(capabilityDescription))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            capabilitySymbol.Name == "Resource"
                                ? SkillDiagnostics.ResourceMissingDescription
                                : SkillDiagnostics.ScriptMissingDescription,
                            capabilityInvocation.GetLocation(),
                            capabilityName ?? capabilitySymbol.Name));
                    }
                    if (!string.IsNullOrWhiteSpace(capabilityName) && !childNames.Add(capabilityName!))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            SkillDiagnostics.DuplicateChildName,
                            capabilityInvocation.GetLocation(),
                            methodName,
                            capabilityName));
                    }
                }

                var reference = AnalyzeSkillFunctionReference(
                    capabilityInvocation,
                    semanticModel,
                    methodName,
                    diagnostics);
                if (reference is not null)
                {
                    if (!childNames.Add(reference.FullName.Split('.').Last()))
                    {
                        diagnostics.Add(Diagnostic.Create(
                            SkillDiagnostics.DuplicateChildName,
                            capabilityInvocation.GetLocation(),
                            methodName,
                            reference.FullName.Split('.').Last()));
                    }
                    references.Add(reference);
                }
            }
        }

        // Extract conditional and context metadata (same as Functions)
        var conditionalExpression = GetConditionalExpression(attrs);
        var contextTypeName = GetMetadataTypeName(method, semanticModel);
        var requiresPermission = HasFrameworkPermission(method, semanticModel);
        DiagnoseUnsupportedPermissionCustomization(method, semanticModel, diagnostics);

        System.Diagnostics.Debug.WriteLine($"[AnalyzeSkillCapability] Skill={name}, Description={description}");
        System.Diagnostics.Debug.WriteLine($"[AnalyzeSkillCapability] ContextTypeName={contextTypeName ?? "NULL"}");
        System.Diagnostics.Debug.WriteLine($"[AnalyzeSkillCapability] HasDynamicDescription={description?.Contains("{metadata.") == true}");

        return new SkillCapability
        {
            Name = name!,
            MethodName = methodName,
            MethodIsStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword),
            Description = description!,
            ParentToolHarnessName = className,
            ParentNamespace = namespaceName,
            UnresolvedReferences = references,
            RequiresPermission = requiresPermission,

            // Context and conditionals (feature parity with Functions!)
            ContextTypeName = contextTypeName,
            ConditionalExpression = conditionalExpression,

            // Note: ResolvedFunctionReferences and ResolvedToolHarnessTypes will be populated
            // during the resolution phase in HPDToolSourceGenerator
        };
    }

    // ========== SubAgent Analysis ==========

    /// <summary>
    /// Analyzes a method with [SubAgent] attribute and creates a SubAgentCapability.
    /// For Phase 1, delegates to existing SubAgentAnalyzer for full analysis.
    /// Full migration will happen in Phase 2-3.
    /// </summary>
    private static SubAgentCapability? AnalyzeSubAgentCapability(
        MethodDeclarationSyntax method,
        List<AttributeSyntax> attrs,
        SemanticModel semanticModel,
        GeneratorSyntaxContext context,
        string className,
        string namespaceName,
        List<Diagnostic> diagnostics)
    {
        DiagnoseUnsupportedPermissionCustomization(method, semanticModel, diagnostics);
        // Validate return type is SubAgent
        var returnType = semanticModel.GetTypeInfo(method.ReturnType).Type;
        if (returnType == null || returnType.Name != "SubAgent")
        {
            // Invalid sub-agent method - skip
            return null;
        }

        var methodName = method.Identifier.ValueText;
        var isStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword);

        // Extract metadata from SubAgent.FromConfig/FromAgentId calls in method body
        var (name, description) = ExtractSubAgentMetadata(method, semanticModel);

        if (string.IsNullOrWhiteSpace(name))
        {
            System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] Could not extract sub-agent name from {methodName}");
            return null;
        }

        // Extract conditional and context metadata (same as Functions and Skills)
        var conditionalExpression = GetConditionalExpression(attrs);
        var contextTypeName = GetMetadataTypeName(method, semanticModel);

        // SubAgents default to requiring permission (true), but can be overridden
        // If [RequiresPermission] is NOT present, default is true (for safety)
        // If [RequiresPermission] IS present, it's explicitly true
        // To disable permission requirement, we'd need a different mechanism (future enhancement)
        var requiresPermission = true;  // SubAgents always require permission by default

        var subAgentCapability = new SubAgentCapability
        {
            Name = name!,
            MethodName = methodName,
            SubAgentName = name!,
            Description = description ?? GetDescription(attrs) ?? $"Sub-agent: {name}",
            ParentToolHarnessName = className,
            ParentNamespace = namespaceName,
            IsStatic = isStatic,
            RequiresPermission = requiresPermission,

            // Context and conditionals (feature parity with Functions and Skills!)
            ContextTypeName = contextTypeName,
            ConditionalExpression = conditionalExpression,
        };

        return subAgentCapability;
    }

    /// <summary>
    /// Extracts sub-agent name and description from method body.
    /// Looks for SubAgent.FromConfig(), FromParent(), or FromAgentId() calls.
    /// </summary>
    private static (string? name, string? description) ExtractSubAgentMetadata(
        MethodDeclarationSyntax method,
        SemanticModel semanticModel)
    {
        string? name = null;
        string? description = null;

        // Find all invocation expressions in the method body
        var invocations = method.DescendantNodes().OfType<InvocationExpressionSyntax>();

        foreach (var invocation in invocations)
        {
            // Check if this is a SubAgent factory call.
            if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                var methodSymbol = semanticModel.GetSymbolInfo(memberAccess).Symbol as IMethodSymbol;

                if (methodSymbol?.ContainingType?.Name == "SubAgent")
                {
                    var methodNameStr = methodSymbol.Name;
                    if (methodNameStr != "FromConfig" &&
                        methodNameStr != "FromParent" &&
                        methodNameStr != "FromAgentId")
                        continue;

                    // Every durable factory starts with agentId, followed by the model-facing
                    // name and description. Resolve named arguments as well as positional calls.
                    if (invocation.ArgumentList?.Arguments.Count >= 3)
                    {
                        var arguments = invocation.ArgumentList.Arguments;
                        var nameArg = arguments.FirstOrDefault(argument =>
                            argument.NameColon?.Name.Identifier.ValueText == "name") ?? arguments[1];
                        if (nameArg.Expression is LiteralExpressionSyntax nameLiteral)
                        {
                            name = nameLiteral.Token.ValueText;
                        }

                        var descArg = arguments.FirstOrDefault(argument =>
                            argument.NameColon?.Name.Identifier.ValueText == "description") ?? arguments[2];
                        if (descArg.Expression is LiteralExpressionSyntax descLiteral)
                        {
                            description = descLiteral.Token.ValueText;
                        }
                    }

                    // Found the factory call, we're done
                    break;
                }
            }
        }

        return (name, description);
    }

    // ========== Workflow Analysis ==========

    /// <summary>
    /// Analyzes a method with [Workflow] attribute and creates a WorkflowCapability.
    /// The method must return AgentWorkflowInstance or Task&lt;AgentWorkflowInstance&gt;.
    /// </summary>
    private static WorkflowCapability? AnalyzeWorkflowCapability(
        MethodDeclarationSyntax method,
        List<AttributeSyntax> attrs,
        SemanticModel semanticModel,
        string className,
        string namespaceName,
        List<Diagnostic> diagnostics)
    {
        DiagnoseUnsupportedPermissionCustomization(method, semanticModel, diagnostics);
        // Validate return type is AgentWorkflowInstance or Task<AgentWorkflowInstance>
        var returnType = semanticModel.GetTypeInfo(method.ReturnType).Type;
        if (returnType == null)
        {
            return null;
        }

        bool isAsync = false;
        string? workflowTypeName = null;
        var declared = returnType;
        if (returnType.Name == "Task" && returnType is INamedTypeSymbol wrapped && wrapped.TypeArguments.Length == 1)
        {
            isAsync = true;
            declared = wrapped.TypeArguments[0];
        }

        if (IsWorkflowDefinition(declared.Name))
            workflowTypeName = declared.Name;

        if (workflowTypeName == null)
        {
            // Report HPDAG0201: Invalid return type
            diagnostics.Add(Diagnostic.Create(
                WorkflowDiagnostics.InvalidReturnType,
                method.ReturnType.GetLocation(),
                method.Identifier.ValueText,
                returnType.ToDisplayString()));
            return null;
        }

        // Validate no parameters — generator always calls method with no args
        if (method.ParameterList.Parameters.Count > 0)
        {
            diagnostics.Add(Diagnostic.Create(
                WorkflowDiagnostics.HasParameters,
                method.ParameterList.GetLocation(),
                method.Identifier.ValueText));
            return null;
        }

        var methodName = method.Identifier.ValueText;
        var isStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword);

        // Extract attribute properties
        var multiAgentAttr = attrs.FirstOrDefault(a => a.Name.ToString().Contains("Workflow"));
        string? description = null;
        string? customName = null;
        int timeoutSeconds = 0;
        string invocationModePolicy = "SynchronousOnly";

        if (multiAgentAttr?.ArgumentList != null)
        {
            var arguments = multiAgentAttr.ArgumentList.Arguments;

            // First positional argument is description
            if (arguments.Count > 0 && arguments[0].NameEquals == null)
            {
                // Use ExtractStringLiteral to handle literals, concatenation, and const expressions
                description = ExtractStringLiteral(arguments[0].Expression, semanticModel);
            }

            // Check for named arguments
            foreach (var arg in arguments)
            {
                if (arg.NameEquals != null)
                {
                    var propName = arg.NameEquals.Name.Identifier.ValueText;
                    switch (propName)
                    {
                        case "Description":
                            description = ExtractStringLiteral(arg.Expression, semanticModel);
                            break;
                        case "Name":
                            customName = ExtractStringLiteral(arg.Expression, semanticModel);
                            break;
                        case "TimeoutSeconds":
                            if (arg.Expression is LiteralExpressionSyntax timeoutLit && int.TryParse(timeoutLit.Token.ValueText, out var timeout))
                                timeoutSeconds = timeout;
                            break;
                        case "InvocationModePolicy":
                            invocationModePolicy = ExtractEnumMemberName(arg.Expression) ?? invocationModePolicy;
                            break;
                    }
                }
            }
        }

        // Fall back to [AIDescription] attribute if no description in [Workflow]
        if (string.IsNullOrWhiteSpace(description))
        {
            description = GetDescription(attrs);
        }

        // Report HPDAG0203: Missing description warning
        if (string.IsNullOrWhiteSpace(description))
        {
            diagnostics.Add(Diagnostic.Create(
                WorkflowDiagnostics.MissingDescription,
                method.Identifier.GetLocation(),
                methodName));
        }
        if (timeoutSeconds <= 0)
        {
            diagnostics.Add(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "HPDHIN008",
                    "Invalid workflow timeout",
                    "Workflow '{0}' must declare a positive timeout.",
                    "HPD.Inheritance",
                    DiagnosticSeverity.Error,
                    isEnabledByDefault: true),
                method.Identifier.GetLocation(),
                methodName));
            return null;
        }

        // Extract conditional and context metadata (same as other capabilities)
        var conditionalExpression = GetConditionalExpression(attrs);
        var contextTypeName = GetMetadataTypeName(method, semanticModel);
        var requiresPermission = true; // Workflows require permission by default

        System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] Analyzed Workflow: {methodName}, Description={description}, IsAsync={isAsync}");

        return new WorkflowCapability
        {
            Name = customName ?? methodName,
            MethodName = methodName,
            Description = description ?? $"Execute {methodName} workflow",
            ParentToolHarnessName = className,
            ParentNamespace = namespaceName,
            IsStatic = isStatic,
            IsAsync = isAsync,
            TimeoutSeconds = timeoutSeconds,
            InvocationModePolicy = invocationModePolicy,
            RequiresPermission = requiresPermission,

            // Context and conditionals (feature parity!)
            ContextTypeName = contextTypeName,
            ConditionalExpression = conditionalExpression,
        };
    }

    private static string? ExtractEnumMemberName(ExpressionSyntax expression)
    {
        var text = expression.ToString();
        var memberName = text.Split('.').LastOrDefault();
        return memberName is "SynchronousOnly" or "BackgroundOnly" or "ModelChoice"
            ? memberName
            : null;
    }

    // ========== MCPServer Analysis ==========

    /// <summary>
    /// Analyzes a method with [McpServer] attribute and creates an MCPServerCapability.
    /// The method must return McpServerConfig or McpServerConfig?.
    /// </summary>
    private static MCPServerCapability? AnalyzeMCPServerCapability(
        MethodDeclarationSyntax method,
        List<AttributeSyntax> attrs,
        SemanticModel semanticModel,
        string className,
        string namespaceName,
        List<Diagnostic> diagnostics)
    {
        // Validate return type is McpServerConfig or McpServerConfig? (nullable)
        var returnType = semanticModel.GetTypeInfo(method.ReturnType).Type;
        if (returnType == null)
            return null;

        // Handle nullable: McpServerConfig? unwraps to McpServerConfig
        var actualType = returnType;
        if (returnType is INamedTypeSymbol namedType &&
            namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            namedType.TypeArguments.Length == 1)
        {
            actualType = namedType.TypeArguments[0];
        }
        // Also handle nullable reference type annotation (McpServerConfig?)
        if (returnType.NullableAnnotation == NullableAnnotation.Annotated && returnType is INamedTypeSymbol annotatedType)
        {
            actualType = annotatedType;
        }

        if (actualType.Name != "McpServerConfig")
        {
            // Report HPDAG0301: Invalid return type
            diagnostics.Add(Diagnostic.Create(
                MCPServerDiagnostics.InvalidReturnType,
                method.ReturnType.GetLocation(),
                method.Identifier.ValueText,
                returnType.ToDisplayString()));
            return null;
        }

        var methodName = method.Identifier.ValueText;
        var isStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword);

        // Extract attribute properties
        var mcpAttr = attrs.FirstOrDefault(a => a.Name.ToString().Contains("McpServer"));
        string? serverName = null;
        string? customName = null;
        string? description = null;
        string? fromManifest = null;
        bool collapseWithinToolHarness = false;

        if (mcpAttr?.ArgumentList != null)
        {
            var arguments = mcpAttr.ArgumentList.Arguments;

            // First positional argument is serverName (constructor parameter)
            if (arguments.Count > 0 && arguments[0].NameEquals == null && arguments[0].NameColon == null)
            {
                serverName = ExtractStringLiteral(arguments[0].Expression, semanticModel);
            }

            // Check for named arguments
            foreach (var arg in arguments)
            {
                if (arg.NameEquals != null)
                {
                    var propName = arg.NameEquals.Name.Identifier.ValueText;
                    switch (propName)
                    {
                        case "Name":
                            customName = ExtractStringLiteral(arg.Expression, semanticModel);
                            break;
                        case "Description":
                            description = ExtractStringLiteral(arg.Expression, semanticModel);
                            break;
                        case "FromManifest":
                            fromManifest = ExtractStringLiteral(arg.Expression, semanticModel);
                            break;
                        case "CollapseWithinToolHarness":
                            if (arg.Expression is LiteralExpressionSyntax collapseLit)
                                collapseWithinToolHarness = collapseLit.IsKind(SyntaxKind.TrueLiteralExpression);
                            break;
                    }
                }
            }
        }

        // Fall back to [AIDescription] attribute if no description in [McpServer]
        if (string.IsNullOrWhiteSpace(description))
        {
            description = GetDescription(attrs);
        }

        // Effective name: customName > methodName
        var effectiveName = customName ?? methodName;

        // Extract conditional and context metadata
        var conditionalExpression = GetConditionalExpression(attrs);
        var contextTypeName = GetMetadataTypeName(method, semanticModel);

        var permissionAttribute = semanticModel.GetDeclaredSymbol(method)?.GetAttributes()
            .FirstOrDefault(IsFrameworkRequiresPermissionAttribute);
        if (!ValidatePermissionAttribute(
                permissionAttribute,
                semanticModel.Compilation,
                diagnostics,
                method.GetLocation()))
            return null;
        McpPermissionInfo? permission = permissionAttribute is null
            ? null
            : new(
                GetNamedString(permissionAttribute, "PermissionAuthority"),
                GetNamedTypeId(permissionAttribute, "PermissionPolicy"));

        System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] Analyzed MCPServer: {methodName}, Name={effectiveName}, FromManifest={fromManifest}, CollapseWithinToolHarness={collapseWithinToolHarness}");

        return new MCPServerCapability
        {
            Name = effectiveName,
            MethodName = methodName,
            Description = description ?? string.Empty,
            ParentToolHarnessName = className,
            ParentNamespace = namespaceName,
            IsStatic = isStatic,
            FromManifest = fromManifest,
            ManifestServerName = serverName,
            CollapseWithinToolHarness = collapseWithinToolHarness,
            Permission = permission,

            // Context and conditionals (feature parity!)
            ContextTypeName = contextTypeName,
            ConditionalExpression = conditionalExpression,
        };
    }

    // ========== OpenApi Analysis ==========

    /// <summary>
    /// Analyzes a method with [OpenApi] attribute and creates an OpenApiCapability.
    /// The method must return OpenApiConfig (from HPD-Agent.OpenApi) and be parameterless.
    /// ISecretResolver is available via constructor injection — HPDAG0403 guards method parameters.
    /// </summary>
    private static OpenApiCapability? AnalyzeOpenApiCapability(
        MethodDeclarationSyntax method,
        List<AttributeSyntax> attrs,
        SemanticModel semanticModel,
        string className,
        string namespaceName,
        List<Diagnostic> diagnostics)
    {
        // Validate return type is OpenApiConfig
        var returnType = semanticModel.GetTypeInfo(method.ReturnType).Type;
        if (returnType == null || returnType.Name != "OpenApiConfig")
        {
            diagnostics.Add(Diagnostic.Create(
                OpenApiDiagnostics.InvalidReturnType,
                method.ReturnType.GetLocation(),
                method.Identifier.ValueText,
                returnType?.ToDisplayString() ?? "unknown"));
            return null;
        }

        // Validate method is parameterless (HPDAG0403)
        if (method.ParameterList.Parameters.Count > 0)
        {
            diagnostics.Add(Diagnostic.Create(
                OpenApiDiagnostics.MethodMustBeParameterless,
                method.ParameterList.GetLocation(),
                method.Identifier.ValueText));
            return null;
        }

        var methodName = method.Identifier.ValueText;
        var isStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword);

        // Extract [OpenApi] attribute properties
        var openApiAttr = attrs.FirstOrDefault(a => a.Name.ToString().Contains("OpenApi"));
        string? prefix = null;

        if (openApiAttr?.ArgumentList != null)
        {
            foreach (var arg in openApiAttr.ArgumentList.Arguments)
            {
                if (arg.NameEquals != null)
                {
                    var propName = arg.NameEquals.Name.Identifier.ValueText;
                    if (propName == "Prefix")
                        prefix = ExtractStringLiteral(arg.Expression, semanticModel);
                }
            }
        }

        // Use standalone [RequiresPermission] attribute (same pattern as AIFunction/Skill/MCPServer)
        var requiresPermission = HasFrameworkPermission(method, semanticModel);
        DiagnoseUnsupportedPermissionCustomization(method, semanticModel, diagnostics);

        System.Diagnostics.Debug.WriteLine($"[CapabilityAnalyzer] Analyzed OpenApi: {methodName}, Prefix={prefix}, RequiresPermission={requiresPermission}");

        return new OpenApiCapability
        {
            Name = methodName,
            MethodName = methodName,
            Description = string.Empty,    // OpenAPI — descriptions come from spec operations
            ParentToolHarnessName = className,
            ParentNamespace = namespaceName,
            IsStatic = isStatic,
            Prefix = prefix,
            RequiresPermission = requiresPermission,
        };
    }

    // ========== Function Analysis ==========

    private static INamedTypeSymbol? UnwrapResultType(ITypeSymbol returnType)
    {
        if (returnType is not INamedTypeSymbol named)
            return null;
        if (named.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" &&
            named.Name is "Task" or "ValueTask" &&
            named.TypeArguments.Length == 1)
            return named.TypeArguments[0] as INamedTypeSymbol;
        return named;
    }

    /// <summary>
    /// Analyzes a method with [AIFunction] attribute and creates a FunctionCapability.
    /// For Phase 1, performs basic analysis similar to existing inline analysis.
    /// Full migration from HPDToolSourceGenerator will happen in Phase 2-3.
    /// </summary>
    private static FunctionCapability? AnalyzeFunctionCapability(
        MethodDeclarationSyntax method,
        List<AttributeSyntax> attrs,
        SemanticModel semanticModel,
        GeneratorSyntaxContext context,
        string className,
        string namespaceName,
        List<Diagnostic> diagnostics)
    {
        var symbol = semanticModel.GetDeclaredSymbol(method);
        if (symbol == null) return null;

        var methodName = method.Identifier.ValueText;

        // Extract function metadata
        var description = GetDescription(attrs);
        var customName = GetCustomName(attrs, semanticModel);
        var conditionalExpression = GetConditionalExpression(attrs);
        var contextTypeName = GetMetadataTypeName(method, semanticModel);

        var parameters = ParameterAnalyzer.Analyze(method.ParameterList, semanticModel, out var parameterDiagnostics);

        // Get return type
        var returnType = method.ReturnType.ToString();
        var isAsync = returnType.Contains("Task");

        var permissionAttribute = symbol.GetAttributes().FirstOrDefault(attribute =>
            IsFrameworkRequiresPermissionAttribute(attribute));
        var requiresPermission = permissionAttribute is not null;
        var permissionAuthority = GetNamedString(permissionAttribute, "PermissionAuthority");
        var permissionPolicyDescriptorId = GetNamedTypeId(permissionAttribute, "PermissionPolicy");
        if (!ValidatePermissionAttribute(
                permissionAttribute,
                semanticModel.Compilation,
                diagnostics,
                method.GetLocation()))
            return null;
        var requiredPermissions = GetRequiredPermissions(attrs);
        if (GetAskedPermissions(symbol.GetAttributes(), semanticModel.Compilation, diagnostics, method.GetLocation()) is not { } askedPermissions)
            return null;

        // Extract Kind from [AIFunction(Kind = ...)]
        var kind = GetToolKind(attrs);
        var invocationModePolicy = GetInvocationModePolicy(attrs);
        var invocationModeHandling = GetInvocationModeHandling(attrs);
        var replayPolicy = GetReplayPolicy(attrs);
        var readOnly = GetReadOnly(attrs);
        var inputSchema = GetInputSchema(symbol.GetAttributes());
        var functionCollapse = AnalyzeFunctionCollapse(
            symbol,
            semanticModel.Compilation,
            kind,
            diagnostics,
            method.GetLocation());

        if (!ValidateActionContract(parameters, kind, diagnostics, method.GetLocation(), semanticModel.Compilation))
            return null;

        var functionCapability = new FunctionCapability
        {
            Name = methodName,
            CustomName = customName,
            Description = description ?? $"Function: {methodName}",
            ParentToolHarnessName = className,
            ParentNamespace = namespaceName,

            // Context and conditionals (feature parity!)
            ContextTypeName = contextTypeName,
            ConditionalExpression = conditionalExpression,

            // Function-specific properties
            Parameters = parameters,
            ReturnType = returnType,
            ResultTypeSymbol = UnwrapResultType(symbol.ReturnType),
            OutputSchemaJson = AIOutputContractBuilder.Build(symbol.ReturnType, customName ?? methodName, method.ReturnType.GetLocation(), diagnostics),
            IsAsync = isAsync,
            RequiresPermission = requiresPermission,
            PermissionAuthority = permissionAuthority,
            PermissionPolicyDescriptorId = permissionPolicyDescriptorId,
            AskedPermissions = askedPermissions,
            RequiredPermissions = requiredPermissions.ToList(),
            Kind = kind,
            InvocationModePolicy = invocationModePolicy,
            InvocationModeHandling = invocationModeHandling,
            Replay = replayPolicy,
            ReadOnly = readOnly,
            InputSchema = inputSchema,
            FunctionCollapse = functionCollapse,

            // TODO Phase 2: Add validation data
        };

        diagnostics.AddRange(parameterDiagnostics);
        return functionCapability;
    }

    internal static FunctionCapability? AnalyzeFunctionSymbol(
        IMethodSymbol method, Compilation compilation, string ownerName, string ownerNamespace,
        List<Diagnostic> diagnostics)
    {
        var lineage = new List<IMethodSymbol>();
        for (var current = method; current is not null; current = current.OverriddenMethod)
            lineage.Add(current);
        var attributes = lineage.SelectMany(member => member.GetAttributes()).ToArray();
        var declarations = attributes.Where(attribute =>
            HarnessSymbolDiscovery.Classify(attribute, compilation) == CapabilityType.Function).ToArray();
        if (declarations.Length == 0) return null;
        var declarationMethod = lineage.First(member => member.GetAttributes().Any(attribute =>
            HarnessSymbolDiscovery.Classify(attribute, compilation) == CapabilityType.Function));
        var declaringType = declarationMethod.ContainingType;
        var declaringNamespace = declaringType.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : declaringType.ContainingNamespace.ToDisplayString();
        object? Setting(string name) => declarations.SelectMany(attribute => attribute.NamedArguments)
            .FirstOrDefault(pair => pair.Key == name).Value.Value;
        string EnumSetting(string name, string fallback)
        {
            var argument = declarations.SelectMany(attribute => attribute.NamedArguments)
                .FirstOrDefault(pair => pair.Key == name);
            return argument.Value.Type?.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, argument.Value.Value))
                ?.Name ?? fallback;
        }
        string? Text(string name) => attributes.FirstOrDefault(attribute =>
            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass,
                compilation.GetTypeByMetadataName(name)))?.ConstructorArguments.FirstOrDefault().Value as string;
        var parameters = ParameterAnalyzer.Analyze(method, compilation, out var parameterDiagnostics);
        diagnostics.AddRange(parameterDiagnostics);
        var permission = attributes.FirstOrDefault(IsFrameworkRequiresPermissionAttribute);
        var location = method.Locations.FirstOrDefault() ?? Location.None;
        if (!ValidatePermissionAttribute(permission, compilation, diagnostics, location)) return null;
        if (GetAskedPermissions(attributes, compilation, diagnostics, location) is not { } askedPermissions) return null;
        var kind = EnumSetting("Kind", "Function");
        var functionCollapse = AnalyzeFunctionCollapse(
            method,
            compilation,
            kind,
            diagnostics,
            location);
        if (!ValidateActionContract(parameters, kind, diagnostics, location, compilation)) return null;
        return new FunctionCapability
        {
            Name = method.Name,
            CustomName = Setting("Name") as string,
            Description = Text("AIDescriptionAttribute") ?? Text("System.ComponentModel.DescriptionAttribute") ??
                Setting("Description") as string ?? $"Function: {method.Name}",
            ParentToolHarnessName = ownerName,
            ParentNamespace = ownerNamespace,
            ContextTypeSymbol = declarations.Select(attribute => attribute.AttributeClass)
                .FirstOrDefault(type => type is { IsGenericType: true, TypeArguments.Length: 1 })?.TypeArguments[0],
            ContextTypeName = declarations.Select(attribute => attribute.AttributeClass)
                .FirstOrDefault(type => type is { IsGenericType: true, TypeArguments.Length: 1 })
                ?.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ConditionalExpression = Text("ConditionalFunctionAttribute"),
            Parameters = parameters,
            ReturnType = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ResultTypeSymbol = UnwrapResultType(method.ReturnType),
            OutputSchemaJson = AIOutputContractBuilder.Build(method.ReturnType, Setting("Name") as string ?? method.Name, location, diagnostics),
            DeclaringHarnessIdentity =
                $"{declaringType.ContainingAssembly.Name}:{declaringNamespace}:{declaringType.Name}",
            ImplementationIdentity =
                $"{method.ContainingAssembly.Name}:{method.ContainingType.ToDisplayString()}:{method.Name}",
            IsAsync = method.ReturnType is INamedTypeSymbol returnType &&
                returnType.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks" &&
                returnType.Name is "Task" or "ValueTask",
            StaticDeclaringType = method.IsStatic
                ? method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : null,
            RequiresPermission = permission is not null,
            PermissionAuthority = GetNamedString(permission, "PermissionAuthority"),
            PermissionPolicyDescriptorId = GetNamedTypeId(permission, "PermissionPolicy"),
            AskedPermissions = askedPermissions,
            Kind = kind,
            InvocationModePolicy = EnumSetting("InvocationModePolicy", "SynchronousOnly"),
            InvocationModeHandling = EnumSetting("InvocationModeHandling", "Runtime"),
            Replay = EnumSetting("Replay", "Never"),
            ReadOnly = Setting("ReadOnly") is true,
            InputSchema = GetInputSchema(declarations),
            FunctionCollapse = functionCollapse
        };
    }

    private static FunctionCollapseInfo? AnalyzeFunctionCollapse(
        IMethodSymbol method,
        Compilation compilation,
        string kind,
        List<Diagnostic> diagnostics,
        Location location)
    {
        var attributeType = compilation.GetTypeByMetadataName("HPD.Agent.CollapseFunctionAttribute");
        AttributeData? declaration = null;
        for (var current = method; current is not null && declaration is null; current = current.OverriddenMethod)
        {
            declaration = current.GetAttributes().FirstOrDefault(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType));
        }

        if (declaration is null)
            return null;

        if (!string.Equals(kind, "Function", StringComparison.Ordinal))
        {
            diagnostics.Add(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "HPD072",
                    "CollapseFunction is limited to ordinary functions",
                    "Method '{0}' uses CollapseFunction with unsupported tool kind '{1}'",
                    "HPD.Collapsing",
                    DiagnosticSeverity.Error,
                    true),
                location,
                method.Name,
                kind));
            return null;
        }

        string? containerName = null;
        string? description = null;
        if (declaration.ConstructorArguments.Length == 1)
        {
            description = declaration.ConstructorArguments[0].Value as string;
        }
        else if (declaration.ConstructorArguments.Length >= 2)
        {
            containerName = declaration.ConstructorArguments[0].Value as string;
            description = declaration.ConstructorArguments[1].Value as string;
        }
        if (string.IsNullOrWhiteSpace(description))
        {
            diagnostics.Add(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "HPD072",
                    "Invalid CollapseFunction declaration",
                    "Method '{0}' must declare CollapseFunction with a non-empty Description",
                    "HPD.Collapsing",
                    DiagnosticSeverity.Error,
                    true),
                location,
                method.Name));
            return null;
        }

        string? Named(string name) => declaration.NamedArguments
            .FirstOrDefault(pair => pair.Key == name).Value.Value as string;
        return new FunctionCollapseInfo(
            containerName,
            description!,
            Named("FunctionResult"),
            Named("SystemPrompt"));
    }

    internal static Diagnostic? ValidateSingleCapabilityDeclaration(
        IMethodSymbol method,
        Compilation compilation)
    {
        var attributes = new List<AttributeData>();
        for (var current = method; current is not null; current = current.OverriddenMethod)
            attributes.AddRange(current.GetAttributes());
        var declarations = attributes
            .Select(attribute => (
                Attribute: attribute,
                Kind: HarnessSymbolDiscovery.Classify(attribute, compilation)))
            .Where(static declaration => declaration.Kind is not null)
            .ToArray();
        var kinds = declarations.Select(static declaration => declaration.Kind!.Value)
            .Distinct()
            .ToArray();
        if (kinds.Length <= 1)
            return null;

        var location = method.Locations.FirstOrDefault() ?? Location.None;

        if (kinds.Contains(CapabilityType.Workflow))
        {
            return Diagnostic.Create(
                WorkflowDiagnostics.ConflictingAttributes,
                location,
                method.Name,
                CapabilityLabel(kinds.First(kind => kind != CapabilityType.Workflow)));
        }
        if (kinds.Contains(CapabilityType.MCPServer))
        {
            return Diagnostic.Create(
                MCPServerDiagnostics.ConflictingAttributes,
                location,
                method.Name,
                CapabilityLabel(kinds.First(kind => kind != CapabilityType.MCPServer)));
        }

        return Diagnostic.Create(
            new DiagnosticDescriptor(
                "HPDAG0001",
                "Conflicting capability attributes",
                "Capability method '{0}' cannot combine both [{1}] and [{2}].",
                "HPDAgent.SourceGenerator",
                DiagnosticSeverity.Error,
                true),
            location,
            method.Name,
            CapabilityLabel(kinds[0]),
            CapabilityLabel(kinds[1]));
    }

    private static string CapabilityLabel(CapabilityType kind) => kind switch
    {
        CapabilityType.Function => "AIFunction",
        CapabilityType.Skill => "Skill",
        CapabilityType.SubAgent => "SubAgent",
        CapabilityType.Workflow => "Workflow",
        CapabilityType.MCPServer => "McpServer",
        CapabilityType.OpenApi => "OpenApi",
        _ => kind.ToString()
    };

    internal static BaseCapability? AnalyzeFactorySymbol(
        IMethodSymbol method, Compilation compilation, string ownerName, string ownerNamespace,
        List<Diagnostic> diagnostics)
    {
        var declaration = HarnessSymbolDiscovery.GetCapabilityAttribute(method, compilation);
        if (declaration is null) return null;
        var kind = HarnessSymbolDiscovery.Classify(declaration, compilation);
        var lineage = new List<IMethodSymbol>();
        for (var current = method; current is not null; current = current.OverriddenMethod) lineage.Add(current);
        var attributes = lineage.SelectMany(member => member.GetAttributes()).ToArray();
        var declarations = attributes.Where(attribute => HarnessSymbolDiscovery.Classify(attribute, compilation) == kind).ToArray();
        object? Setting(string name) => declarations.SelectMany(attribute => attribute.NamedArguments)
            .FirstOrDefault(pair => pair.Key == name).Value.Value;
        string? Text(string name) => attributes.FirstOrDefault(attribute =>
            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, compilation.GetTypeByMetadataName(name)))
            ?.ConstructorArguments.FirstOrDefault().Value as string;
        string EnumSetting(string name, string fallback)
        {
            var value = declarations.SelectMany(attribute => attribute.NamedArguments).FirstOrDefault(pair => pair.Key == name).Value;
            return value.Type?.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(field =>
                field.HasConstantValue && Equals(field.ConstantValue, value.Value))?.Name ?? fallback;
        }
        var location = method.Locations.FirstOrDefault() ?? Location.None;
        if (method.Parameters.Length != 0 || method.IsGenericMethod)
        {
            diagnostics.Add(Diagnostic.Create(new DiagnosticDescriptor("HPDHIN006", "Invalid capability factory",
                "Capability factory '{0}' must be parameterless and non-generic.", "HPD.Inheritance", DiagnosticSeverity.Error, true),
                location, method.Name));
            return null;
        }
        var permission = attributes.FirstOrDefault(IsFrameworkRequiresPermissionAttribute);
        if (kind != CapabilityType.MCPServer &&
            permission?.NamedArguments.Any(pair =>
                pair.Key is "PermissionAuthority" or "PermissionPolicy") == true)
            diagnostics.Add(Diagnostic.Create(PermissionDiagnostics.InvalidDeclaration, location,
                "custom permission authority, policy properties are supported only on AIFunction capabilities"));
        if (kind == CapabilityType.MCPServer &&
            !ValidatePermissionAttribute(permission, compilation, diagnostics, location))
            return null;
        var mcpPermission = kind == CapabilityType.MCPServer && permission is not null
            ? new McpPermissionInfo(
                GetNamedString(permission, "PermissionAuthority"),
                GetNamedTypeId(permission, "PermissionPolicy"))
            : null;
        var returns = method.ReturnType;
        var asyncWorkflow = returns is INamedTypeSymbol task && task.Name == "Task" && task.TypeArguments.Length == 1;
        var actualReturn = asyncWorkflow ? ((INamedTypeSymbol)returns).TypeArguments[0] : returns;
        var expected = kind switch
        {
            CapabilityType.Skill => "Skill",
            CapabilityType.SubAgent => "SubAgent",
            CapabilityType.MCPServer => "McpServerConfig",
            CapabilityType.OpenApi => "OpenApiConfig",
            _ => string.Empty
        };
        var returnsExpected = kind == CapabilityType.Workflow
            ? IsWorkflowDefinition(actualReturn.Name)
            : actualReturn.Name == expected;
        if (!returnsExpected || (asyncWorkflow && kind != CapabilityType.Workflow))
        {
            var descriptor = kind switch
            {
                CapabilityType.Workflow => WorkflowDiagnostics.InvalidReturnType,
                CapabilityType.OpenApi => OpenApiDiagnostics.InvalidReturnType,
                CapabilityType.MCPServer => MCPServerDiagnostics.InvalidReturnType,
                _ => new DiagnosticDescriptor("HPDHIN007", "Invalid capability factory return",
                    "Capability factory '{0}' returns '{1}', which is not its required definition type.",
                    "HPD.Inheritance", DiagnosticSeverity.Error, true)
            };
            diagnostics.Add(Diagnostic.Create(descriptor, location, method.Name, returns.ToDisplayString()));
            return null;
        }
        var description = Text("AIDescriptionAttribute") ?? Text("System.ComponentModel.DescriptionAttribute");
        BaseCapability? capability = kind switch
        {
            CapabilityType.Skill => new SkillCapability
            {
                Name = method.Name, MethodName = method.Name, MethodIsStatic = method.IsStatic,
                RequiresPermission = permission is not null
            },
            CapabilityType.SubAgent => new SubAgentCapability
            {
                Name = method.Name, MethodName = method.Name, SubAgentName = method.Name,
                IsStatic = method.IsStatic, RequiresPermission = true
            },
            CapabilityType.Workflow => new WorkflowCapability
            {
                Name = Setting("Name") as string ?? method.Name, MethodName = method.Name,
                IsStatic = method.IsStatic, IsAsync = asyncWorkflow, RequiresPermission = true,
                TimeoutSeconds = Setting("TimeoutSeconds") as int? ?? 0,
                InvocationModePolicy = EnumSetting("InvocationModePolicy", "SynchronousOnly")
            },
            CapabilityType.MCPServer => new MCPServerCapability
            {
                Name = Setting("Name") as string ?? method.Name, MethodName = method.Name,
                IsStatic = method.IsStatic, FromManifest = Setting("FromManifest") as string,
                ManifestServerName = declaration.ConstructorArguments.FirstOrDefault().Value as string,
                CollapseWithinToolHarness = Setting("CollapseWithinToolHarness") as bool? ?? false,
                Permission = mcpPermission
            },
            CapabilityType.OpenApi => new OpenApiCapability
            {
                Name = method.Name, MethodName = method.Name, IsStatic = method.IsStatic,
                Prefix = Setting("Prefix") as string, RequiresPermission = permission is not null
            },
            _ => null
        };
        if (capability is null) return null;
        if (capability is WorkflowCapability workflow && workflow.TimeoutSeconds < 0)
        {
            diagnostics.Add(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "HPDHIN008",
                    "Invalid workflow timeout",
                    "Workflow '{0}' cannot have a negative timeout.",
                    "HPD.Inheritance",
                    DiagnosticSeverity.Error,
                    isEnabledByDefault: true),
                location,
                method.Name));
            return null;
        }
        capability.Description = description ?? Setting("Description") as string ??
            (kind == CapabilityType.Workflow ? declaration.ConstructorArguments.FirstOrDefault().Value as string : null) ?? string.Empty;
        capability.ParentNamespace = ownerNamespace;
        capability.ParentToolHarnessName = ownerName;
        capability.ContextTypeSymbol = HarnessSymbolDiscovery.GetMetadataType(method, compilation);
        capability.ContextTypeName = capability.ContextTypeSymbol?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        capability.ConditionalExpression = Text("ConditionalSkillAttribute") ?? Text("ConditionalSubAgentAttribute") ?? Text("ConditionalFunctionAttribute");
        return capability;
    }

    private static string? GetNamedString(AttributeData? attribute, string name) =>
        attribute?.NamedArguments.FirstOrDefault(pair => pair.Key == name).Value.Value as string;

    private static string? GetNamedTypeId(AttributeData? attribute, string name)
    {
        var type = attribute?.NamedArguments
            .FirstOrDefault(pair => pair.Key == name).Value.Value as ITypeSymbol;
        return GetPermissionDefinitionId(type, name);
    }

    private static string? GetPermissionDefinitionId(ITypeSymbol? type, string property)
    {
        if (type is null)
            return null;
        var attributeName = "PermissionPolicyDefinitionAttribute";
        return type.GetAttributes()
            .FirstOrDefault(attribute => attribute.AttributeClass?.Name == attributeName)
            ?.ConstructorArguments.FirstOrDefault().Value as string;
    }

    /// <summary>What the method asks for while it runs; null when a declaration is wrong.</summary>
    private static List<(string Authority, string Policy)>? GetAskedPermissions(
        IEnumerable<AttributeData> attributes, Compilation compilation, List<Diagnostic> diagnostics, Location location)
    {
        var asked = new List<(string, string)>();
        var contract = compilation.GetTypeByMetadataName("HPD.Agent.Permissions.IPermissionPolicy");
        foreach (var attribute in attributes.Where(static attribute => attribute.AttributeClass is
            { Name: "AsksPermissionAttribute", ContainingAssembly.Name: "HPD-Agent" }))
        {
            var authority = attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
            var policy = attribute.ConstructorArguments.Length > 1 ? attribute.ConstructorArguments[1].Value as ITypeSymbol : null;
            var wrong = authority is null || authority.Length == 0 || authority != authority.Trim() || authority.Any(char.IsControl) || Encoding.UTF8.GetByteCount(authority) > 512
                    ? "permission authority must be canonical, non-empty, control-free, and at most 512 UTF-8 bytes"
                : policy is null || contract is null || !policy.AllInterfaces.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, contract))
                    ? $"Policy type '{policy?.ToDisplayString()}' must implement HPD.Agent.Permissions.IPermissionPolicy"
                : GetPermissionDefinitionId(policy, "Policy") is null ? $"Policy type '{policy.ToDisplayString()}' must declare its stable permission definition attribute" : null;
            if (wrong is not null)
            {
                diagnostics.Add(Diagnostic.Create(PermissionDiagnostics.InvalidDeclaration, location, wrong));
                return null;
            }
            // The nearest declaration counts, as of everything that is overridden.
            if (!asked.Any(other => other.Item1 == authority)) asked.Add((authority!, GetPermissionDefinitionId(policy, "Policy")!));
        }
        return asked;
    }

    private static bool ValidatePermissionAttribute(
        AttributeData? attribute,
        Compilation compilation,
        List<Diagnostic> diagnostics,
        Location location)
    {
        if (attribute is null) return true;
        var valid = true;
        var authority = GetNamedString(attribute, "PermissionAuthority");
        if (authority is not null && (authority.Length == 0 || authority != authority.Trim() ||
            authority.Any(char.IsControl) || Encoding.UTF8.GetByteCount(authority) > 512))
        {
            diagnostics.Add(Diagnostic.Create(PermissionDiagnostics.InvalidDeclaration, location,
                "permission authority must be canonical, non-empty, control-free, and at most 512 UTF-8 bytes"));
            valid = false;
        }
        valid &= ValidateServiceType(attribute, "PermissionPolicy", "HPD.Agent.Permissions.IPermissionPolicy");
        valid &= ValidateDefinition("PermissionPolicy");
        return valid;

        bool ValidateDefinition(string property)
        {
            var type = attribute.NamedArguments.FirstOrDefault(pair => pair.Key == property).Value.Value as ITypeSymbol;
            if (type is null || GetPermissionDefinitionId(type, property) is not null)
                return true;
            diagnostics.Add(Diagnostic.Create(
                PermissionDiagnostics.InvalidDeclaration,
                location,
                $"{property} type '{type.ToDisplayString()}' must declare its stable permission definition attribute"));
            return false;
        }

        bool ValidateServiceType(AttributeData source, string property, string contractName)
        {
            var type = source.NamedArguments.FirstOrDefault(pair => pair.Key == property).Value.Value as ITypeSymbol;
            if (type is null) return true;
            var contract = compilation.GetTypeByMetadataName(contractName);
            if (contract is not null && type.AllInterfaces.Any(candidate =>
                    SymbolEqualityComparer.Default.Equals(candidate, contract))) return true;
            diagnostics.Add(Diagnostic.Create(PermissionDiagnostics.InvalidDeclaration, location,
                $"{property} type '{type.ToDisplayString()}' must implement {contractName}"));
            return false;
        }

    }

    private static bool ValidateActionContract(
        IReadOnlyList<ParameterInfo> parameters,
        string toolKind,
        List<Diagnostic> diagnostics,
        Location location,
        Compilation compilation)
    {
        var misplaced = parameters.Where(parameter =>
            parameter.Symbol?.Type.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.Name == "AIFunctionActionAttribute") == true).ToArray();
        if (misplaced.Length != 0)
        {
            diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                "AIFunctionActionAttribute is valid only on cases of the function's direct closed union parameter"));
            return false;
        }
        var candidates = parameters.Where(parameter => parameter.Contract is UnionContractNode union &&
            union.Cases.Any(unionCase => unionCase.ConcreteType.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.Name == "AIFunctionActionAttribute"))).ToArray();
        foreach (var parameter in parameters.Where(static parameter =>
                     parameter.Kind == FunctionParameterKind.ModelFacing && parameter.Symbol?.Type is INamedTypeSymbol))
        {
            var baseType = (INamedTypeSymbol)parameter.Symbol!.Type;
            var declaredCases = parameter.Contract is UnionContractNode declaredUnion
                ? new HashSet<INamedTypeSymbol>(
                    declaredUnion.Cases.Select(static unionCase => unionCase.ConcreteType),
                    SymbolEqualityComparer.Default)
                : new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                var treeModel = compilation.GetSemanticModel(syntaxTree);
                foreach (var declaration in syntaxTree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (treeModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type ||
                        !type.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "AIFunctionActionAttribute") ||
                        !DerivesFrom(type, baseType) || declaredCases.Contains(type))
                        continue;
                    diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract,
                        declaration.GetLocation(),
                        $"action type '{type.Name}' is outside the function's declared closed union"));
                    return false;
                }
            }
        }
        if (candidates.Length == 0) return true;
        if (candidates.Length != 1)
        {
            diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                "exactly one direct closed-union action parameter is required"));
            return false;
        }
        if (string.Equals(toolKind, "Output", StringComparison.Ordinal))
        {
            diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                "output tools cannot declare action invocation metadata"));
            return false;
        }
        var valid = true;
        var union = (UnionContractNode)candidates[0].Contract!;
        var actions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var unionCase in union.Cases)
        {
            var attributes = unionCase.ConcreteType.GetAttributes().Where(attribute =>
                attribute.AttributeClass?.Name == "AIFunctionActionAttribute").ToArray();
            if (attributes.Length != 1)
            {
                diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                    $"action type '{unionCase.ConcreteType.Name}' must declare exactly one AIFunctionActionAttribute"));
                valid = false;
                continue;
            }
            var declared = attributes[0].ConstructorArguments.FirstOrDefault().Value as string;
            foreach (var named in attributes[0].NamedArguments.Where(static named =>
                named.Key is "InvocationModePolicy" or "InvocationModeHandling" or "Permission" or "Replay" or "ReadOnly"))
            {
                var numeric = named.Value.Value is null
                    ? 0
                    : Convert.ToInt32(named.Value.Value, System.Globalization.CultureInfo.InvariantCulture);
                var maximum = named.Key == "InvocationModePolicy" ? 3 : 2;
                if (numeric < 0 || numeric > maximum)
                {
                    diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                        $"action '{unionCase.Discriminator}' declares unsupported {named.Key} value '{numeric}'"));
                    valid = false;
                }
            }
            var actionAttribute = attributes[0];
            var requirement = actionAttribute.NamedArguments.FirstOrDefault(static pair => pair.Key == "Permission");
            var requirementValue = requirement.Key is null || requirement.Value.Value is null
                ? 0
                : Convert.ToInt32(requirement.Value.Value, System.Globalization.CultureInfo.InvariantCulture);
            var hasPermissionDetails = actionAttribute.NamedArguments.Any(static pair =>
                pair.Key is "PermissionAuthority" or "PermissionPolicy");
            if (requirementValue == 2 && hasPermissionDetails)
            {
                diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                    $"action '{unionCase.Discriminator}' cannot combine NotRequired with permission details"));
                valid = false;
            }
            if (!ValidatePermissionAttribute(actionAttribute, compilation, diagnostics, location))
                valid = false;
            if (string.IsNullOrWhiteSpace(declared) ||
                !string.Equals(declared, unionCase.Discriminator, StringComparison.Ordinal))
            {
                diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                    $"action '{declared}' does not match serializer discriminator '{unionCase.Discriminator}'"));
                valid = false;
            }
            if (!actions.Add(unionCase.Discriminator))
            {
                diagnostics.Add(Diagnostic.Create(ActionFunctionDiagnostics.InvalidContract, location,
                    $"duplicate action discriminator '{unionCase.Discriminator}'"));
                valid = false;
            }
        }
        return valid;
    }

    private static bool DerivesFrom(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
                return true;
        }
        return false;
    }

    private static class ActionFunctionDiagnostics
    {
        internal static readonly DiagnosticDescriptor InvalidContract = new(
            "HPD070",
            "Invalid action-scoped function contract",
            "Invalid action-scoped function contract: {0}",
            "HPD.Agent.SourceGeneration",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);
    }

    private static class PermissionDiagnostics
    {
        internal static readonly DiagnosticDescriptor InvalidDeclaration = new(
            "HPD071",
            "Invalid function permission declaration",
            "Invalid function permission declaration: {0}",
            "HPD.Agent.SourceGeneration",
            DiagnosticSeverity.Error,
            isEnabledByDefault: true);
    }

    // ========== Helper Methods ==========

    /// <summary>
    /// Checks if any attribute in the list matches the given name.
    /// </summary>
    private static bool IsWorkflowDefinition(string typeName) =>
        typeName is "GraphBuilder" or "GraphConfig" or "WorkflowRef";

    private static bool HasAttribute(List<AttributeSyntax> attrs, string name)
    {
        return attrs.Any(attr =>
        {
            var actual = attr.Name switch
            {
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                QualifiedNameSyntax qualified => GetUnqualifiedName(qualified.Right),
                AliasQualifiedNameSyntax alias => GetUnqualifiedName(alias.Name),
                _ => attr.Name.ToString().Split('.').Last()
            };
            return string.Equals(actual, name, System.StringComparison.Ordinal) ||
                string.Equals(actual, name + "Attribute", System.StringComparison.Ordinal);
        });

        static string GetUnqualifiedName(NameSyntax name) => name switch
        {
            SimpleNameSyntax simple => simple.Identifier.ValueText,
            QualifiedNameSyntax qualified => GetUnqualifiedName(qualified.Right),
            AliasQualifiedNameSyntax alias => GetUnqualifiedName(alias.Name),
            _ => name.ToString()
        };
    }

    private static bool HasFrameworkPermission(MethodDeclarationSyntax method, SemanticModel semanticModel)
    {
        return semanticModel.GetDeclaredSymbol(method)?.GetAttributes()
            .Any(IsFrameworkRequiresPermissionAttribute) == true;
    }

    private static void DiagnoseUnsupportedPermissionCustomization(
        MethodDeclarationSyntax method,
        SemanticModel semanticModel,
        List<Diagnostic> diagnostics)
    {
        var attribute = semanticModel.GetDeclaredSymbol(method)?.GetAttributes().FirstOrDefault(candidate =>
            IsFrameworkRequiresPermissionAttribute(candidate));
        if (attribute?.NamedArguments.Any(pair =>
                pair.Key is "PermissionAuthority" or "PermissionPolicy") == true)
            diagnostics.Add(Diagnostic.Create(PermissionDiagnostics.InvalidDeclaration,
                attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? method.GetLocation(),
                "custom permission authority, policy properties are supported only on AIFunction capabilities"));
    }

    private static bool IsFrameworkRequiresPermissionAttribute(AttributeData attribute) =>
        attribute.AttributeClass is
        {
            Name: "RequiresPermissionAttribute",
            ContainingAssembly.Name: "HPD-Agent"
        };

    private static AttributeArgumentSyntax? GetNamedArgument(AttributeSyntax attr, string name) =>
        attr.ArgumentList?.Arguments.FirstOrDefault(a =>
            string.Equals(a.NameEquals?.Name.Identifier.ValueText, name, System.StringComparison.Ordinal));

    private static string? GetNamedString(AttributeSyntax attr, string name)
    {
        var arg = GetNamedArgument(attr, name);
        return arg?.Expression is LiteralExpressionSyntax literal &&
               literal.IsKind(SyntaxKind.StringLiteralExpression)
            ? literal.Token.ValueText
            : null;
    }

    private static bool? GetNamedBool(AttributeSyntax attr, string name)
    {
        var arg = GetNamedArgument(attr, name);
        if (arg?.Expression is LiteralExpressionSyntax literal)
        {
            if (literal.IsKind(SyntaxKind.TrueLiteralExpression))
                return true;
            if (literal.IsKind(SyntaxKind.FalseLiteralExpression))
                return false;
        }

        return null;
    }

    private static string GetNamedToggle(AttributeSyntax attr, string name)
    {
        var enumMember = GetNamedEnumMember(attr, name);
        if (!string.IsNullOrWhiteSpace(enumMember))
            return enumMember!;

        return GetNamedBool(attr, name) switch
        {
            true => "Enabled",
            false => "Disabled",
            _ => "Inherit"
        };
    }

    private static int? GetNamedInt(AttributeSyntax attr, string name)
    {
        var arg = GetNamedArgument(attr, name);
        return arg?.Expression is LiteralExpressionSyntax literal &&
               literal.Token.Value is int value
            ? value
            : null;
    }

    private static string? GetNamedEnumMember(AttributeSyntax attr, string name)
    {
        var arg = GetNamedArgument(attr, name);
        return arg?.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            _ => null
        };
    }

    /// <summary>
    /// Gets the name of a conflicting capability attribute, if any.
    /// Used to detect when [Workflow] is combined with other capability attributes.
    /// </summary>
    private static string? GetConflictingCapabilityAttribute(List<AttributeSyntax> attrs, string currentAttr)
    {
        var capabilityAttributes = new[] { "AIFunction", "Skill", "SubAgent", "Workflow", "McpServer", "OpenApi" };

        foreach (var attr in attrs)
        {
            var attrName = attr.Name.ToString();
            foreach (var capAttr in capabilityAttributes)
            {
                // Skip the current attribute we're checking from
                if (capAttr == currentAttr) continue;

                if (attrName.Contains(capAttr))
                {
                    return capAttr;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts description from [AIDescription] or [Description] attribute.
    /// </summary>
    private static string? GetDescription(List<AttributeSyntax> attrs)
    {
        // Check for [AIDescription] first
        var aiDescAttr = attrs.FirstOrDefault(a => a.Name.ToString().Contains("AIDescription"));
        if (aiDescAttr != null)
        {
            var arg = aiDescAttr.ArgumentList?.Arguments.FirstOrDefault();
            if (arg?.Expression is LiteralExpressionSyntax literal)
                return literal.Token.ValueText;
        }

        // Fallback to [Description]
        var descAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("Description") &&
            !a.Name.ToString().Contains("AIDescription"));
        if (descAttr != null)
        {
            var arg = descAttr.ArgumentList?.Arguments.FirstOrDefault();
            if (arg?.Expression is LiteralExpressionSyntax literal)
                return literal.Token.ValueText;
        }

        return null;
    }

    /// <summary>
    /// Extracts custom name from [AIFunction(Name = "...")] attribute.
    /// </summary>
    private static string? GetCustomName(List<AttributeSyntax> attrs, SemanticModel semanticModel)
    {
        var aiFunctionAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("AIFunction"));

        var nameArg = aiFunctionAttr?.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "Name");

        return nameArg == null
            ? null
            : ExtractStringLiteral(nameArg.Expression, semanticModel);
    }

    /// <summary>
    /// Extracts tool kind from [AIFunction(Kind = ToolKind.Output)] attribute.
    /// Returns "Function" (default) or "Output".
    /// </summary>
    private static string GetToolKind(List<AttributeSyntax> attrs)
    {
        var aiFunctionAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("AIFunction"));

        if (aiFunctionAttr?.ArgumentList != null)
        {
            // Look for Kind = ToolKind.Output argument
            var kindArg = aiFunctionAttr.ArgumentList.Arguments
                .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "Kind");

            if (kindArg?.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                // ToolKind.Output -> "Output"
                return memberAccess.Name.Identifier.ValueText;
            }
        }

        return "Function"; // Default
    }

    /// <summary>
    /// Extracts invocation mode policy from [AIFunction(InvocationModePolicy = ...)].
    /// </summary>
    private static string GetInvocationModePolicy(List<AttributeSyntax> attrs)
    {
        var aiFunctionAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("AIFunction"));

        var policyArg = aiFunctionAttr?.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "InvocationModePolicy");

        if (policyArg?.Expression is MemberAccessExpressionSyntax memberAccess)
            return memberAccess.Name.Identifier.ValueText;

        return "SynchronousOnly";
    }

    /// <summary>
    /// Extracts invocation mode handling from [AIFunction(InvocationModeHandling = ...)].
    /// </summary>
    private static string GetInvocationModeHandling(List<AttributeSyntax> attrs)
    {
        var aiFunctionAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("AIFunction"));

        var handlingArg = aiFunctionAttr?.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "InvocationModeHandling");

        if (handlingArg?.Expression is MemberAccessExpressionSyntax memberAccess)
            return memberAccess.Name.Identifier.ValueText;

        return "Runtime";
    }

    /// <summary>The mode named by [AIFunction(InputSchema = ...)]; null when the attribute does not name one.</summary>
    private static string? GetInputSchema(IEnumerable<AttributeData> attributes)
    {
        var argument = attributes
            .Where(static attribute => attribute.AttributeClass?.Name == "AIFunctionAttribute")
            .SelectMany(static attribute => attribute.NamedArguments)
            .FirstOrDefault(static pair => pair.Key == "InputSchema");
        return argument.Value.Type?.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, argument.Value.Value))?.Name;
    }

    /// <summary>Extracts the read-only declaration from [AIFunction(ReadOnly = true)].</summary>
    private static bool GetReadOnly(List<AttributeSyntax> attrs)
    {
        var aiFunctionAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("AIFunction"));

        var readOnlyArg = aiFunctionAttr?.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "ReadOnly");

        return readOnlyArg?.Expression is LiteralExpressionSyntax literal &&
            literal.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.TrueLiteralExpression);
    }

    /// <summary>Extracts replay eligibility from [AIFunction(Replay = ...)].</summary>
    private static string GetReplayPolicy(List<AttributeSyntax> attrs)
    {
        var aiFunctionAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("AIFunction"));

        var replayArg = aiFunctionAttr?.ArgumentList?.Arguments
            .FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "Replay");

        if (replayArg?.Expression is MemberAccessExpressionSyntax memberAccess)
        {
            return memberAccess.Name.Identifier.ValueText is "Never" or "Idempotent"
                ? memberAccess.Name.Identifier.ValueText
                : "Never";
        }

        return "Never";
    }

    /// <summary>
    /// Extracts conditional expression from [ConditionalFunction], [ConditionalSkill], or [ConditionalSubAgent] attribute.
    /// All three attribute types use the same PropertyExpression parameter.
    /// </summary>
    private static string? GetConditionalExpression(List<AttributeSyntax> attrs)
    {
        // Look for any of the conditional attributes (ConditionalFunction, ConditionalSkill, ConditionalSubAgent)
        var conditionalAttr = attrs.FirstOrDefault(a =>
            a.Name.ToString().Contains("ConditionalFunction") ||
            a.Name.ToString().Contains("ConditionalSkill") ||
            a.Name.ToString().Contains("ConditionalSubAgent"));

        if (conditionalAttr != null)
        {
            var arg = conditionalAttr.ArgumentList?.Arguments.FirstOrDefault();
            if (arg?.Expression is LiteralExpressionSyntax literal)
                return literal.Token.ValueText;
        }

        return null;
    }

    /// <summary>
    /// Extracts context type name from generic attributes [AIFunction&lt;TMetadata&gt;], [Skill&lt;TMetadata&gt;], or [SubAgent&lt;TMetadata&gt;].
    /// Returns the context type name if found, null otherwise.
    /// </summary>
    private static string? GetMetadataTypeName(MethodDeclarationSyntax method, SemanticModel semanticModel)
    {
        return semanticModel.GetDeclaredSymbol(method) is IMethodSymbol symbol
            ? HarnessSymbolDiscovery.GetMetadataType(symbol, semanticModel.Compilation)
                ?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : null;
    }

    /// <summary>
    /// Extracts required permissions from [RequiresPermission] attribute.
    /// </summary>
    private static string[] GetRequiredPermissions(List<AttributeSyntax> attrs)
    {
        // TODO Phase 2: Extract permission strings
        return System.Array.Empty<string>();
    }

    // ========== Skill Helper Methods (Phase 5: Migrated from SkillAnalyzer) ==========

    /// <summary>
    /// Checks if an invocation is the public Skill.Create() entry point.
    /// </summary>
    private static bool IsSkillCreate(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        var symbol = symbolInfo.Symbol as IMethodSymbol;

        return symbol?.ContainingType?.Name == "Skill" &&
               symbol?.Name == "Create";
    }

    internal static bool IsValidModelName(string? name) =>
        name is { Length: > 0 and <= 64 } &&
        name[0] is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_' &&
        name.All(static character =>
            character is (>= 'A' and <= 'Z') or
                (>= 'a' and <= 'z') or
                (>= '0' and <= '9') or
                '_' or
                '-');

    /// <summary>
    /// Analyzes SkillCapabilities.Function&lt;TToolHarness&gt;(nameof(...)).
    /// </summary>
    private static ReferenceInfo? AnalyzeSkillFunctionReference(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        string skillName,
        List<Diagnostic> diagnostics)
    {
        if (semanticModel.GetSymbolInfo(invocation).Symbol is not IMethodSymbol symbol ||
            symbol.Name != "Function" ||
            symbol.ContainingType.Name != "SkillCapabilities" ||
            symbol.TypeArguments.Length != 1 ||
            invocation.ArgumentList.Arguments.Count != 1)
            return null;

        var memberName = ExtractStringLiteral(invocation.ArgumentList.Arguments[0].Expression, semanticModel);
        if (string.IsNullOrWhiteSpace(memberName))
            return null;

        var toolType = symbol.TypeArguments[0];
        var toolName = toolType.Name;
        var referencedMembers = toolType.GetMembers(memberName!).OfType<IMethodSymbol>().ToArray();
        if (referencedMembers.Length > 1)
        {
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.AmbiguousMember,
                invocation.GetLocation(),
                skillName,
                memberName));
            return null;
        }
        var referencedMember = referencedMembers.SingleOrDefault();
        if (referencedMember is null || !referencedMember.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.Name == "AIFunctionAttribute"))
        {
            diagnostics.Add(Diagnostic.Create(
                SkillDiagnostics.MemberNotFunction,
                invocation.GetLocation(),
                skillName,
                memberName));
            return null;
        }
        var functionAttribute = referencedMember?.GetAttributes()
            .FirstOrDefault(attribute => attribute.AttributeClass?.Name == "AIFunctionAttribute");
        var configuredName = functionAttribute?.NamedArguments
            .FirstOrDefault(argument => argument.Key == "Name").Value.Value as string;
        var modelName = string.IsNullOrWhiteSpace(configuredName) ? memberName! : configuredName!;
        var fullName = $"{toolName}.{modelName}";

        return new ReferenceInfo
        {
            ReferenceType = ReferenceType.Function,
            ToolHarnessType = toolName,
            ToolHarnessIdentity = HarnessIdentity(toolType),
            FunctionName = modelName,
            MethodName = memberName!,
            FullName = fullName,
            Location = invocation.GetLocation()
        };
    }

    /// <summary>
    /// The exact activation identity the generated registry gives a harness type: <c>Assembly:Namespace:Name</c>.
    /// </summary>
    internal static string HarnessIdentity(ITypeSymbol harnessType)
    {
        var ns = harnessType.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
        return $"{harnessType.ContainingAssembly?.Name}:{ns}:{harnessType.Name}";
    }

    /// <summary>
    /// Extracts string literal from expression
    /// Phase 5: Migrated from SkillAnalyzer
    /// </summary>
    private static string? ExtractStringLiteral(ExpressionSyntax expression, SemanticModel semanticModel)
    {
        // Handle string literals
        if (expression is LiteralExpressionSyntax literal &&
            literal.Token.IsKind(SyntaxKind.StringLiteralToken))
        {
            return literal.Token.ValueText;
        }

        // Handle verbatim string literals (@"...")
        if (expression is LiteralExpressionSyntax verbatim &&
            verbatim.Token.IsKind(SyntaxKind.StringLiteralToken))
        {
            return verbatim.Token.ValueText;
        }

        // Try to evaluate constant
        var constantValue = semanticModel.GetConstantValue(expression);
        if (constantValue.HasValue && constantValue.Value is string str)
        {
            return str;
        }

        return null;
    }

}
