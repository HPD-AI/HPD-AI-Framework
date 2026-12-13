using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Expressions;
using static HPD.Graph.Tests.Expressions.ExpressionOperatorTests;

namespace HPD.Graph.Tests.Expressions;

/// <summary>List operators, aggregates, object operators, item scope and paths with indexes.</summary>
public class ListOperatorTests
{
    private static readonly Dictionary<string, object> Data = new()
    {
        ["issues"] = JsonDocument.Parse("""
            [
              {"id": 1, "title": "Crash", "estimate": 13, "status": "open", "labels": ["bug"], "owner": {"name": "ana"}},
              {"id": 2, "title": "Typo", "estimate": 1, "status": "done", "labels": ["docs"], "owner": {"name": "bo"}},
              {"id": 3, "title": "Slow", "estimate": 8, "status": "open", "labels": ["bug", "perf"], "owner": {"name": "ana"}},
              {"id": 4, "title": "Logo", "estimate": 2, "status": "open", "labels": [], "owner": {"name": "cy"}}
            ]
            """).RootElement.Clone(),
        ["lines"] = new List<Dictionary<string, object>>
        {
            new() { ["price"] = 2.50m, ["qty"] = 4 },
            new() { ["price"] = 0.10m, ["qty"] = 3 }
        },
        ["numbers"] = new[] { 3, 1, 4, 1, 5, 9, 2, 6 },
        ["nested"] = new object[] { new[] { 1, 2 }, new object[] { 3, new[] { 4, 5 } } },
        ["meta"] = new Dictionary<string, object> { ["content-type"] = "text/plain", ["a.b"] = "dotted" }
    };

    private static string Json(object? value) => value switch
    {
        null => "null",
        string text => JsonSerializer.Serialize(text),
        bool flag => flag ? "true" : "false",
        ExactNumber number => number.ToString(),
        JsonElement element => element.GetRawText(),
        IDictionary<string, object?> map => "{" + string.Join(",", map.Select(pair => $"{JsonSerializer.Serialize(pair.Key)}:{Json(pair.Value)}")) + "}",
        System.Collections.IDictionary map => "{" + string.Join(",", map.Keys.Cast<string>().Select(key => $"{JsonSerializer.Serialize(key)}:{Json(map[key])}")) + "}",
        System.Collections.IEnumerable items => "[" + string.Join(",", items.Cast<object?>().Select(Json)) + "]",
        IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString()!
    };

    private static string Of(string json) => Json(Eval(json, Data));

    [Theory]
    [InlineData("""{"map": [{"filter": ["${issues}", {"gt": ["${item.estimate}", 5]}]}, "${item.id}"]}""", "[1,3]")]
    [InlineData("""{"map": ["${lines}", {"mul": ["${item.price}", "${item.qty}"]}]}""", "[10,0.3]")]
    [InlineData("""{"pick": ["${issues}", "id"]}""", "[1,2,3,4]")]
    [InlineData("""{"pick": [{"first": "${issues}"}, {"literal": ["id", "owner.name"]}]}""", """{"id":1,"owner":{"name":"ana"}}""")]
    [InlineData("""{"pick": [{"take": ["${issues}", 1]}, {"literal": {"label": "title", "who": "owner.name"}}]}""", """[{"label":"Crash","who":"ana"}]""")]
    [InlineData("""{"pick": [{"take": ["${lines}", 1]}, {"object": ["total", {"mul": ["${item.price}", "${item.qty}"]}, "qty", "qty"]}]}""", """[{"total":10,"qty":4}]""")]
    [InlineData("""{"pick": [{"take": ["${issues}", 1]}, {"literal": ["id", "missing"]}]}""", """[{"id":1}]""")]
    [InlineData("""{"pick": [{"sort": ["${issues}", "estimate"]}, "id"]}""", "[2,4,3,1]")]
    [InlineData("""{"pick": [{"sort": ["${issues}", {"desc": "estimate"}]}, "id"]}""", "[1,3,4,2]")]
    [InlineData("""{"pick": [{"sort": ["${issues}", {"list": ["status", {"desc": "id"}]}]}, "id"]}""", "[2,4,3,1]")]
    [InlineData("""{"pick": [{"sort": ["${issues}", {"length": "${item.labels}"}]}, "id"]}""", "[4,1,2,3]")]
    [InlineData("""{"pick": [{"distinct": ["${issues}", "owner.name"]}, "id"]}""", "[1,2,4]")]
    [InlineData("""{"distinct": "${numbers}"}""", "[3,1,4,5,9,2,6]")]
    [InlineData("""{"take": ["${numbers}", 3]}""", "[3,1,4]")]
    [InlineData("""{"skip": ["${numbers}", 6]}""", "[2,6]")]
    [InlineData("""{"first": "${numbers}"}""", "3")]
    [InlineData("""{"last": "${numbers}"}""", "6")]
    [InlineData("""{"first": {"literal": []}}""", "null")]
    [InlineData("""{"at": ["${numbers}", 2]}""", "4")]
    [InlineData("""{"at": ["${numbers}", -1]}""", "6")]
    [InlineData("""{"at": ["${numbers}", 99]}""", "null")]
    [InlineData("""{"flatten": "${nested}"}""", "[1,2,3,[4,5]]")]
    [InlineData("""{"flatten": ["${nested}", 2]}""", "[1,2,3,4,5]")]
    [InlineData("""{"group": [{"filter": ["${issues}", {"isNotEmpty": "${item.labels}"}]}, "owner.name", {"count": "${item}"}]}""", """[{"key":"ana","value":2},{"key":"bo","value":1}]""")]
    [InlineData("""{"map": [{"group": ["${issues}", "status"]}, {"length": "${item.items}"}]}""", "[3,1]")]
    [InlineData("""{"concat": [{"literal": [1]}, {"literal": [2, 3]}]}""", "[1,2,3]")]
    [InlineData("""{"reverse": {"literal": [1, 2, 3]}}""", "[3,2,1]")]
    [InlineData("""{"zip": [{"literal": [1, 2, 3]}, {"literal": ["a", "b"]}]}""", """[[1,"a"],[2,"b"]]""")]
    [InlineData("""{"range": [0, 5]}""", "[0,1,2,3,4]")]
    [InlineData("""{"range": [5, 0, -2]}""", "[5,3,1]")]
    [InlineData("""{"range": [0, 1, 0.25]}""", "[0,0.25,0.5,0.75]")]
    [InlineData("""{"range": [3, 3]}""", "[]")]
    [InlineData("""{"pick": [{"find": ["${issues}", {"contains": ["${item.labels}", "perf"]}]}, "title"]}""", "\"Slow\"")]
    [InlineData("""{"findIndex": ["${issues}", {"equals": ["${item.status}", "done"]}]}""", "1")]
    [InlineData("""{"findIndex": ["${issues}", {"equals": ["${item.status}", "wontfix"]}]}""", "-1")]
    [InlineData("""{"some": ["${issues}", {"equals": ["${item.status}", "done"]}]}""", "true")]
    [InlineData("""{"every": ["${issues}", {"gt": ["${item.id}", 0]}]}""", "true")]
    [InlineData("""{"none": ["${issues}", {"gt": ["${item.estimate}", 20]}]}""", "true")]
    [InlineData("""{"every": [{"literal": []}, false]}""", "true")]
    [InlineData("""{"length": "${issues}"}""", "4")]
    [InlineData("""{"length": "hello"}""", "5")]
    public void ListOperators(string json, string expected) =>
        Of(json).Should().Be(expected);

