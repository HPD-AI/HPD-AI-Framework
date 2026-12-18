using System.Text.Json;
using HPD.Agent.ToolGraph;
using HPD.Graph.Core.Expressions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// Conditions and expressions in a plan are read with HPD Graph's expression reader and checked with its registry: unknown
/// operators, arity, options, literal operand types and malformed expressions, each at its JSON path.
/// </summary>
public sealed class ToolGraphExpressionCheckTests
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"x"}}""";

    private static IReadOnlyList<ToolGraphPlanError> Check(string steps, ExpressionRegistry? registry = null)
    {
        using var document = JsonDocument.Parse("{\"steps\":[" + steps.Replace("@open", Open) + "]}");
        return ToolGraphPlanChecker.Check(
            document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded, registry);
    }

    private static (string Code, string Path) Single(string steps, ExpressionRegistry? registry = null)
    {
        var error = Assert.Single(Check(steps, registry));
        return (error.Code, error.Path);
    }

    [Fact]
    public void AFreeKey_IsAnUnknownOperatorAtItsPath_WithTheOperatorName()
    {
        var error = Assert.Single(Check("""{"call":"Raw","when":{"build.status":"x"}}"""));

        Assert.Equal(("unknown_operator", "steps[0].when.build.status"), (error.Code, error.Path));
        Assert.Contains("'build.status'", error.Message, StringComparison.Ordinal);
        Assert.Contains("{\"equals\":[\"${build.status}\", value]}", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownOperator_SaysWhichNamesAreClose()
    {
        var error = Assert.Single(Check("""{"id":"a","value":1},{"call":"Raw","when":{"Equals":["${a}",1]}}"""));

        Assert.Equal("unknown_operator", error.Code);
        Assert.Contains("'equals'", error.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"id":"w","value":{"status":"failed"}}""", "steps[0].value.status")]
    [InlineData("""{"id":"w","call":"Raw","onError":{"fallback":[{"value":{"status":"failed"}}]}}""", "steps[0].onError.fallback[0].value.status")]
    public void AnObjectWrittenAsData_IsToldHowToWriteALiteral(string step, string path)
    {
        var error = Assert.Single(Check(step));

        Assert.Equal(("unknown_operator", path), (error.Code, error.Path));
        Assert.Contains("{\"literal\": {\"status\":\"failed\"}}", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void ARealOperatorTypo_StillGetsTheTypoHint_NotTheLiteralHint()
    {
        var error = Assert.Single(Check("""{"id":"a","value":1},{"call":"Raw","when":{"equalz":["${a}",1]}}"""));

        Assert.Equal("unknown_operator", error.Code);
        Assert.Contains("'equals'", error.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("literal", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void ALiteralObject_IsAcceptedInAValueStep()
    {
        Assert.Empty(Check("""{"id":"w","value":{"literal":{"status":"failed"}}}"""));
    }

    [Theory]
    [InlineData("""{"call":"Raw","when":{"nope":[1]}}""", "unknown_operator", "steps[1].when.nope")]
    [InlineData("""{"call":"Raw","when":{"all":[{"exists":["${v}"]},{"nope":[1]}]}}""", "unknown_operator", "steps[1].when.all[1].nope")]
    [InlineData("""{"call":"Raw","when":{"equals":[{"nope":[]},1]}}""", "unknown_operator", "steps[1].when.equals[0].nope")]
    [InlineData("""{"call":"Raw","when":{"equals":["${v}"]}}""", "arity", "steps[1].when.equals")]
    [InlineData("""{"call":"Raw","when":{"between":["${v}",1]}}""", "arity", "steps[1].when.between")]
    [InlineData("""{"call":"Raw","when":{"not":[{"isNull":["${v}"]},{"isNull":["${v}"]}]}}""", "arity", "steps[1].when.not")]
    [InlineData("""{"call":"Raw","when":{"all":[]}}""", "arity", "steps[1].when.all")]
    [InlineData("""{"call":"Raw","when":{"isTrue":["${v}",{"ignoreCase":true}]}}""", "arity", "steps[1].when.isTrue")]
    // options are the last argument and declared; elsewhere they read as an operator
    [InlineData("""{"call":"Raw","when":{"equals":[{"ignoreCase":true},"a"]}}""", "unknown_operator", "steps[1].when.equals[0].ignoreCase")]
    [InlineData("""{"call":"Raw","when":{"equals":["${v}","a",{"bogus":true}]}}""", "unknown_operator", "steps[1].when.equals[2].bogus")]
    [InlineData("""{"call":"Raw","when":{"matches":["${v}","a",{"options":"nope"}]}}""", "invalid_plan", "steps[1].when.matches[2]")]
    // malformed expressions
    [InlineData("""{"call":"Raw","when":{"equals":["${v}",1],"gt":["${v}",1]}}""", "invalid_plan", "steps[1].when")]
    [InlineData("""{"call":"Raw","when":{}}""", "invalid_plan", "steps[1].when")]
    [InlineData("""{"call":"Raw","when":{"all":[{"a":1,"b":2}]}}""", "invalid_plan", "steps[1].when.all[0]")]
    [InlineData("""{"call":"Raw","when":{"upstream":"sometimes"}}""", "invalid_plan", "steps[1].when.upstream")]
    [InlineData("""{"call":"Raw","when":{"all":[{"upstream":"x"}]}}""", "invalid_plan", "steps[1].when.all[0].upstream")]
    [InlineData("""{"call":"Raw","when":{"not":[{"upstream":"allDone"}]}}""", "invalid_plan", "steps[1].when.not[0].upstream")]
    [InlineData("""{"call":"Raw","when":{"all":[{"all":[{"exists":["${v}"]}]},{"equals":["${v}","${a..b}"]}]}}""", "invalid_path", "steps[1].when.all[1].equals[1]")]
    [InlineData("""{"call":"Raw","when":{"equals":["${v","x"]}}""", "invalid_reference", "steps[1].when.equals[0]")]
    // a condition returns a boolean
    [InlineData("""{"call":"Raw","when":"text"}""", "type_mismatch", "steps[1].when")]
    [InlineData("""{"call":"Raw","when":{"add":[1,2]}}""", "type_mismatch", "steps[1].when")]
    [InlineData("""{"call":"Raw","when":1}""", "type_mismatch", "steps[1].when")]
    [InlineData("""@open,{"call":"Raw","when":"${open.total}"}""", "type_mismatch", "steps[2].when")]
    [InlineData("""{"call":"Raw","repeat":{"until":{"sum":[[1,2]]},"max":2}}""", "type_mismatch", "steps[1].repeat.until")]
    [InlineData("""@open,{"from":"${open.items}","filter":{"lower":["x"]}}""", "type_mismatch", "steps[2].filter")]
    // literal operand types
    [InlineData("""{"call":"Raw","when":{"gt":["a",1]}}""", "type_mismatch", "steps[1].when.gt")]
    [InlineData("""{"call":"Raw","when":{"startsWith":[1,"a"]}}""", "type_mismatch", "steps[1].when.startsWith[0]")]
    // a value step takes an expression
    [InlineData("""{"id":"w","value":{"nope":[1]}}""", "unknown_operator", "steps[1].value.nope")]
    [InlineData("""@open,{"from":"${open.items}","sum":{"nope":[1]}}""", "unknown_operator", "steps[2].sum.nope")]
    [InlineData("""@open,{"from":"${open.items}","pick":{"x":{"nope":[1]}}}""", "unknown_operator", "steps[2].pick.x.nope")]
    public void Matrix_ReportsTheCodeAtTheJsonPath(string steps, string code, string path)
    {
        // The value step v is step 0 of every plan, so the plans' own steps start at 1.
        var errors = Check("""{"id":"v","call":"Raw"},""" + steps);

        Assert.Single(errors, error => error.Code == code && error.Path == path);
    }

    [Theory]
    [InlineData("""{"call":"Raw","when":{"equals":["${v}",1]}}""")]
    [InlineData("""{"call":"Raw","when":{"upstream":"oneSuccess"}}""")]
    [InlineData("""{"call":"Raw","when":{"all":[{"upstream":"oneSuccess"},{"exists":["${v}"]}]}}""")]
    [InlineData("""{"call":"Raw","when":{"all":[{"all":[{"upstream":"allDone"}]},{"exists":["${v}"]}]}}""")]
    [InlineData("""{"call":"Raw","when":{"not":{"isNull":["${v}"]}}}""")]
    [InlineData("""{"call":"Raw","when":true}""")]
    [InlineData("""{"call":"Raw","when":"${v}"}""")]
    [InlineData("""{"call":"Raw","when":{"matches":["${v}","^fix",{"options":"ignoreCase,multiline"}]}}""")]
    [InlineData("""{"call":"Raw","when":{"in":["${v}",["a","b"]]}}""")]
    [InlineData("""{"call":"Raw","when":{"in":["${v}",["a",{"upper":["b"]},["x"]]]}}""")]
    [InlineData("""{"call":"Raw","when":{"in":["${v}",[[1,2],[3]]]}}""")]
    [InlineData("""{"call":"Raw","when":{"gt":[{"sum":[[1,2,3]]},5]}}""")]
    [InlineData("""{"call":"Raw","when":{"gt":[{"sum":[["${v}",{"add":[1,2]},3]]},5]}}""")]
    [InlineData("""{"call":"Raw","when":{"gt":[{"count":[[[1],[2,3]]]},0]}}""")]
    [InlineData("""{"call":"Raw","when":{"equals":["${v}",{"literal":{"k":"v"}}]}}""")]
    [InlineData("""{"call":"Raw","when":{"gte":[{"dateDiff":["${v}",{"now":[]},"days"]},7]}}""")]
    [InlineData("""{"call":"Raw","when":{"all":[{"exists":["${v}"]},{"any":[{"gt":["${v}",1]},{"lt":["${v}",-1]}]}]}}""")]
    [InlineData("""@open,{"from":"${open.items}","filter":{"all":[{"contains":["${item.labels}","bug"]},{"gt":[{"length":["${item.title}"]},3]}]},"sum":{"mul":[{"length":["${item.title}"]},2]},"pick":{"title":{"upper":["${item.title}"]}}}""")]
    [InlineData("""{"id":"d","value":{"dateAdd":[{"now":[]},"P7D"]}},{"call":"Raw","repeat":{"until":{"equals":["${d}","x"]},"max":2}}""")]
    public void ValidExpressions_HaveNoErrors(string steps) => Assert.Empty(Check("""{"id":"v","call":"Raw"},""" + steps));

    [Fact]
    public void ALiteralKindMismatch_IsATypeMismatch()
    {
        var error = Assert.Single(Check("""{"id":"v","call":"Raw"},{"call":"Raw","when":{"equals":["a",1]}}"""));

        Assert.Equal(("type_mismatch", "steps[1].when.equals"), (error.Code, error.Path));
    }

    [Fact]
    public void HostFunctions_AreOperatorsOnlyWhenRegistered()
    {
        var plan = """{"id":"v","call":"Raw"},{"call":"Raw","when":{"all":[{"riskAbove":["${v}",7]},{"scoreOf":[]}]}}""";
        var registry = ExpressionRegistry.Create([new ToolGraphSchemaTests.RiskAbove()]);

        Assert.Equal(("unknown_operator", "steps[1].when.all[0].riskAbove"), (Check(plan)[0].Code, Check(plan)[0].Path));
        var errors = Check(plan, registry);
        Assert.Equal(("unknown_operator", "steps[1].when.all[1].scoreOf"), (errors.Single().Code, errors.Single().Path));
        Assert.Empty(Check("""{"id":"v","call":"Raw"},{"call":"Raw","when":{"riskAbove":["${v}",7]}}""", registry));
        // a registered function has its arity too
        Assert.Equal("arity", Check("""{"id":"v","call":"Raw"},{"call":"Raw","when":{"riskAbove":["${v}"]}}""", registry).Single().Code);
    }

    [Fact]
    public void References_InsideExpressionsAreStillResolved()
    {
        var errors = Check("""@open,{"call":"Raw","when":{"all":[{"equals":["${open.total}",1]},{"gt":[{"add":["${ghost.x}",1]},"${open.nothing}"]}]}}""");

        Assert.Equal(
            [("unknown_step", "steps[1].when.all[1].gt[0].add[0]"), ("invalid_path", "steps[1].when.all[1].gt[1]")],
            errors.Select(static e => (e.Code, e.Path)).ToArray());
    }

    [Fact]
    public void ItemReferences_AreCheckedByTheStepsScope_NotByGraphsListOperatorRule()
    {
        // item is in scope in a data step's operands and inside each; outside, the resolver says unknown_step.
        Assert.Empty(Check("""@open,{"from":"${open.items}","filter":{"gt":[{"length":["${item.title}"]},2]}}"""));
        Assert.Equal(("unknown_step", "steps[0].when.exists[0]"), Single("""{"call":"Raw","when":{"exists":["${item.id}"]}}"""));
    }

    [Fact]
    public void Upstream_StaysAnAdditionalFormOfWhenOnly()
    {
        Assert.Equal(("invalid_plan", "steps[0].value.upstream"), Single("""{"id":"w","value":{"upstream":"allDone"}}"""));
        Assert.Equal(("invalid_plan", "steps[0].choose[0].steps[0].repeat.until.upstream"),
            Single("""{"choose":[{"when":{"upstream":"allDone"},"steps":[{"call":"Raw","repeat":{"until":{"upstream":"allDone"},"max":2}}]}]}"""));
        Assert.Empty(Check("""{"choose":[{"when":{"all":[{"upstream":"oneSuccess"},{"isTrue":[true]}]},"steps":[]},{"otherwise":true,"steps":[]}]}"""));
        // a literal object that happens to look like upstream is data, not the form
        Assert.Empty(Check("""{"id":"w","value":{"literal":{"upstream":"x"}}}"""));
    }
}
