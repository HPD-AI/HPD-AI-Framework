using System.Collections.Generic;
using System.Text;

namespace HPD.Agent.SourceGenerator.Capabilities;

/// <summary>
/// Represents a workflow capability - an orchestrated graph of multiple agents.
/// Decorated with [Workflow] attribute. Workflows are NOT containers - they're function wrappers
/// that delegate to a workflow (same pattern as SubAgent).
/// </summary>
internal class WorkflowCapability : BaseCapability
{
    public override CapabilityType Type => CapabilityType.Workflow;
    public override bool IsContainer => false;  // NOT a container - just a function that runs a workflow (like SubAgent)
    public override bool EmitsIntoCreateTools => true;
    public override bool RequiresInstance => !IsStatic;  // Instance required unless static method

    // ========== Workflow-Specific Properties ==========

    /// <summary>
    /// Method name (e.g., "CreateAnalysisWorkflow")
    /// </summary>
    public string MethodName { get; set; } = string.Empty;

    /// <summary>
    /// Whether the method is async (returns Task&lt;AgentWorkflowInstance&gt;).
    /// </summary>
    public bool IsAsync { get; set; }



    /// <summary>
    /// Whether this workflow method is static.
    /// Static methods don't require an instance parameter.
    /// </summary>
    public bool IsStatic { get; set; }


    /// <summary>
    /// Timeout for workflow execution in seconds. Default: 300 (5 min).
    /// </summary>
    public int TimeoutSeconds { get; set; }

    /// <summary>
    /// Invocation mode policy declared by the [Workflow] attribute.
    /// </summary>
    public string InvocationModePolicy { get; set; } = "SynchronousOnly";

    /// <summary>
    /// Whether the workflow requires permission to invoke.
    /// Defaults to true since orchestrating multiple agents is a significant action.
    /// </summary>
    public bool RequiresPermission { get; set; } = true;

    // ========== Code Generation ==========