    [Theory]
    [InlineData("""{"sum": ["${lines}", {"mul": ["${item.price}", "${item.qty}"]}]}""", "10.3")]
    [InlineData("""{"sum": ["${issues}", "estimate"]}""", "24")]
    [InlineData("""{"sum": [1, 2, 3]}""", "6")]
    [InlineData("""{"sum": {"literal": []}}""", "0")]
    [InlineData("""{"product": {"literal": []}}""", "1")]
    [InlineData("""{"product": [2, 3, 4]}""", "24")]
    [InlineData("""{"avg": "${numbers}"}""", "3.875")]
    [InlineData("""{"avg": [1, 2]}""", "1.5")]
    [InlineData("""{"median": "${numbers}"}""", "3.5")]
    [InlineData("""{"median": [5, 1, 3]}""", "3")]
    [InlineData("""{"min": "${numbers}"}""", "1")]
    [InlineData("""{"max": ["${issues}", "estimate"]}""", "13")]
    [InlineData("""{"min": ["b", "a", "c"]}""", "\"a\"")]
    [InlineData("""{"count": "${issues}"}""", "4")]
    [InlineData("""{"count": ["${issues}", {"equals": ["${item.status}", "open"]}]}""", "3")]
    [InlineData("""{"count": {"literal": []}}""", "0")]
    [InlineData("""{"variance": [2, 4, 4, 4, 5, 5, 7, 9]}""", "4")]
    [InlineData("""{"variance": [2, 4, 4, 4, 5, 5, 7, 9, {"sample": true}]}""", "4.571428571428571428571428571428571")]
    [InlineData("""{"stddev": [2, 4, 4, 4, 5, 5, 7, 9]}""", "2")]
    [InlineData("""{"percentile": ["${numbers}", 50]}""", "3.5")]
    [InlineData("""{"percentile": ["${numbers}", 0]}""", "1")]
    [InlineData("""{"percentile": ["${numbers}", 100]}""", "9")]
    [InlineData("""{"percentile": ["${numbers}", 90]}""", "6.9")]
    [InlineData("""{"percentile": ["${issues}", 50, "estimate"]}""", "5")]
    public void Aggregates(string json, string expected) =>
        Of(json).Should().Be(expected);

