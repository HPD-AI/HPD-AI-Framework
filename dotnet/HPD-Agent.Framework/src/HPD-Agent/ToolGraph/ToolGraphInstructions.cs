using System.Text;
using System.Text.RegularExpressions;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.ToolGraph;

/// <summary>The rendered description of execute_tool_graph, with its size for measurement (048 6.4d).</summary>
/// <param name="Text">The Mermaid diagram the model reads as the tool description.</param>
/// <param name="Bytes">Its size in UTF-8 bytes.</param>
/// <param name="ApproxTokens">A rough token count, bytes divided by four.</param>
internal readonly record struct ToolGraphDescription(string Text, int Bytes, int ApproxTokens);

/// <summary>
/// The model-facing instructions of <c>execute_tool_graph</c> (048 6.4d): the owner's Mermaid diagram, shipped as an embedded
/// resource and rendered as the tool description. It is the only model-facing text; there is no system-prompt guide. The
/// diagram file is copied unedited; <see cref="Render"/> only drops or un-dots the math-extras node and appends the host
/// functions, so the text always matches the operator set the schema offers.
/// </summary>
internal static class ToolGraphInstructions
{
    /// <summary>The commit of the internal docs repository the embedded diagram was copied from.</summary>
    public const string SourceDocsCommit = "b122a8f4fc47799d2f9b7cf2f7442ef91a0ea4f1";

    /// <summary>The embedded resource name of the diagram.</summary>
    public const string ResourceName = "HPD.Agent.ToolGraph.toolgraph-instructions.mmd";

    /// <summary>The node id of the math extras, and of the group every host-function node hangs from.</summary>
    internal const string MathExtrasNodeId = "V7";

    internal const string HostNodeId = "HOST";

    private static readonly Lazy<string> Diagram = new(Load);

