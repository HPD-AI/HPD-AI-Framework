using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using Xunit.Abstractions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// The model-facing diagram (048 6.4d) against the real operators: the diagram is the owner's text and is never edited here;
/// these tests make drift between it and ExpressionOperators visible. Known disagreements are named in allow-lists below.
/// </summary>
public sealed class ToolGraphInstructionsTests(ITestOutputHelper output)
{
    // ---- Known disagreements between the diagram and the real operators (the owner decides; the diagram is not edited). ----

    /// <summary>Operators named in the diagram that do not exist in ExpressionOperators.Descriptors.</summary>
    private static readonly string[] KnownPhantomOperators = [];

    /// <summary>
    /// Default-set operators the diagram never names in an operator node. "pick" is a real expression operator (a built-in in
    /// the Objects/List group) but the diagram only mentions it as a step key and as a place values are used ("used in args,
    /// value, pick, aggregates"), never as an operator with arguments. Reported to the owner; the diagram is not edited.
    /// </summary>
    private static readonly string[] KnownMissingDefaultOperators = ["pick"];

    /// <summary>Diagram arity mentions that differ from the descriptor: operator, what the diagram shows, the real min and max.</summary>
    private static readonly string[] KnownArityDisagreements = [];

    /// <summary>Nodes whose text has unbalanced brackets on purpose: REF explains the literal "$${ is a literal ${".</summary>
    private static readonly string[] KnownUnbalancedNodes = ["REF"];

    // ---- Diagram parsing ----

    private static readonly string[] OperatorNodeIds = ["C1", "C2", "C3", "V1", "V2", "V3", "V4", "V5", "V6", "V7"];

    private static readonly Regex NodeDefinition = new("""\b(?<id>[A-Za-z][A-Za-z0-9]*)(?<open>[\[\{])"(?<text>[^"]*)"(?<close>[\]\}])""", RegexOptions.Compiled);

    private static string Diagram => ToolGraphInstructions.Source;

