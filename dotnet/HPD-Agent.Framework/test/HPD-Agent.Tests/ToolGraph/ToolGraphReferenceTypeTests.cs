using System.Text.Json;
using HPD.Agent.ToolGraph;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// 048 section 6, check 4: a reference placed into an argument must fit the argument's type in the tool's input schema. Only a
/// mismatch of kinds both sides are sure of is rejected; anything that could be valid at run time is accepted.
/// </summary>
public sealed class ToolGraphReferenceTypeTests
{
    // SearchIssues returns {items:[{id,title,labels:[string]}], total:int}; AddComment(id: string, text: string);
    // GetBuildLogs(buildId: string, tail: int); SetLabels(id: string, labels: [string], priority: int); CloseAll(ids: [string]);
    // ListWork returns [{id, owner:{name,email}, estimate:int?, due:date-time}]; Raw returns an undeclared shape.
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"x"}}""";
    private const string Work = """{"id":"work","call":"ListWork"}""";
    private const string Raw = """{"id":"raw","call":"Raw"}""";

    private static IReadOnlyList<ToolGraphPlanError> Check(string steps)
    {
        steps = steps.Replace("@open", Open).Replace("@work", Work).Replace("@raw", Raw);
        using var document = JsonDocument.Parse("{\"steps\":[" + steps + "]}");
        return ToolGraphPlanChecker.Check(
            document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new ToolGraphSettings(), ToolGraphPlanChecker.DefaultExcluded);
    }

    [Theory]
    // the same kind
    [InlineData("""@open,{"call":"AddComment","args":{"id":"${open.items.0.id}","text":"t"}}""")]
    [InlineData("""@open,{"call":"GetBuildLogs","args":{"buildId":"b","tail":"${open.total}"}}""")]
    [InlineData("""@open,{"call":"SetLabels","args":{"id":"a","labels":"${open.items.0.labels}"}}""")]
    // lists and objects compare by kind: a list of objects into a list of strings is the tool's own validation at run time
    [InlineData("""@open,{"call":"CloseAll","args":{"ids":"${open.items}"}}""")]
    // an integer into number and a number into integer are one kind (a number may be whole); null is ignored
    [InlineData("""{"id":"n","value":{"add":[1,2.5]}},{"call":"GetBuildLogs","args":{"buildId":"b","tail":"${n}"}}""")]
    [InlineData("""@work,{"call":"GetBuildLogs","args":{"buildId":"b","tail":"${work.0.estimate}"}}""")]
    // a string stays a string, a date-time is text
    [InlineData("""@work,{"call":"AddComment","args":{"id":"${work.0.owner.name}","text":"${work.0.due}"}}""")]
    // unknown shapes fit anything
    [InlineData("""@raw,{"call":"GetBuildLogs","args":{"buildId":"b","tail":"${raw}"}}""")]
    // text with references is a string
    [InlineData("""@open,{"call":"AddComment","args":{"id":"${open.items.0.id}-${open.total}","text":"$${x} ${open.total}"}}""")]
    // nested positions
    [InlineData("""@open,{"call":"SetLabels","args":{"id":"a","labels":["${open.items.0.id}","x"],"priority":"${open.total}"}}""")]
    // each items and as names
    [InlineData("""@open,{"each":"${open.items}","call":"GetBuildLogs","args":{"buildId":"${item.id}","tail":"${open.total}"}}""")]
    [InlineData("""@open,{"each":"${open.items}","as":"q","call":"SetLabels","args":{"id":"${q.id}","labels":"${q.labels}"}}""")]
    // data and value steps
    [InlineData("""@open,{"id":"top","from":"${open.items}","take":5},{"call":"CloseAll","args":{"ids":"${top}"}}""")]
    [InlineData("""@open,{"id":"ids","from":"${open.items}","pick":"id"},{"call":"CloseAll","args":{"ids":"${ids}"}}""")]
    [InlineData("""{"id":"v","value":"x"},{"call":"AddComment","args":{"id":"${v}","text":"t"}}""")]
    public void AReferenceThatFitsItsArgument_IsAccepted(string steps) => Assert.Empty(Check(steps));

    [Theory]
    // a whole-value reference of another kind
    [InlineData("""@open,{"call":"AddComment","args":{"id":"${open.total}","text":"t"}}""", "steps[1].args.id", "integer", "string")]
    [InlineData("""@open,{"call":"AddComment","args":{"id":"a","text":"${open.items}"}}""", "steps[1].args.text", "array", "string")]
    [InlineData("""@open,{"call":"GetBuildLogs","args":{"buildId":"b","tail":"${open.items.0.id}"}}""", "steps[1].args.tail", "string", "integer")]
    [InlineData("""@open,{"call":"SetLabels","args":{"id":"a","labels":["x"],"priority":"${open.items.0.labels}"}}""", "steps[1].args.priority", "array", "integer")]
    [InlineData("""@open,{"call":"SetLabels","args":{"id":"a","labels":"${open.total}"}}""", "steps[1].args.labels", "integer", "array")]
    [InlineData("""@open,{"call":"CloseAll","args":{"ids":"${open.items.0}"}}""", "steps[1].args.ids", "object", "array")]
    [InlineData("""@work,{"call":"GetBuildLogs","args":{"buildId":"${work.0.owner}"}}""", "steps[1].args.buildId", "object", "string")]
    // nested positions: an array item, an object property
    [InlineData("""@open,{"call":"SetLabels","args":{"id":"a","labels":["${open.total}"]}}""", "steps[1].args.labels[0]", "integer", "string")]
    [InlineData("""@open,{"call":"CloseAll","args":{"ids":["x","${open.items}"]}}""", "steps[1].args.ids[1]", "array", "string")]
    // each items and as names
    [InlineData("""@open,{"each":"${open.items}","call":"GetBuildLogs","args":{"buildId":"${item.id}","tail":"${item.title}"}}""", "steps[1].args.tail", "string", "integer")]
    [InlineData("""@open,{"each":"${open.items}","as":"q","call":"GetBuildLogs","args":{"buildId":"${q.labels}"}}""", "steps[1].args.buildId", "array", "string")]
    // data and value steps
    [InlineData("""@open,{"id":"top","from":"${open.items}","take":5},{"call":"AddComment","args":{"id":"${top}","text":"t"}}""", "steps[2].args.id", "array", "string")]
    [InlineData("""{"id":"v","value":{"length":["abc"]}},{"call":"AddComment","args":{"id":"${v}","text":"t"}}""", "steps[1].args.id", "number", "string")]
    // an each's results are a list
    [InlineData("""@open,{"id":"many","each":"${open.items}","call":"GetBuildLogs","args":{"buildId":"${item.id}"}},{"call":"AddComment","args":{"id":"${many}","text":"t"}}""", "steps[2].args.id", "list", "string")]
    // text is a string
    [InlineData("""@open,{"call":"GetBuildLogs","args":{"buildId":"b","tail":"n=${open.total}"}}""", "steps[1].args.tail", "string", "integer")]
    public void AReferenceOfAnotherKind_IsATypeMismatchAtTheArgument(string steps, string path, string found, string expected)
    {
        var error = Assert.Single(Check(steps));

        Assert.Equal(("type_mismatch", path), (error.Code, error.Path));
        Assert.Contains(found, error.Message, StringComparison.Ordinal);
        Assert.Contains(expected + " is expected", error.Message, StringComparison.Ordinal);
        Assert.Contains(expected, error.Hint, StringComparison.Ordinal);
        Assert.Null(error.Corrected);
    }

    [Fact]
    public void TheMessageNamesTheReference()
    {
        var error = Assert.Single(Check("""@open,{"call":"AddComment","args":{"id":"${open.total}","text":"t"}}"""));

        Assert.Equal("'${open.total}' is integer, but string is expected here.", error.Message);
    }

    [Fact]
    public void AMismatchIsReportedOnceForEachArgument_NotAsAnInvalidReference()
    {
        var errors = Check("""@open,{"call":"SetLabels","args":{"id":"${open.total}","labels":"${open.total}","priority":"${open.items}"}}""");

        Assert.Equal(["steps[1].args.id", "steps[1].args.labels", "steps[1].args.priority"], errors.Select(static error => error.Path));
        Assert.All(errors, static error => Assert.Equal("type_mismatch", error.Code));
    }

    [Fact]
    public void AReferenceTheCheckerCannotFollow_IsReportedByItsOwnCode_NotAsATypeMismatch()
    {
        var errors = Check("""@open,{"call":"AddComment","args":{"id":"${nope.total}","text":"${open.nope}"}}""");

        Assert.DoesNotContain(errors, static error => error.Code == "type_mismatch");
        Assert.NotEmpty(errors);
    }
}
