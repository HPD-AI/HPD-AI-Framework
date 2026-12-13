using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Tests.Helpers;
using HPD.Graph.Abstractions.Expressions;
using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Artifacts;
using HPD.Graph.Abstractions.Caching;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Validation;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Validation;
using RuntimeGraph = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Tests.V21;

public sealed class GraphConfigExporterTests
{
    private readonly GraphConfigExporter _exporter = new();

    [Fact]
    public void Export_RuntimeGraph_PreservesGraphLevelSettings()
    {
        var graph = CreateRuntimeGraph();

        var config = _exporter.Export(graph);

        config.GraphId.Should().Be("runtime");
        config.GraphVersion.Should().Be("2.0.0");
        config.Name.Should().Be("Runtime Graph");
        config.EntryNodeId.Should().Be("START");
        config.ExitNodeId.Should().Be("END");
        config.MaxIterations.Should().Be(12);
        config.ExecutionTimeout.Should().Be(TimeSpan.FromMinutes(3));
        config.CloningPolicy.Should().Be(CloningPolicyConfig.NeverClone);
        config.IterationOptions.StopOnConvergence.Should().BeFalse();
        config.Metadata.Should().Contain("owner", "runtime");
    }

    [Fact]
    public void Export_OmitsEntryAndExitNodes_FromNodeDictionary()
    {
        var config = _exporter.Export(CreateRuntimeGraph());

        config.Nodes.Should().ContainKey("work");
        config.Nodes.Should().NotContainKey("START");
        config.Nodes.Should().NotContainKey("END");
    }

    [Fact]
    public void Export_NodeSettings_AreMapped()
    {
        var config = _exporter.Export(CreateRuntimeGraph());

        var node = config.Nodes["work"];
        node.Id.Should().Be("work");
        node.Name.Should().Be("Work");
        node.Type.Should().Be(NodeKindConfig.Handler);
        node.HandlerName.Should().Be("work_handler");
        node.Timeout.Should().Be(TimeSpan.FromSeconds(20));
        node.RetryPolicy!.MaxAttempts.Should().Be(4);
        node.RetryPolicy.InitialDelay.Should().Be(TimeSpan.FromSeconds(1));
        node.RetryPolicy.Strategy.Should().Be(BackoffStrategyConfig.Linear);
        node.RetryPolicy.MaxDelay.Should().Be(TimeSpan.FromSeconds(9));
        node.RetryPolicy.RetryableExceptionTypeNames.Should().Contain(t => t.Contains("TimeoutException"));
        node.ErrorPolicy!.Mode.Should().Be(PropagationModeConfig.ExecuteFallback);
        node.ErrorPolicy.FallbackNodeId.Should().Be("fallback");
        node.MaxExecutions.Should().Be(3);
        node.MaxParallelExecutions.Should().Be(2);
        node.OutputPortCount.Should().Be(2);
        node.Artifacts!.ProducesArtifact.Should().Be("runtime/output");
        node.Artifacts.RequiresArtifacts.Should().ContainSingle("runtime/input");
        node.Partitions!.Type.Should().Be(PartitionKindConfig.Static);
        node.Partitions.Definition!.Value.GetProperty("keys").EnumerateArray().Select(e => e.GetString()).Should().Equal("a", "b");
        node.PartitionDependencies!.Type.Should().Be(PartitionDependencyMappingKindConfig.MonthlyFromDaily);
        node.Cache!.Strategy.Should().Be("Inputs");
        node.Cache.Ttl.Should().Be(TimeSpan.FromSeconds(30));
        node.Cache.Invalidation.Should().Be("Never");
        node.ArtifactNamespace.Should().Equal("ns", "child");
        node.InputSchemas.Should().ContainKey("name");
        node.InputSchemas!["name"].TypeName.Should().Contain("System.String");
        node.InputSchemas["name"].Constraints!.Value.GetProperty("type").GetString().Should().Be("stringLength");
        node.InputSchemas["name"].Constraints!.Value.GetProperty("minLength").GetInt32().Should().Be(1);
        node.InputSchemas["name"].Constraints!.Value.GetProperty("maxLength").GetInt32().Should().Be(80);
        node.Metadata.Should().Contain("kind", "test");
    }