    // VALS -.->|only if enabled| V7["Math extras<br/>..."]  (the node is defined by its edge line)
    private static readonly Regex MathExtrasLine = new(
        @"^(?<indent>[ \t]*)VALS[ \t]*-\.->\|only if enabled\|[ \t]*" + MathExtrasNodeId + @"\[",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // The sentence of the plan node that describes the envelope and the background mode; with AllowBackground off the input is the plan itself.
    private const string BackgroundSentence =
        "send it as {#quot;arguments#quot;: plan} · add #quot;invocation#quot;: {#quot;mode#quot;: #quot;background#quot;} to run it in the background; its result then arrives later as a notification";

    private const string DirectSentence = "send the plan itself as the arguments";

    // The step limit as the diagram states it (the default); the description shows the agent's own MaxSteps.
    private const string StepLimitText = "at most 64 steps";

    private static readonly Regex ValsLine = new(@"^[ \t]*VALS[ \t]*(-->|-\.->)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The embedded diagram, as shipped.</summary>
    internal static string Source => Diagram.Value;

    /// <summary>The tool description for the enabled operators and the host functions (always included).</summary>
    /// <param name="operators">The enabled operators.</param>
    /// <param name="hostFunctions">The host expression functions.</param>
    /// <param name="allowBackground">Whether the tool takes the invocation envelope; off, the description says to send the plan itself and drops the background sentence, as the input schema is then the plain plan.</param>
    /// <param name="maxSteps">The agent's <see cref="ToolGraphSettings.MaxSteps"/>, shown as the step limit; the default gives the diagram's text unchanged.</param>
    public static string Render(
        ToolGraphOperatorSet operators, IReadOnlyCollection<IGraphFunction>? hostFunctions = null, bool allowBackground = true, int maxSteps = 64)
    {
        var diagram = Diagram.Value;
        if (maxSteps != 64)
        {
            if (!diagram.Contains(StepLimitText, StringComparison.Ordinal))
                throw new InvalidOperationException("The tool graph diagram has no step limit to replace.");
            diagram = diagram.Replace(StepLimitText, $"at most {maxSteps} steps", StringComparison.Ordinal);
        }
        if (!allowBackground)
        {
            if (!diagram.Contains(BackgroundSentence, StringComparison.Ordinal))
                throw new InvalidOperationException("The tool graph diagram has no envelope and background sentence to replace.");
            diagram = diagram.Replace(BackgroundSentence, DirectSentence, StringComparison.Ordinal);
        }

        var lines = diagram.Split('\n').ToList();

        var mathIndex = lines.FindIndex(static line => MathExtrasLine.IsMatch(line));
        if (mathIndex < 0)
            throw new InvalidOperationException(
                $"The tool graph diagram has no math extras node: expected a line 'VALS -.->|only if enabled| {MathExtrasNodeId}[...]'.");
        if (operators.IncludeMathExtras)
            lines[mathIndex] = MathExtrasLine.Replace(lines[mathIndex], "${indent}VALS --> " + MathExtrasNodeId + "[", 1);
        else
            lines.RemoveAt(mathIndex);

        if (hostFunctions is { Count: > 0 })
        {
            var lastVals = lines.FindLastIndex(static line => ValsLine.IsMatch(line));
            if (lastVals < 0)
                throw new InvalidOperationException("The tool graph diagram has no 'VALS' edge to hang the host functions from.");
            if (lines.Any(static line => line.Contains(HostNodeId + "[", StringComparison.Ordinal)))
                throw new InvalidOperationException($"The tool graph diagram already uses the node id '{HostNodeId}'.");
            lines.Insert(lastVals + 1, "    " + HostNodeId + "[\"" + HostNodeText(hostFunctions) + "\"]");
            lines.Insert(lastVals + 2, "    VALS --> " + HostNodeId);
        }

        return string.Join('\n', lines);
    }

    /// <summary>The tool description with its size, for measurement.</summary>
    public static ToolGraphDescription Describe(
        ToolGraphOperatorSet operators, IReadOnlyCollection<IGraphFunction>? hostFunctions = null, bool allowBackground = true, int maxSteps = 64)
    {
        var text = Render(operators, hostFunctions, allowBackground, maxSteps);
        var bytes = Encoding.UTF8.GetByteCount(text);
        return new ToolGraphDescription(text, bytes, bytes / 4);
    }

    private static string HostNodeText(IReadOnlyCollection<IGraphFunction> functions)
    {
        var entries = functions
            .Select(static function => function.Descriptor ?? throw new ArgumentException("A function needs a descriptor.", nameof(functions)))
            .OrderBy(static descriptor => descriptor.Name, StringComparer.Ordinal)
            .Select(static descriptor => Escape(descriptor.Name) + ": [" + Arguments(descriptor) + "]");
        return "Host functions<br/>" + string.Join(" · ", entries);
    }

    // Operand types stand in for names (a descriptor has none); "?" marks an optional one and "..." an open end.
    private static string Arguments(OperatorDescriptor descriptor)
    {
        var shown = descriptor.MaxArity ?? Math.Max(descriptor.MinArity, descriptor.Operands.Count);
        var parts = new List<string>();
        for (var i = 0; i < shown; i++)
            parts.Add(Escape(TypeWord(descriptor.OperandType(i))) + (i >= descriptor.MinArity ? "?" : ""));
        if (descriptor.MaxArity is null)
            parts.Add("...");
        return string.Join(", ", parts);
    }

    private static string TypeWord(ExpressionTypes type) => type switch
    {
        ExpressionTypes.Boolean => "bool",
        ExpressionTypes.Number => "n",
        ExpressionTypes.Text => "text",
        ExpressionTypes.DateTime => "dateTime",
        ExpressionTypes.Date => "date",
        ExpressionTypes.Duration => "duration",
        ExpressionTypes.List => "list",
        ExpressionTypes.Object => "object",
        _ => "x",
    };

    private static string Escape(string text) =>
        text.Replace("\"", "#quot;", StringComparison.Ordinal).Replace("<", "#lt;", StringComparison.Ordinal).Replace(">", "#gt;", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string Load()
    {
        using var stream = typeof(ToolGraphInstructions).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded resource '{ResourceName}' is missing from {typeof(ToolGraphInstructions).Assembly.GetName().Name}.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
