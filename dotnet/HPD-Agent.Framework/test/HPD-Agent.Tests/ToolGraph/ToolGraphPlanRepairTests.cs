using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>Plan repair (048 section 8.3): each synonym, spelling and shorthand, reserved-name renames, idempotence.</summary>
public sealed class ToolGraphPlanRepairTests
{
    private static ToolGraphRepairResult Repair(string plan)
    {
        using var document = JsonDocument.Parse(plan);
        return ToolGraphPlanRepair.Repair(document.RootElement.Clone());
    }

    private static string Wrap(string steps) => "{\"steps\":[" + steps + "]}";

    private static void AssertSame(string expected, JsonElement actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual.GetRawText())),
            $"expected {expected}\n  actual {actual.GetRawText()}");

    private static ToolGraphRepairResult AssertRepairs(string steps, string expected)
    {
        var result = Repair(Wrap(steps));
        AssertSame(Wrap(expected), result.Plan);
        Assert.NotEmpty(result.Applied);
        // Idempotent: repairing the repaired plan changes nothing.
        var again = ToolGraphPlanRepair.Repair(result.Plan);
        Assert.Empty(again.Applied);
        AssertSame(result.Plan.GetRawText(), again.Plan);
        return result;
    }

    [Theory]
    // key synonyms
    [InlineData("""{"tool":"Raw"}""", """{"call":"Raw"}""")]
    [InlineData("""{"call":"AddComment","arguments":{"id":"a","text":"b"}}""", """{"call":"AddComment","args":{"id":"a","text":"b"}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","depends_on":["a"]}""", """{"id":"a","call":"Raw"},{"call":"Raw","after":["a"]}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","if":{"isTrue":["${a}"]}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"isTrue":["${a}"]}}""")]
    [InlineData("""{"choose":[{"if":{"isTrue":[true]},"steps":[]},{"else":true,"steps":[]}]}""", """{"choose":[{"when":{"isTrue":[true]},"steps":[]},{"otherwise":true,"steps":[]}]}""")]
    [InlineData("""{"steps":[{"tool":"Raw"}],"onError":{"fallback":[{"tool":"Raw"}]}}""", """{"steps":[{"call":"Raw"}],"onError":{"fallback":[{"call":"Raw"}]}}""")]
    // operator synonyms, case and whitespace, also inside combinators
    [InlineData("""{"call":"Raw","when":{"eq":["${a.x}",1]}}""", """{"call":"Raw","when":{"equals":["${a.x}",1]}}""")]
    [InlineData("""{"call":"Raw","when":{" Equals ":["${a.x}",1]}}""", """{"call":"Raw","when":{"equals":["${a.x}",1]}}""")]
    [InlineData("""{"call":"Raw","when":{"NOTEQUALS":["${a.x}",1]}}""", """{"call":"Raw","when":{"notEquals":["${a.x}",1]}}""")]
    [InlineData("""{"call":"Raw","when":{"ALL":[{"Gt":["${a.x}",1]},{"NOT":{"isnull":["${a.y}"]}}]}}""", """{"call":"Raw","when":{"all":[{"gt":["${a.x}",1]},{"not":{"isNull":["${a.y}"]}}]}}""")]
    // the old reference object, anywhere a value may stand
    [InlineData("""{"call":"AddComment","args":{"id":{"ref":"open.items.0.id"},"text":{"$ref":"open.total"}}}""", """{"call":"AddComment","args":{"id":"${open.items.0.id}","text":"${open.total}"}}""")]
    [InlineData("""{"call":"CloseAll","args":{"ids":[{"ref":"a.x"},{"ref":"a.y"}]}}""", """{"call":"CloseAll","args":{"ids":["${a.x}","${a.y}"]}}""")]
    [InlineData("""{"call":"Raw","when":{"equals":[{"ref":"a.x"},{"ref":"a.y"}]}}""", """{"call":"Raw","when":{"equals":["${a.x}","${a.y}"]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","each":{"ref":"a"}},{"from":{"ref":"a.items"}},{"value":{"ref":"a.total"}}""", """{"id":"a","call":"Raw"},{"call":"Raw","each":"${a}"},{"from":"${a.items}"},{"value":"${a.total}"}""")]
    // other spellings, only where the name starts at a step id
    [InlineData("""{"id":"a","call":"Raw"},{"call":"AddComment","args":{"id":"{{ a.x }}","text":"$a.y"}}""", """{"id":"a","call":"Raw"},{"call":"AddComment","args":{"id":"${a.x}","text":"${a.y}"}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"AddComment","args":{"id":"$5.00","text":"{{nobody.x}}"}}""", null)]
    // a bare path where a reference is required
    [InlineData("""{"id":"open","call":"Raw"},{"from":"open.items"},{"call":"Raw","each":"open.items"},{"from":["open.items","open.more"]}""", """{"id":"open","call":"Raw"},{"from":"${open.items}"},{"call":"Raw","each":"${open.items}"},{"from":["${open.items}","${open.more}"]}""")]
    // show:false is omitted
    [InlineData("""{"call":"Raw","show":false}""", """{"call":"Raw"}""")]
    public void Repairs(string input, string? expected)
    {
        if (expected is null)
        {
            var untouched = Repair(Wrap(input));
            Assert.Empty(untouched.Applied);
            AssertSame(Wrap(input), untouched.Plan);
        }
        else
            AssertRepairs(input, expected);
    }

    [Theory]
    // path-key shorthand
    [InlineData("""{"id":"build","call":"Raw"},{"call":"Raw","when":{"build.status":"Succeeded"}}""", """{"id":"build","call":"Raw"},{"call":"Raw","when":{"equals":["${build.status}","Succeeded"]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.value":{"gt":5}}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"gt":["${a.value}",5]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"${a.x}":1}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"equals":["${a.x}",1]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":{"in":["p","q"]}}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"in":["${a.x}",["p","q"]]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":{"between":[1,9]}}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"between":["${a.x}",1,9]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":{"exists":true}}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"exists":["${a.x}"]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":{"Gt":1,"lte":9}}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"all":[{"gt":["${a.x}",1]},{"lte":["${a.x}",9]}]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":1,"a.y":{"gt":2},"a.z":null}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"all":[{"equals":["${a.x}",1]},{"gt":["${a.y}",2]},{"equals":["${a.z}",null]}]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"ref":"a.x","equals":3}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"equals":["${a.x}",3]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"ref":"a.x","gt":1,"lt":3}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"all":[{"gt":["${a.x}",1]},{"lt":["${a.x}",3]}]}}""")]
    // the shorthand value may itself hold an old reference
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":{"ref":"a.y"}}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"equals":["${a.x}","${a.y}"]}}""")]
    // every condition position
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"any":[{"a.x":1},{"not":{"a.y":2}}]}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"any":[{"equals":["${a.x}",1]},{"not":{"equals":["${a.y}",2]}}]}}""")]
    [InlineData("""{"id":"a","call":"Raw","repeat":{"until":{"a.x":"done"},"max":3}}""", """{"id":"a","call":"Raw","repeat":{"until":{"equals":["${a.x}","done"]},"max":3}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"from":"${a.items}","filter":{"item.kind":"bug"}}""", """{"id":"a","call":"Raw"},{"from":"${a.items}","filter":{"equals":["${item.kind}","bug"]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"choose":[{"when":{"a.x":1},"steps":[]},{"otherwise":true,"steps":[]}]}""", """{"id":"a","call":"Raw"},{"choose":[{"when":{"equals":["${a.x}",1]},"steps":[]},{"otherwise":true,"steps":[]}]}""")]
    public void ConditionShorthand_IsRewrittenToOperatorForm(string input, string expected) => AssertRepairs(input, expected);

    [Theory]
    // operator names are HPD Graph's, not a ToolGraph list: any operator, nested in operands too, and in value steps
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"GT":[{"ADD":["${a.x}",1]},5]}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"gt":[{"add":["${a.x}",1]},5]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"in":["${a.x}",[{" Upper ":["b"]},"c"]]}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"in":["${a.x}",[{"upper":["b"]},"c"]]}}""")]
    [InlineData("""{"id":"v","value":{"DATEADD":[{"NOW":[]},"P7D"]}}""", """{"id":"v","value":{"dateAdd":[{"now":[]},"P7D"]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"EQ":[{"Lower":["${a.x}"]},"x"]}}""", """{"id":"a","call":"Raw"},{"call":"Raw","when":{"equals":[{"lower":["${a.x}"]},"x"]}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"from":"${a.items}","filter":{"NotEquals":["${item.k}",1]}}""", """{"id":"a","call":"Raw"},{"from":"${a.items}","filter":{"notEquals":["${item.k}",1]}}""")]
    public void OperatorSpelling_FollowsTheGraphOperatorTable(string input, string expected) => AssertRepairs(input, expected);

    [Fact]
    public void HostFunctionNames_AreOperatorNamesWhenTheyAreRegistered()
    {
        const string input = """{"id":"a","call":"Raw"},{"call":"Raw","when":{"RISKABOVE":["${a.x}",7]}}""";
        using var document = JsonDocument.Parse(Wrap(input));
        var registry = HPD.Graph.Core.Expressions.ExpressionRegistry.Create([new ToolGraphSchemaTests.RiskAbove()]);

        Assert.Empty(ToolGraphPlanRepair.Repair(document.RootElement.Clone()).Applied);
        var repaired = ToolGraphPlanRepair.Repair(document.RootElement.Clone(), registry);
        AssertSame(Wrap("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"riskAbove":["${a.x}",7]}}"""), repaired.Plan);
    }

    [Theory]
    // a key that is not a path of the plan, a unary operator without true, mixed keys: not repairable, left alone
    [InlineData("""{"call":"Raw","when":{"status":"x"}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"a.x":{"exists":false}}}""")]
    [InlineData("""{"id":"a","call":"Raw"},{"call":"Raw","when":{"equals":["${a.x}",1],"a.y":2}}""")]
    public void UnrepairableConditions_AreLeftAlone(string steps)
    {
        var result = Repair(Wrap(steps));

        Assert.Empty(result.Applied);
        AssertSame(Wrap(steps), result.Plan);
    }

    [Fact]
    public void ReservedStepId_IsSuffixed_AndEveryReferenceFollows()
    {
        var result = AssertRepairs(
            """
            {"id":"value","call":"Raw"},
            {"id":"b","call":"AddComment","after":["value"],"when":{"gt":["${value.total}",1]},"args":{"id":"${value.id}","text":"n=${value.total} $${value} ${value}"},"show":["count"]},
            {"id":"g","steps":[{"call":"Raw","args":{"x":"${value}"},"onError":{"fallback":[{"call":"Raw","args":{"x":"${value.y}"}}]}}]},
            {"each":"${value.items}","call":"AddComment","args":{"id":"${item.id}","text":"${value.name}"}},
            {"from":"${value.items}","filter":{"gt":["${item.n}","${value.min}"]}},
            {"from":["${value}","${value.more}"],"count":true},
            {"id":"p","call":"Raw","repeat":{"until":{"equals":["${value.done}",true]},"max":2}},
            {"choose":[{"when":{"isTrue":["${value.ok}"]},"steps":[{"call":"Raw","args":{"x":"${value}"}}]}]}
            """,
            """
            {"id":"value_1","call":"Raw"},
            {"id":"b","call":"AddComment","after":["value_1"],"when":{"gt":["${value_1.total}",1]},"args":{"id":"${value_1.id}","text":"n=${value_1.total} $${value} ${value_1}"},"show":["count"]},
            {"id":"g","steps":[{"call":"Raw","args":{"x":"${value_1}"},"onError":{"fallback":[{"call":"Raw","args":{"x":"${value_1.y}"}}]}}]},
            {"each":"${value_1.items}","call":"AddComment","args":{"id":"${item.id}","text":"${value_1.name}"}},
            {"from":"${value_1.items}","filter":{"gt":["${item.n}","${value_1.min}"]}},
            {"from":["${value_1}","${value_1.more}"],"count":true},
            {"id":"p","call":"Raw","repeat":{"until":{"equals":["${value_1.done}",true]},"max":2}},
            {"choose":[{"when":{"isTrue":["${value_1.ok}"]},"steps":[{"call":"Raw","args":{"x":"${value_1}"}}]}]}
            """);

        Assert.Contains(result.Applied, r => r.Path == "steps[0].id" && r.Description.Contains("value_1"));
    }

    [Fact]
    public void ReservedStepId_SkipsSuffixesAlreadyTaken()
    {
        AssertRepairs(
            """{"id":"value","call":"Raw"},{"id":"value_1","call":"Raw"},{"id":"upstream","call":"Raw"},{"call":"Raw","args":{"a":"${value.x}","b":"${value_1.x}","c":"${upstream.x}"}}""",
            """{"id":"value_2","call":"Raw"},{"id":"value_1","call":"Raw"},{"id":"upstream_1","call":"Raw"},{"call":"Raw","args":{"a":"${value_2.x}","b":"${value_1.x}","c":"${upstream_1.x}"}}""");
    }

    [Fact]
    public void ReservedItemId_IsRenamed_ButTheItemOfAnEachOrDataStepIsNot()
    {
        AssertRepairs(
            """
            {"id":"item","call":"Raw"},
            {"call":"Raw","args":{"x":"${item.a}"}},
            {"each":"${item.list}","call":"Raw","args":{"x":"${item.id}"}},
            {"from":"${item.list}","filter":{"gt":["${item.n}",1]}},
            {"each":"${item.list}","as":"q","call":"Raw","args":{"x":"${item.a}","y":"${q.id}"}}
            """,
            """
            {"id":"item_1","call":"Raw"},
            {"call":"Raw","args":{"x":"${item_1.a}"}},
            {"each":"${item_1.list}","call":"Raw","args":{"x":"${item.id}"}},
            {"from":"${item_1.list}","filter":{"gt":["${item.n}",1]}},
            {"each":"${item_1.list}","as":"q","call":"Raw","args":{"x":"${item_1.a}","y":"${q.id}"}}
            """);
    }

    [Fact]
    public void ReservedAsName_IsRenamedWithinItsScopeOnly()
    {
        AssertRepairs(
            """
            {"id":"open","call":"Raw"},
            {"each":"${open.items}","as":"value","call":"Raw","args":{"x":"${value.id}"}},
            {"id":"g","each":"${open.items}","as":"value","steps":[{"call":"Raw","args":{"x":"${value.id}"}}]},
            {"call":"Raw","args":{"x":"${value}"}}
            """,
            """
            {"id":"open","call":"Raw"},
            {"each":"${open.items}","as":"value_1","call":"Raw","args":{"x":"${value_1.id}"}},
            {"id":"g","each":"${open.items}","as":"value_1","steps":[{"call":"Raw","args":{"x":"${value_1.id}"}}]},
            {"call":"Raw","args":{"x":"${value}"}}
            """);
    }

    [Fact]
    public void ReservedIdAndAsOfTheSameName_GetDistinctNames()
    {
        var result = AssertRepairs(
            """{"id":"literal","call":"Raw"},{"each":"${literal.items}","as":"literal","call":"Raw","args":{"x":"${literal.id}"}},{"call":"Raw","args":{"x":"${literal}"}}""",
            """{"id":"literal_1","call":"Raw"},{"each":"${literal_1.items}","as":"literal_2","call":"Raw","args":{"x":"${literal_2.id}"}},{"call":"Raw","args":{"x":"${literal_1}"}}""");

        Assert.Equal(2, result.Applied.Count);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("count")]
    [InlineData("equals")]
    [InlineData("not")]
    public void OperatorNames_AreNotReserved(string name)
    {
        var steps = """{"id":"NAME","call":"Raw"},{"call":"Raw","args":{"x":"${NAME.x}"}}""".Replace("NAME", name, StringComparison.Ordinal);
        var result = Repair(Wrap(steps));
        Assert.Empty(result.Applied);
    }

    [Fact]
    public void SeveralRepairs_InOnePlan()
    {
        AssertRepairs(
            """
            {"id":"value","tool":"SearchIssues","arguments":{"query":"x"}},
            {"id":"b","tool":"AddComment","depends_on":["value"],"if":{"value.total":{"GT":1}},"arguments":{"id":{"ref":"value.items.0.id"},"text":"{{value.total}}"},"show":false},
            {"from":"value.items","filter":{"item.title":"t"}}
            """,
            """
            {"id":"value_1","call":"SearchIssues","args":{"query":"x"}},
            {"id":"b","call":"AddComment","after":["value_1"],"when":{"gt":["${value_1.total}",1]},"args":{"id":"${value_1.items.0.id}","text":"${value_1.total}"}},
            {"from":"${value_1.items}","filter":{"equals":["${item.title}","t"]}}
            """);
    }

    [Fact]
    public void ValidPlans_AreReturnedUnchanged()
    {
        var plans = new[]
        {
            ToolGraphPlanSchemaTests.Example,
            Wrap("""{"id":"a","call":"AddComment","args":{"id":"x","text":"$${literal} ${b.id}"},"after":["b"]},{"id":"b","call":"AddComment","args":{"id":"x","text":"t"},"show":["id"]}"""),
            Wrap("""{"id":"o","call":"SearchIssues","args":{"query":"x"}},{"from":"${o.items}","filter":{"contains":["${item.labels}","bug"]},"sort":["-title"],"pick":{"x":"id"}},{"choose":[{"when":{"all":[{"upstream":"oneSuccess"},{"exists":["${o.total}"]}]},"steps":[]},{"otherwise":true,"steps":[]}]}"""),
        };
        foreach (var plan in plans)
        {
            var result = Repair(plan);

            Assert.Empty(result.Applied);
            AssertSame(plan, result.Plan);
        }
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("\"plan\"")]
    [InlineData("{\"steps\":\"x\"}")]
    [InlineData("{\"steps\":[1,null,\"a\",[]]}")]
    public void NonPlanShapes_AreNotRepairedAndNotThrown(string plan)
    {
        var result = Repair(plan);

        Assert.Empty(result.Applied);
    }

    [Fact]
    public void Repair_DoesNotTouchTheInput()
    {
        using var document = JsonDocument.Parse(Wrap("""{"tool":"Raw"}"""));
        var before = document.RootElement.GetRawText();

        var result = ToolGraphPlanRepair.Repair(document.RootElement);

        Assert.Equal(before, document.RootElement.GetRawText());
        Assert.NotEqual(before, result.Plan.GetRawText());
    }
}