    [Fact]
    public void Export_CustomPrimitiveDescriptors_AreMapped()
    {
        var arguments = JsonDocument.Parse("""{"prefix":"HPD-"}""").RootElement.Clone();
        var graph = CreateRuntimeGraph() with
        {
            Nodes =
            [
                StartNode(),
                WorkNode() with
                {
                    PartitionDependencies = PartitionDependencyMapping.Custom(
                        "window",
                        JsonDocument.Parse("""{"days":7}""").RootElement.Clone(),
                        key => [key]),
                    InputSchemas = new Dictionary<string, InputSchema>
                    {
                        ["code"] = new()
                        {
                            Type = typeof(string),
                            Validator = InputValidators.Custom("starts-with", arguments, new PrefixValidator("HPD-"))
                        }
                    }
                },
                EndNode()
            ]
        };

        var node = _exporter.Export(graph).Nodes["work"];

        node.PartitionDependencies!.Custom!.Name.Should().Be("window");
        node.PartitionDependencies.Custom.Arguments!.Value.GetProperty("days").GetInt32().Should().Be(7);
        node.InputSchemas!["code"].Constraints!.Value.GetProperty("type").GetString().Should().Be("custom");
        node.InputSchemas["code"].Constraints!.Value.GetProperty("name").GetString().Should().Be("starts-with");
        node.InputSchemas["code"].Constraints!.Value.GetProperty("arguments").GetProperty("prefix").GetString().Should().Be("HPD-");
    }

    [Fact]
    public void Export_NodeConfigJson_BecomesJsonObject()
    {
        var config = _exporter.Export(CreateRuntimeGraph());

        var nodeConfig = config.Nodes["work"].Config;

        nodeConfig.Should().NotBeNull();
        nodeConfig!.Value.GetProperty("path").GetString().Should().Be("/tmp");
        nodeConfig.Value.GetProperty("count").GetInt32().Should().Be(5);
    }