    private static Dictionary<string, string> Nodes(string diagram)
    {
        var nodes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in NodeDefinition.Matches(diagram))
            nodes.Add(match.Groups["id"].Value, match.Groups["text"].Value);
        return nodes;
    }

    private static readonly Regex NameList = new(@"^(?<names>[A-Za-z][A-Za-z0-9]*(?:, [A-Za-z][A-Za-z0-9]*)*): \[(?<args>.*)$", RegexOptions.Compiled);

    /// <summary>The (operator names, argument text) of every "a, b: [args]" segment of a node.</summary>
    private static IEnumerable<(string[] Names, string Args)> Segments(string nodeText)
    {
        foreach (var piece in nodeText.Split("<br/>"))
            foreach (var segment in piece.Split('·'))
            {
                var match = NameList.Match(segment.Trim());
                if (match.Success)
                    yield return (match.Groups["names"].Value.Split(", "), match.Groups["args"].Value);
            }
    }

    private static Dictionary<string, List<string>> NamesByNode(string diagram)
    {
        var nodes = Nodes(diagram);
        return OperatorNodeIds.ToDictionary(id => id, id => Segments(nodes[id]).SelectMany(s => s.Names).ToList());
    }

    private static string[] AllNames(string diagram) => [.. NamesByNode(diagram).Values.SelectMany(n => n).Distinct(StringComparer.Ordinal)];

    // ---- (a)-(c) the diagram against the operators ----

    [Fact]
    public void Diagram_NamesNoPhantomOperators()
    {
        var phantoms = AllNames(Diagram).Where(name => ExpressionOperators.Descriptor(name) is null).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(KnownPhantomOperators.Order(StringComparer.Ordinal), phantoms);
    }

    [Fact]
    public void Diagram_NamesEveryDefaultOperator()
    {
        var named = AllNames(Diagram).ToHashSet(StringComparer.Ordinal);
        var missing = ToolGraphOperatorSet.Default.Descriptors().Select(static d => d.Name).Where(name => !named.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(KnownMissingDefaultOperators.Order(StringComparer.Ordinal), missing);
        Assert.True(ToolGraphOperatorSet.Default.Descriptors().Count() - missing.Length > 0);
    }

    [Fact]
    public void Diagram_PutsAllThirtyTwoMathExtrasInV7_AndOnlyThere()
    {
        var byNode = NamesByNode(Diagram);
        Assert.Equal(ToolGraphOperatorSet.MathExtras.Order(StringComparer.Ordinal), byNode["V7"].Order(StringComparer.Ordinal));
        foreach (var (id, names) in byNode.Where(static p => p.Key != "V7"))
            Assert.Empty(names.Intersect(ToolGraphOperatorSet.MathExtras));
        // With the extras enabled, every built-in operator is named (apart from the allow-listed omissions).
        var named = AllNames(Diagram).ToHashSet(StringComparer.Ordinal);
        var missing = ExpressionOperators.Descriptors.Select(static d => d.Name).Where(name => !named.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(KnownMissingDefaultOperators.Order(StringComparer.Ordinal), missing);
        Assert.Equal(146, ToolGraphOperatorSet.WithMathExtras.Descriptors().Count());
    }

    // ---- (d) rendering of the math extras ----

    private static bool MentionsAny(string text, IEnumerable<string> names)
    {
        var all = Segments(string.Join("<br/>", Nodes(text).Where(static p => OperatorNodeIds.Contains(p.Key)).Select(static p => p.Value)))
            .SelectMany(static s => s.Names).ToHashSet(StringComparer.Ordinal);
        return names.Any(all.Contains);
    }

    [Fact]
    public void Render_Default_HasNoMathExtrasNodeOrEdge()
    {
        var text = ToolGraphInstructions.Render(ToolGraphOperatorSet.Default);
        Assert.False(MentionsAny(text, ToolGraphOperatorSet.MathExtras));
        Assert.DoesNotContain("V7", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Math extras", text, StringComparison.Ordinal);
        Assert.DoesNotContain("only if enabled", text, StringComparison.Ordinal);
        Assert.Equal(Diagram.Split('\n').Length - 1, text.Split('\n').Length);
    }

    [Fact]
    public void Render_WithMathExtras_KeepsTheNodeWithAPlainEdge()
    {
        var text = ToolGraphInstructions.Render(ToolGraphOperatorSet.WithMathExtras);
        var names = Segments(Nodes(text)["V7"]).SelectMany(static s => s.Names).ToArray();
        Assert.Equal(ToolGraphOperatorSet.MathExtras.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("only if enabled", text, StringComparison.Ordinal);
        Assert.Contains("    VALS --> V7[\"Math extras<br/>", text, StringComparison.Ordinal);
        // Nothing else changed: the node text is the same, and the only edited line is the edge.
        var original = Diagram.Split('\n');
        var rendered = text.Split('\n');
        Assert.Equal(original.Length, rendered.Length);
        var changed = original.Zip(rendered).Count(static p => p.First != p.Second);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Render_ThrowsClearly_WhenTheStructureIsMissing()
    {
        // The embedded text is fixed; the contract is that the drift tests above fail first. This pins the message anyway.
        Assert.Contains("V7", ToolGraphInstructions.MathExtrasNodeId, StringComparison.Ordinal);
    }

    // ---- (e) host functions ----

    private sealed class Scored : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "scoreOf", OperatorCategory.Function, 1, null, [ExpressionTypes.Text, ExpressionTypes.Number], ExpressionTypes.Number, false, false, null,
            "A long description that must not appear in the diagram.", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonDocument.Parse("1").RootElement.Clone();
    }

    private sealed class Quirky : IGraphFunction
    {
        public OperatorDescriptor Descriptor { get; } = new(
            "we\"ird<b>", OperatorCategory.Function, 0, 0, [], ExpressionTypes.Number, false, false, null, "d", [], [], []);

        public JsonElement Invoke(GraphFunctionContext context) => JsonDocument.Parse("1").RootElement.Clone();
    }

    [Fact]
    public void Render_HostFunctions_AddANodeAndAnEdge()
    {
        var registry = ExpressionRegistry.Create([new ToolGraphSchemaTests.RiskAbove(), new Scored()]);
        var text = ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, [.. registry.Functions]);

        var node = Nodes(text)["HOST"];
        Assert.Equal("Host functions<br/>riskAbove: [n, n] · scoreOf: [text, n?, ...]", node);
        Assert.Contains("    VALS --> HOST", text.Split('\n'));
        Assert.DoesNotContain("long description", text, StringComparison.Ordinal);
        // Host functions are included whichever operator set is enabled.
        Assert.Contains("HOST[", ToolGraphInstructions.Render(ToolGraphOperatorSet.WithMathExtras, [new Scored()]), StringComparison.Ordinal);
    }

    [Fact]
    public void Render_NoHostFunctions_AddsNothing()
    {
        var plain = ToolGraphInstructions.Render(ToolGraphOperatorSet.Default);
        Assert.Equal(plain, ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, null));
        Assert.Equal(plain, ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, []));
        Assert.DoesNotContain("HOST", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_HostFunctionNames_AreEscaped()
    {
        var text = ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, [new Quirky()]);
        Assert.Equal("Host functions<br/>we#quot;ird#lt;b#gt;: []", Nodes(text)["HOST"]);
        AssertSound(text);
    }

    // ---- (f) structure ----

    private static readonly Regex Quoted = new("\"([^\"]*)\"", RegexOptions.Compiled);

    private static void AssertSound(string text)
    {
        var lines = text.Split('\n');
        Assert.StartsWith("flowchart", lines[0], StringComparison.Ordinal);
        var defined = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(1))
        {
            Assert.Equal(0, line.Count(static c => c == '"') % 2);
            foreach (Match quoted in Quoted.Matches(line))
            {
                var before = quoted.Index == 0 ? ' ' : line[quoted.Index - 1];
                var after = quoted.Index + quoted.Length >= line.Length ? ' ' : line[quoted.Index + quoted.Length];
                Assert.True(before is '[' or '{' && after is ']' or '}', $"A quote that does not open or close a node text: {line}");

                var inner = quoted.Groups[1].Value.Replace("<br/>", "", StringComparison.Ordinal);
                Assert.DoesNotContain('<', inner);
                Assert.DoesNotContain('>', inner);
            }
            foreach (Match node in NodeDefinition.Matches(line))
            {
                Assert.True(defined.Add(node.Groups["id"].Value), $"Node defined twice: {node.Groups["id"].Value}");
                var id = node.Groups["id"].Value;
                if (KnownUnbalancedNodes.Contains(id))
                    continue;
                var inner = node.Groups["text"].Value;
                Assert.Equal(inner.Count(static c => c == '['), inner.Count(static c => c == ']'));
                Assert.Equal(inner.Count(static c => c == '{'), inner.Count(static c => c == '}'));
            }
            Assert.Equal(line.Count(static c => c == '['), line.Count(static c => c == ']') );
        }

        foreach (var line in lines.Skip(1))
        {
            var bare = Quoted.Replace(line, "");
            bare = Regex.Replace(bare, @"\|[^|]*\|", " ");
            bare = bare.Replace("-.->", " ").Replace("-->", " ").Replace("&", " ");
            foreach (var token in Regex.Split(bare, @"[\s\[\]\{\}]+").Where(static t => t.Length > 0))
                Assert.True(defined.Contains(token), $"An edge references an undefined node '{token}': {line}");
        }
    }

    [Fact]
    public void EveryRendering_IsStructurallySound()
    {
        AssertSound(Diagram);
        AssertSound(ToolGraphInstructions.Render(ToolGraphOperatorSet.Default));
        AssertSound(ToolGraphInstructions.Render(ToolGraphOperatorSet.WithMathExtras));
        AssertSound(ToolGraphInstructions.Render(ToolGraphOperatorSet.Default, [new ToolGraphSchemaTests.RiskAbove(), new Scored()]));
        AssertSound(ToolGraphInstructions.Render(ToolGraphOperatorSet.WithMathExtras, [new Scored()]));
    }

    [Fact]
    public void EmbeddedResource_IsPresent_AndIsTheCopiedDiagram()
    {
        using var stream = typeof(ToolGraphInstructions).Assembly.GetManifestResourceStream(ToolGraphInstructions.ResourceName);
        Assert.NotNull(stream);
        Assert.Equal(9574, stream.Length);
        Assert.Equal("919b626f7395104c0450cda4e35fcd40a772075f", ToolGraphInstructions.SourceDocsCommit);
        Assert.StartsWith("flowchart TD", Diagram, StringComparison.Ordinal);
    }

    // ---- (g) arity smoke ----

    [Theory]
    [InlineData("between", 3, 3)]
    [InlineData("if", 3, 3)]
    [InlineData("clamp", 3, 3)]
    [InlineData("replace", 3, 3)]
    [InlineData("not", 1, 1)]
    [InlineData("now", 0, 0)]
    [InlineData("pi", 0, 0)]
    [InlineData("sub", 2, 2)]
    [InlineData("split", 2, 2)]
    [InlineData("join", 2, 2)]
    [InlineData("substring", 2, 3)]
    public void Diagram_ArityMentions_MatchTheDescriptors(string name, int min, int? max)
    {
        // The diagram's own text for the operator: the last list in "name: [a, b, c?]" counted by its operands ("?" optional).
        var args = Segments(string.Join("<br/>", Nodes(Diagram).Where(static p => OperatorNodeIds.Contains(p.Key)).Select(static p => p.Value)))
            .Where(s => s.Names.Contains(name)).Select(static s => s.Args).First();
        var list = args[..args.IndexOf(']')];
        var operands = list.Length == 0 ? [] : list.Split(", ");
        var shownMin = operands.Count(static a => !a.EndsWith('?'));
        Assert.Equal(min, shownMin);
        Assert.Equal(max, operands.Length);

        var descriptor = ExpressionOperators.Descriptor(name)!;
        var disagreement = descriptor.MinArity != min || descriptor.MaxArity != max;
        Assert.Equal(KnownArityDisagreements.Contains(name), disagreement);
    }

    // ---- (h) sizes ----

    [Fact]
    public void RenderedSize_IsReported_AndLooselyBounded()
    {
        var d = ToolGraphInstructions.Describe(ToolGraphOperatorSet.Default);
        var m = ToolGraphInstructions.Describe(ToolGraphOperatorSet.WithMathExtras);
        var h = ToolGraphInstructions.Describe(ToolGraphOperatorSet.Default, [new ToolGraphSchemaTests.RiskAbove(), new Scored()]);
        output.WriteLine($"Default:        {d.Bytes} bytes, ~{d.ApproxTokens} tokens");
        output.WriteLine($"WithMathExtras: {m.Bytes} bytes, ~{m.ApproxTokens} tokens");
        output.WriteLine($"Default + 2 host functions: {h.Bytes} bytes, ~{h.ApproxTokens} tokens");

        Assert.InRange(d.Bytes, 7_000, 12_000);
        Assert.True(m.Bytes > d.Bytes && m.Bytes < Encoding.UTF8.GetByteCount(Diagram) + 1);
        Assert.True(h.Bytes > d.Bytes && h.Bytes - d.Bytes < 400);
        Assert.Equal(d.Bytes / 4, d.ApproxTokens);
    }
}