    /// <summary>
    /// Generates the registration code for this workflow.
    /// Creates an AIFunction wrapper that builds and invokes the workflow.
    /// </summary>
    /// <param name="parent">The parent ToolHarness that contains this workflow (ToolHarnessInfo).</param>
    /// <returns>The generated registration code as a string.</returns>
    public override string GenerateRegistrationCode(object parent)
    {
        var toolharness = (ToolHarnessInfo)parent;
        var sb = new StringBuilder();

        sb.AppendLine("HPDAIFunctionFactory.Create(");
        sb.AppendLine("    async (arguments, functionContext, cancellationToken) =>");
        sb.AppendLine("    {");
        var workflowTarget = IsStatic
            ? toolharness.ClassName
            : "instance";
        sb.AppendLine("        // Extract input from arguments");
        sb.AppendLine("        var jsonArgs = arguments.GetJson();");
        sb.AppendLine("        var input = jsonArgs.TryGetProperty(\"input\", out var inputProp)");
        sb.AppendLine("            ? inputProp.GetString() ?? string.Empty");
        sb.AppendLine("            : string.Empty;");
        var define = IsAsync
            ? $"async () => await {workflowTarget}.{MethodName}()"
            : $"() => global::System.Threading.Tasks.Task.FromResult({workflowTarget}.{MethodName}())";
        var harnessType = string.IsNullOrEmpty(toolharness.Namespace)
            ? toolharness.ClassName
            : $"{toolharness.Namespace}.{toolharness.ClassName}";
        sb.AppendLine("        return await global::HPD.Agent.Workflows.WorkflowTools.InvokeAsync(");
        sb.AppendLine("            functionContext,");
        sb.AppendLine($"            typeof(global::{harnessType}),");
        sb.AppendLine($"            \"{MethodName}\",");
        sb.AppendLine("            input,");
        sb.AppendLine($"            global::HPD.Agent.AgentInvocationModePolicy.{InvocationModePolicy},");
        sb.AppendLine($"            {define},");
        sb.AppendLine(TimeoutSeconds == 0
            ? "            global::System.Threading.Timeout.InfiniteTimeSpan,"
            : $"            global::System.TimeSpan.FromSeconds({TimeoutSeconds}),");
        sb.AppendLine("            cancellationToken).ConfigureAwait(false);");
        sb.AppendLine("    },");
        sb.AppendLine("    new HPDAIFunctionFactoryOptions");
        sb.AppendLine("    {");
        sb.AppendLine($"        Name = \"{Name}\",");
        sb.AppendLine($"        Description = \"{EscapeString(Description)}\",");
        if (RequiresPermission)
            sb.AppendLine($"        FunctionPermission = new global::HPD.Agent.AIFunctionPermissionDeclaration {{ RequiresPermission = true, Authority = \"function/{Uri.EscapeDataString(Name)}\", Source = global::HPD.Agent.PermissionDeclarationSource.FrameworkDefault }},");
        sb.AppendLine($"        InvocationModePolicy = global::HPD.Agent.AgentInvocationModePolicy.{InvocationModePolicy},");
        sb.AppendLine("        InvocationModeHandling = global::HPD.Agent.AgentInvocationModeHandling.ToolBody,");
        sb.AppendLine("        SchemaProvider = () =>");
        sb.AppendLine("        {");
        var workflowSchema = "{\"type\":\"object\",\"properties\":{\"input\":{\"type\":\"string\"}},\"additionalProperties\":false}";
        sb.AppendLine($"            using var schemaDocument = global::System.Text.Json.JsonDocument.Parse(\"{EscapeString(workflowSchema)}\");");
        sb.AppendLine("            return schemaDocument.RootElement.Clone();");
        sb.AppendLine("        },");
        sb.AppendLine("        AdditionalProperties = new System.Collections.Generic.Dictionary<string, object>");
        sb.AppendLine("        {");
        var owner = string.IsNullOrEmpty(toolharness.Namespace) ? toolharness.ClassName : $"{toolharness.Namespace}.{toolharness.ClassName}";
        sb.AppendLine("            [HPDCapabilityMetadata.AdditionalPropertiesKey] = new HPDCapabilityMetadata");
        sb.AppendLine("            {");
        sb.AppendLine($"                Id = CapabilityId.Create(@\"generated:{toolharness.ClassName}.{Name}\"),");
        sb.AppendLine("                Kind = HPDCapabilityKind.Workflow,");
        if (toolharness.IsCollapsed)
            sb.AppendLine($"                ParentContainerIds = System.Collections.Immutable.ImmutableArray.Create(CapabilityId.Create(@\"generated:{owner}:harness\"))");
        sb.AppendLine("            },");
        sb.AppendLine("            [\"CapabilityType\"] = \"Workflow\",");
        sb.AppendLine("            [\"IsWorkflow\"] = true,");
        sb.AppendLine("            [\"IsContainer\"] = false,");  // NOT a container - same as SubAgent
        sb.AppendLine($"            [\"ParentToolHarness\"] = \"{toolharness.EffectiveName}\",");  // Required for collapsing visibility
        sb.AppendLine($"            [\"TimeoutSeconds\"] = {TimeoutSeconds},");
        sb.AppendLine($"            [\"InvocationModePolicy\"] = \"{InvocationModePolicy}\"");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine(")");

        return sb.ToString();
    }

    /// <summary>
    /// Workflows are NOT containers - they don't expand.
    /// Same pattern as SubAgent.
    /// </summary>
    public override string? GenerateContainerCode()
    {
        // Workflows are not containers - they execute as regular functions
        return null;
    }

    /// <summary>
    /// Gets additional metadata properties for this workflow.
    /// </summary>
    public override Dictionary<string, object> GetAdditionalProperties()
    {
        var props = base.GetAdditionalProperties();

        // NOTE: IsContainer is intentionally FALSE for Workflows (same pattern as SubAgent)
        // Workflows are function wrappers that delegate to workflows, not containers
        props["IsContainer"] = false;
        props["IsWorkflow"] = true;
        props["ParentToolHarness"] = ParentToolHarnessName;  // Required for collapsing visibility
        props["TimeoutSeconds"] = TimeoutSeconds;
        props["InvocationModePolicy"] = InvocationModePolicy;
        props["RequiresPermission"] = RequiresPermission;

        return props;
    }

    // ========== Helper Methods ==========

    /// <summary>
    /// Escapes quotes and newlines in strings for code generation.
    /// </summary>
    private static string EscapeString(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        return input.Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "");
    }
}