    [Fact]
    public void Export_NodeValueSlot_BecomesRawJson()
    {
        var graph = CreateRuntimeGraph() with
        {
            Nodes =
            [
                StartNode(),
                new Node
                {
                    Id = "work",
                    Name = "Work",
                    Type = NodeType.Handler,
                    HandlerName = "work_handler",
                    Config = JsonDocument.Parse("""["a","b"]""").RootElement.Clone()
                },
                EndNode()
            ]
        };

        var config = _exporter.Export(graph);

        config.Nodes["work"].Config!.Value.ValueKind.Should().Be(JsonValueKind.Array);
        config.Nodes["work"].Config!.Value.GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void Export_EdgeSettings_AreMapped()
    {
        var config = _exporter.Export(CreateRuntimeGraph());

        var edge = config.Edges.Single(e => e.From == "START" && e.To == "work");
        edge.FromPort.Should().Be(1);
        edge.ToPort.Should().Be(2);
        edge.Priority.Should().Be(8);
        edge.Delay.Should().Be(TimeSpan.FromSeconds(3));
        edge.CloningPolicy.Should().Be(CloningPolicyConfig.AlwaysClone);
        edge.RetryPolicy!.RetryInterval.Should().Be(TimeSpan.FromSeconds(6));
        edge.RetryPolicy.MaxRetries.Should().Be(10);
        edge.RetryPolicy.MaxWaitTime.Should().Be(TimeSpan.FromMinutes(2));
        edge.RetryPolicy.ExhaustedBehavior.Should().Be(EdgeRetryExhaustedBehaviorConfig.SkipNode);
        edge.Metadata.Should().Contain("edge", "metadata");
    }

    [Theory]
    [InlineData("""{"equals": [{"path": "field"}, 1]}""")]
    [InlineData("""{"in": [{"path": "field"}, {"literal": [1, 2]}]}""")]
    [InlineData("""{"matches": [{"path": "field"}, "^a", {"options": "ignoreCase,multiline"}]}""")]
    [InlineData("""{"all": [{"exists": [{"path": "a"}]}, {"isNotEmpty": [{"path": "b"}]}]}""")]
    [InlineData("""{"any": [{"exists": [{"path": "a"}]}, {"exists": [{"path": "b"}]}]}""")]
    [InlineData("""{"not": [{"exists": [{"path": "a"}]}]}""")]
    public void Export_WritesTheConditionExpression(string json)
    {
        var graph = CreateSingleConditionGraph(Expr.Parse(json));

        var config = _exporter.Export(graph);

        config.Edges.Single().When.Should().Be(Expr.Parse(json));
        config.Edges.Single().Upstream.Should().BeNull();
        config.Edges.Single().IsDefault.Should().BeFalse();
    }

    [Fact]
    public void Export_WritesUpstreamRulesAndDefaults()
    {
        var graph = CreateSingleConditionGraph(Expr.Parse("""{"isTrue": {"path": "ok"}}""")) with
        {
            Edges =
            [
                new Edge { From = "START", To = "work", Upstream = UpstreamRule.AllDoneOneSuccess, When = Expr.Parse("""{"isTrue": {"path": "ok"}}""") },
                new Edge { From = "START", To = "END", IsDefault = true }
            ]
        };

        var edges = _exporter.Export(graph).Edges;

        edges[0].Upstream.Should().Be(UpstreamRule.AllDoneOneSuccess);
        edges[0].When.Should().Be(Expr.Parse("""{"isTrue": {"path": "ok"}}"""));
        edges[1].IsDefault.Should().BeTrue();
        edges[1].When.Should().BeNull();
    }

    [Fact]
    public void Export_CompileExportCompile_GivesTheSameExpressions()
    {
        var graph = CreateSingleConditionGraph(Expr.Parse(
            """{"all": [{"gt": [{"path": "a.count"}, 9007199254740993]}, {"equals": [{"path": "s"}, "open", {"ignoreCase": true}]}, {"contains": [{"path": "l"}, {"literal": {"k": [1, 2.50]}}]}]}""")) with
        {
            Nodes = [StartNode(), new Node { Id = "work", Name = "Work", Type = NodeType.Handler, HandlerName = "work_handler" }, EndNode()]
        };

        var first = new GraphConfigCompiler().Compile(_exporter.Export(graph));
        var json = JsonSerializer.Serialize(_exporter.Export(first), GraphJsonUtilities.DefaultOptions);
        var second = new GraphConfigCompiler().Compile(JsonSerializer.Deserialize<GraphConfig>(json, GraphJsonUtilities.DefaultOptions)!);

        second.Edges.Single().When.Should().Be(graph.Edges.Single().When);
        json.Should().Contain("9007199254740993");
    }

    [Fact]
    public void Export_EdgeRetryPolicy_WithRuntimePredicate_Throws()
    {
        var graph = CreateRuntimeGraph() with
        {
            Edges =
            [
                new Edge
                {
                    From = "START",
                    To = "work",
                    RetryPolicy = new EdgeRetryPolicy
                    {
                        RetryInterval = TimeSpan.FromSeconds(1),
                        RetryCondition = _ => Task.FromResult(true)
                    }
                }
            ]
        };

        var act = () => _exporter.Export(graph);

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*edge retry predicates cannot be exported*");
    }

    [Fact]
    public void Export_ErrorPolicy_WithRuntimePredicate_Throws()
    {
        var graph = CreateRuntimeGraph() with
        {
            Nodes =
            [
                StartNode(),
                new Node
                {
                    Id = "work",
                    Name = "Work",
                    Type = NodeType.Handler,
                    HandlerName = "work_handler",
                    ErrorPolicy = new ErrorPropagationPolicy
                    {
                        Mode = PropagationMode.Isolate,
                        ShouldPropagate = _ => true
                    }
                },
                EndNode()
            ]
        };

        var act = () => _exporter.Export(graph);

        act.Should().Throw<NotSupportedException>()
            .WithMessage("*error propagation predicates cannot be exported*");
    }

    [Fact]
    public void ToConfig_Extension_ExportsGraph()
    {
        var config = CreateRuntimeGraph().ToConfig();

        config.GraphId.Should().Be("runtime");
    }

    [Fact]
    public void ExportThenCompile_RoundTripsSupportedRuntimeShape()
    {
        var graph = CreateRuntimeGraph();

        var config = graph.ToConfig();
        var roundTrip = config.ToGraph();

        roundTrip.Id.Should().Be(graph.Id);
        roundTrip.Name.Should().Be(graph.Name);
        roundTrip.Nodes.Select(n => n.Id).Should().BeEquivalentTo(graph.Nodes.Select(n => n.Id));
        roundTrip.Edges.Should().HaveCount(graph.Edges.Count);
    }

    private RuntimeGraph CreateRuntimeGraph()
    {
        return new RuntimeGraph
        {
            Id = "runtime",
            Name = "Runtime Graph",
            Version = "2.0.0",
            EntryNodeId = "START",
            ExitNodeId = "END",
            MaxIterations = 12,
            ExecutionTimeout = TimeSpan.FromMinutes(3),
            CloningPolicy = CloningPolicy.NeverClone,
            IterationOptions = new IterationOptions
            {
                EnableAutoConvergence = false
            },
            Metadata = new Dictionary<string, string> { ["owner"] = "runtime" },
            Nodes = [StartNode(), WorkNode(), FallbackNode(), EndNode()],
            Edges =
            [
                new Edge
                {
                    From = "START",
                    To = "work",
                    FromPort = 1,
                    ToPort = 2,
                    Priority = 8,
                    Delay = TimeSpan.FromSeconds(3),
                    CloningPolicy = CloningPolicy.AlwaysClone,
                    RetryPolicy = new EdgeRetryPolicy
                    {
                        RetryInterval = TimeSpan.FromSeconds(6),
                        MaxRetries = 10,
                        MaxWaitTime = TimeSpan.FromMinutes(2),
                        ExhaustedBehavior = EdgeRetryExhaustedBehavior.SkipNode
                    },
                    When = Expr.Op("equals", Expr.P("status"), Expr.V("ready")),
                    Metadata = new Dictionary<string, string> { ["edge"] = "metadata" }
                },
                new Edge { From = "work", To = "END" }
            ]
        };
    }

    private static RuntimeGraph CreateSingleConditionGraph(Expression condition)
    {
        return new RuntimeGraph
        {
            Id = "condition",
            Name = "Condition",
            EntryNodeId = "START",
            ExitNodeId = "END",
            Nodes = [StartNode(), WorkNode(), EndNode()],
            Edges = [new Edge { From = "START", To = "work", When = condition }]
        };
    }

    private static Node StartNode() => new()
    {
        Id = "START",
        Name = "Start",
        Type = NodeType.Start
    };

    private static Node EndNode() => new()
    {
        Id = "END",
        Name = "End",
        Type = NodeType.End
    };

    private static Node WorkNode() => new()
    {
        Id = "work",
        Name = "Work",
        Type = NodeType.Handler,
        HandlerName = "work_handler",
        Config = JsonDocument.Parse("""{"path":"/tmp","count":5}""").RootElement.Clone(),
        Timeout = TimeSpan.FromSeconds(20),
        RetryPolicy = new RetryPolicy
        {
            MaxAttempts = 4,
            InitialDelay = TimeSpan.FromSeconds(1),
            Strategy = BackoffStrategy.Linear,
            MaxDelay = TimeSpan.FromSeconds(9),
            RetryableExceptions = [typeof(TimeoutException)]
        },
        ErrorPolicy = new ErrorPropagationPolicy
        {
            Mode = PropagationMode.ExecuteFallback,
            FallbackNodeId = "fallback",
            ExhaustionMode = PropagationMode.Isolate
        },
        OutputContract = AnswerContract(),
        MaxExecutions = 3,
        MaxParallelExecutions = 2,
        OutputPortCount = 2,
        ProducesArtifact = ArtifactKey.Parse("runtime/output"),
        RequiresArtifacts = [ArtifactKey.Parse("runtime/input")],
        Partitions = StaticPartitionDefinition.FromKeys("a", "b"),
        PartitionDependencies = PartitionDependencyMapping.MonthlyFromDaily(),
        Cache = new CacheOptions
        {
            Strategy = CacheKeyStrategy.Inputs,
            Ttl = TimeSpan.FromSeconds(30),
            Invalidation = CacheInvalidation.Never
        },
        ArtifactNamespace = ["ns", "child"],
        InputSchemas = new Dictionary<string, InputSchema>
        {
            ["name"] = new()
            {
                Type = typeof(string),
                Required = true,
                Validator = InputValidators.StringLength(1, 80)
            }
        },
        Metadata = new Dictionary<string, string> { ["kind"] = "test" }
    };

    private static Node FallbackNode() => new()
    {
        Id = "fallback",
        Name = "Fallback",
        Type = NodeType.Handler,
        HandlerName = "fallback_handler",
        RecoveryOnly = true,
        OutputContract = AnswerContract()
    };

    private static NodeOutputContract AnswerContract() => new()
    {
        Values =
        [
            new OutputValueContract
            {
                Key = "answer",
                TypeName = typeof(string).AssemblyQualifiedName!,
                RuntimeType = typeof(string)
            }
        ]
    };

    private sealed class PrefixValidator(string prefix) : IInputValidator
    {
        public ValidationResult Validate(string inputName, object? value)
        {
            return value is string text && text.StartsWith(prefix, StringComparison.Ordinal)
                ? ValidationResult.Success()
                : ValidationResult.Failure($"{inputName} must start with {prefix}");
        }
    }
}