    [Theory]
    [InlineData("""{"avg": {"literal": []}}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"median": {"literal": []}}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"min": {"literal": []}}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"max": {"literal": []}}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"variance": {"literal": []}}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"stddev": {"literal": []}}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"percentile": [{"literal": []}, 50]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"percentile": ["${numbers}", 101]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"variance": [1, {"sample": true}]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"sum": {"literal": [1, "2"]}}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"sum": {"literal": [1, null]}}""", ExpressionErrorCode.MissingValue)]
    [InlineData("""{"max": [1, "a"]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"sort": ["${issues}", "missing"]}""", ExpressionErrorCode.MissingValue)]
    [InlineData("""{"sort": [{"literal": [{"k": 1}, {"k": "a"}]}, "k"]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"filter": ["${issues}", "${item.title}"]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"range": [0, 1, 0]}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"concat": [{"literal": [1]}, "a"]}""", ExpressionErrorCode.TypeMismatch)]
    [InlineData("""{"desc": "x"}""", ExpressionErrorCode.InvalidArgument)]
    [InlineData("""{"object": ["a"]}""", ExpressionErrorCode.Arity)]
    public void ListsReportTheirDomain(string json, ExpressionErrorCode code) =>
        Fails(json, Data).Code.Should().Be(code);

    [Fact]
    public void AListLongerThanTheLimitIsLimitExceeded()
    {
        var failure = Fails("""{"range": [0, 1000]}""", limits: ExpressionLimits.Default with { ListLength = 100 });

        failure.Code.Should().Be(ExpressionErrorCode.LimitExceeded);
        failure.Limit.Should().Be("listLength");
    }

    [Theory]
    [InlineData("""{"get": [{"first": "${issues}"}, "owner.name"]}""", "\"ana\"")]
    [InlineData("""{"get": ["${issues}", "2.labels.1"]}""", "\"perf\"")]
    [InlineData("""{"keys": {"literal": {"a": 1, "b": 2}}}""", """["a","b"]""")]
    [InlineData("""{"values": {"literal": {"a": 1, "b": 2}}}""", "[1,2]")]
    [InlineData("""{"merge": [{"literal": {"a": 1, "b": 2}}, {"literal": {"b": 3}}]}""", """{"a":1,"b":3}""")]
    [InlineData("""{"object": ["id", "${numbers.0}", "label", {"upper": "x"}]}""", """{"id":3,"label":"X"}""")]
    [InlineData("""{"object": []}""", "{}")]
    public void ObjectOperators(string json, string expected) =>
        Of(json).Should().Be(expected);

    [Fact]
    public void GetOfAMissingPathIsMissing()
    {
        Fails("""{"get": [{"literal": {"a": 1}}, "b"]}""", Data).Code.Should().Be(ExpressionErrorCode.MissingValue);
        ((bool)Eval("""{"exists": {"get": [{"literal": {"a": 1}}, "b"]}}""", Data)!).Should().BeFalse();
    }

    [Theory]
    [InlineData("\"${issues.0.title}\"", "\"Crash\"")]
    [InlineData("\"${issues.2.labels.1}\"", "\"perf\"")]
    [InlineData("\"${numbers.7}\"", "6")]
    [InlineData("\"${lines.1.qty}\"", "3")]
    [InlineData("\"${meta[\\\"content-type\\\"]}\"", "\"text/plain\"")]
    [InlineData("\"${meta[\\\"a.b\\\"]}\"", "\"dotted\"")]
    [InlineData("\"${issues[2].labels[1]}\"", "\"perf\"")]
    [InlineData("\"${issues[0][\\\"title\\\"]}\"", "\"Crash\"")]
    public void PathsReadListIndexesAndBracketedNames(string json, string expected) =>
        Of(json).Should().Be(expected);

    [Fact]
    public void AnIndexBeyondTheListIsMissing() =>
        Fails("\"${numbers.8}\"", Data).Code.Should().Be(ExpressionErrorCode.MissingValue);

    [Fact]
    public void AnItemIsReadOnlyInsideAPerItemOperand()
    {
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"filter": ["${issues}", {"gt": ["${item.estimate}", 5]}]}""")).Should().BeEmpty();
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"filter": ["${item.issues}", true]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidArgument);
        ExpressionRegistry.BuiltIn.Check(ExpressionJson.Parse("""{"gt": ["${item.x}", 1]}"""))
            .Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.InvalidArgument);
        // The innermost list operator's item.
        Of("""{"map": [{"literal": [[1, 2], [3]]}, {"sum": ["${item}", {"mul": ["${item}", 10]}]}]}""").Should().Be("[30,30]");
    }

    [Fact]
    public void FieldNameOperandsAreDeclared()
    {
        ExpressionOperators.Descriptor("pick")!.IsField(1).Should().BeTrue();
        ExpressionOperators.Descriptor("sort")!.IsField(1).Should().BeTrue();
        ExpressionOperators.Descriptor("filter")!.IsField(1).Should().BeFalse("a condition's text is literal");
        ExpressionOperators.Descriptor("filter")!.IsPerItem(1).Should().BeTrue();
        // Outside a field position a string is literal text.
        ((bool)Eval("""{"some": ["${issues}", {"equals": ["${item.title}", "title"]}]}""", Data)!).Should().BeFalse();
    }
}
