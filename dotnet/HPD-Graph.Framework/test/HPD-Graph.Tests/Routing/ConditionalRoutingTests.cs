using HPD.Graph.Core.Expressions;
using HPD.Graph.Tests.Helpers;
using HPD.Graph.Abstractions.Expressions;
using System.Text.Json;
using FluentAssertions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Orchestration;
using Xunit;

namespace HPD.Graph.Tests.Routing;

/// <summary>
/// Tests for conditional edge routing and condition evaluation.
/// </summary>
public class ConditionalRoutingTests
{
    #region Basic Condition Tests

    [Fact]
    public void Evaluate_AlwaysCondition_ReturnsTrue()
    {
        // Arrange
        Expression? condition = null;
        var outputs = new Dictionary<string, object> { ["key"] = "value" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_NullCondition_ReturnsTrue()
    {
        // Arrange
        Expression? condition = null;
        var outputs = new Dictionary<string, object> { ["key"] = "value" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert - Null condition means unconditional edge
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldEquals_MatchingValue_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("equals", Expr.P("status"), Expr.V("success"));
        var outputs = new Dictionary<string, object> { ["status"] = "success" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldEquals_DifferentValue_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("equals", Expr.P("status"), Expr.V("success"));
        var outputs = new Dictionary<string, object> { ["status"] = "failure" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldEquals_NumericValues_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("equals", Expr.P("count"), Expr.V(42));
        var outputs = new Dictionary<string, object> { ["count"] = 42 };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldNotEquals_DifferentValue_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("notEquals", Expr.P("status"), Expr.V("success"));
        var outputs = new Dictionary<string, object> { ["status"] = "failure" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldNotEquals_SameValue_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("notEquals", Expr.P("status"), Expr.V("success"));
        var outputs = new Dictionary<string, object> { ["status"] = "success" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    #endregion

    #region Field Existence Tests

    [Fact]
    public void Evaluate_FieldExists_NonNullField_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("exists", Expr.P("data"));
        var outputs = new Dictionary<string, object> { ["data"] = "some value" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldExists_NullField_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("exists", Expr.P("data"));
        var outputs = new Dictionary<string, object> { ["data"] = null! };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldExists_MissingField_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("exists", Expr.P("data"));
        var outputs = new Dictionary<string, object> { ["other"] = "value" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldNotExists_MissingField_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("notExists", Expr.P("data"));
        var outputs = new Dictionary<string, object> { ["other"] = "value" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldNotExists_NullField_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("notExists", Expr.P("data"));
        var outputs = new Dictionary<string, object> { ["data"] = null! };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    #endregion

    #region Comparison Tests - Numbers

    [Fact]
    public void Evaluate_FieldGreaterThan_Numbers_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("gt", Expr.P("score"), Expr.V(50));
        var outputs = new Dictionary<string, object> { ["score"] = 75 };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldGreaterThan_Numbers_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("gt", Expr.P("score"), Expr.V(50));
        var outputs = new Dictionary<string, object> { ["score"] = 25 };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldLessThan_Numbers_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("lt", Expr.P("score"), Expr.V(50));
        var outputs = new Dictionary<string, object> { ["score"] = 25 };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldLessThan_Numbers_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("lt", Expr.P("score"), Expr.V(50));
        var outputs = new Dictionary<string, object> { ["score"] = 75 };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldGreaterThan_DifferentNumericTypes_Works()
    {
        // Arrange - Comparing int field with long value
        var condition = Expr.Op("gt", Expr.P("count"), Expr.V(50L)); // long
        var outputs = new Dictionary<string, object> { ["count"] = 100 };  // int

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    #endregion

    #region Comparison Tests - Strings

    [Fact]
    public void Evaluate_FieldGreaterThan_Strings_OrdinalComparison()
    {
        // Arrange
        var condition = Expr.Op("gt", Expr.P("name"), Expr.V("Alice"));
        var outputs = new Dictionary<string, object> { ["name"] = "Bob" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert - "Bob" > "Alice" (ordinal comparison)
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldLessThan_Strings_OrdinalComparison()
    {
        // Arrange
        var condition = Expr.Op("lt", Expr.P("name"), Expr.V("Bob"));
        var outputs = new Dictionary<string, object> { ["name"] = "Alice" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert - "Alice" < "Bob" (ordinal comparison)
        result.Should().BeTrue();
    }

    #endregion

    #region Contains Tests

    [Fact]
    public void Evaluate_FieldContains_String_IsCaseSensitiveUnlessAskedToIgnoreCase()
    {
        // Arrange
        var condition = Expr.Op("contains", Expr.P("message"), Expr.V("error"));
        var outputs = new Dictionary<string, object> { ["message"] = "An ERROR occurred" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert - Case insensitive
        result.Should().BeFalse();
        Expr.Holds(Expr.OpWith("contains", """{"ignoreCase": true}""", Expr.P("message"), Expr.V("error")), outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldContains_String_NotFound_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("contains", Expr.P("message"), Expr.V("error"));
        var outputs = new Dictionary<string, object> { ["message"] = "Success" };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldContains_Collection_ReturnsTrue()
    {
        // Arrange
        var condition = Expr.Op("contains", Expr.P("tags"), Expr.V("important"));
        var outputs = new Dictionary<string, object>
        {
            ["tags"] = new List<string> { "urgent", "important", "reviewed" }
        };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldContains_Collection_NotFound_ReturnsFalse()
    {
        // Arrange
        var condition = Expr.Op("contains", Expr.P("tags"), Expr.V("important"));
        var outputs = new Dictionary<string, object>
        {
            ["tags"] = new List<string> { "urgent", "reviewed" }
        };

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert
        result.Should().BeFalse();
    }

    #endregion

    #region Edge Cases

    [Fact]
    public void Evaluate_NoOutputs_FieldCondition_IsMissingValue()
    {
        var condition = Expr.Op("equals", Expr.P("status"), Expr.V("success"));
        Dictionary<string, object>? outputs = null;

        var act = () => Expr.Holds(condition, outputs, null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    [Fact]
    public void Evaluate_NoOutputs_AlwaysCondition_ReturnsTrue()
    {
        // Arrange
        Expression? condition = null;
        Dictionary<string, object>? outputs = null;

        // Act
        var result = Expr.Holds(condition, outputs, null, null);

        // Assert - Always condition doesn't need outputs
        result.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_EmptyOutputs_FieldCondition_IsMissingValue()
    {
        var condition = Expr.Op("equals", Expr.P("status"), Expr.V("success"));
        var outputs = new Dictionary<string, object>();

        var act = () => Expr.Holds(condition, outputs, null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    // Formerly false: a null cannot be compared. Now it is missing_value, not false.
    [Fact]
    public void Evaluate_NullValues_Comparison_IsMissingValue()
    {
        var condition = Expr.Op("gt", Expr.P("score"), Expr.V(50));
        var outputs = new Dictionary<string, object> { ["score"] = null! };

        var act = () => Expr.Holds(condition, outputs, null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    // Formerly null == null held. Null is now tested with isNull, and a null operand is refused when loaded.
    [Fact]
    public void Evaluate_FieldEquals_Null_IsMissingValue_UseIsNull()
    {
        var condition = Expr.Op("equals", Expr.P("data"), Expr.V(null));
        var outputs = new Dictionary<string, object> { ["data"] = null! };

        ExpressionRegistry.BuiltIn.Check(condition).Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.MissingValue);
        var act = () => Expr.Holds(condition, outputs, null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
        Expr.Holds(Expr.Op("isNull", Expr.P("data")), outputs).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_MissingField_IsMissingValue()
    {
        var condition = Expr.Op("equals", Expr.P("missing"), Expr.V("value"));
        var outputs = new Dictionary<string, object> { ["other"] = "value" };

        var act = () => Expr.Holds(condition, outputs, null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
    }

    #endregion

    #region Expression GetDescription Tests

    // An unconditional edge has no condition to describe.
    [Fact]
    public void GetDescription_Unconditional_IsNull() =>
        new Edge { From = "a", To = "b" }.DescribeCondition().Should().BeNull();

    [Fact]
    public void GetDescription_FieldEquals_ReturnsCorrectString()
    {
        // Arrange
        var condition = Expr.Op("equals", Expr.P("status"), Expr.V("success"));

        // Act
        var description = condition.GetDescription();

        // Assert
        description.Should().Be("status == \"success\"");
    }

    [Fact]
    public void GetDescription_FieldGreaterThan_ReturnsCorrectString()
    {
        // Arrange
        var condition = Expr.Op("gt", Expr.P("score"), Expr.V(50));

        // Act
        var description = condition.GetDescription();

        // Assert
        description.Should().Be("score > 50");
    }

    [Fact]
    public void GetDescription_FieldContains_ReturnsCorrectString()
    {
        // Arrange
        var condition = Expr.Op("contains", Expr.P("message"), Expr.V("error"));

        // Act
        var description = condition.GetDescription();

        // Assert
        description.Should().Be("contains(message, \"error\")");
    }

    [Fact]
    public void GetDescription_Default_ReturnsCorrectString()
    {
        // Arrange
        var edge = new Edge { From = "a", To = "b", IsDefault = true };

        // Act
        var description = edge.DescribeCondition();

        // Assert
        description.Should().Be("default");
    }

    #endregion

    #region Default Edge Tests

    [Fact]
    public void DefaultEdge_FiresWhenNoRegularConditionsMatch()
    {
        // Arrange
        var condition1 = Expr.Op("equals", Expr.P("status"), Expr.V("low"));

        var condition2 = Expr.Op("equals", Expr.P("status"), Expr.V("high"));

        var outputs = new Dictionary<string, object> { ["status"] = "medium" };

        // Act
        var result1 = Expr.Holds(condition1, outputs, null, null);
        var result2 = Expr.Holds(condition2, outputs, null, null);

        // Assert
        result1.Should().BeFalse("regular condition should not match");
        result2.Should().BeFalse("regular condition should not match");
        // Default edge should be used when both regular conditions fail
        // This will be tested in integration tests with the orchestrator
    }

    [Fact]
    public void DefaultEdge_DoesNotFireWhenRegularConditionMatches()
    {
        // Arrange
        var regularCondition = Expr.Op("equals", Expr.P("status"), Expr.V("success"));

        var outputs = new Dictionary<string, object> { ["status"] = "success" };

        // Act
        var regularResult = Expr.Holds(regularCondition, outputs, null, null);

        // Assert
        regularResult.Should().BeTrue("regular condition should match");
        // Default edge should NOT be used - verified in integration tests
    }

    #endregion

    #region Phase 1 — Compound Logic Tests (And / Or / Not)

    [Fact]
    public void Evaluate_And_BothTrue_ReturnsTrue()
    {
        var condition = Expr.Op("all", Expr.Op("equals", Expr.P("a"), Expr.V("x")), Expr.Op("equals", Expr.P("b"), Expr.V("y")));
        var outputs = new Dictionary<string, object> { ["a"] = "x", ["b"] = "y" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_And_OneFalse_ReturnsFalse()
    {
        var condition = Expr.Op("all", Expr.Op("equals", Expr.P("a"), Expr.V("x")), Expr.Op("equals", Expr.P("b"), Expr.V("y")));
        var outputs = new Dictionary<string, object> { ["a"] = "x", ["b"] = "WRONG" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    // Formerly vacuously true. An operator with too few operands is an arity error when loaded.
    [Fact]
    public void Evaluate_And_EmptyConditions_IsAnArityError()
    {
        ExpressionRegistry.BuiltIn.Check(Expr.Op("all")).Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.Arity);
        var act = () => Expr.Holds(Expr.Op("all"), new Dictionary<string, object>(), null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.Arity);
    }

    [Fact]
    public void Evaluate_Or_OneTrue_ReturnsTrue()
    {
        var condition = Expr.Op("any", Expr.Op("equals", Expr.P("status"), Expr.V("urgent")), Expr.Op("gt", Expr.P("priority"), Expr.V(8)));
        var outputs = new Dictionary<string, object> { ["status"] = "normal", ["priority"] = 10 };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_Or_AllFalse_ReturnsFalse()
    {
        var condition = Expr.Op("any", Expr.Op("equals", Expr.P("status"), Expr.V("urgent")), Expr.Op("gt", Expr.P("priority"), Expr.V(8)));
        var outputs = new Dictionary<string, object> { ["status"] = "normal", ["priority"] = 5 };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_Or_EmptyConditions_IsAnArityError() =>
        ExpressionRegistry.BuiltIn.Check(Expr.Op("any")).Should().ContainSingle(issue => issue.Code == ExpressionErrorCode.Arity);

    [Fact]
    public void Evaluate_Not_True_ReturnsFalse()
    {
        var condition = Expr.Op("not", Expr.Op("equals", Expr.P("verified"), Expr.V("true")));
        var outputs = new Dictionary<string, object> { ["verified"] = "true" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_Not_False_ReturnsTrue()
    {
        var condition = Expr.Op("not", Expr.Op("equals", Expr.P("verified"), Expr.V("true")));
        var outputs = new Dictionary<string, object> { ["verified"] = "false" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_NestedAndOr_EvaluatesCorrectly()
    {
        // And(Or(a=="x", b=="y"), Not(c=="z"))
        // outputs: a="x", b="no", c="other" → Or is true (a matches), Not is true (c!="z") → And=true
        var condition = Expr.Op("all", Expr.Op("any", Expr.Op("equals", Expr.P("a"), Expr.V("x")), Expr.Op("equals", Expr.P("b"), Expr.V("y"))), Expr.Op("not", Expr.Op("equals", Expr.P("c"), Expr.V("z"))));
        var outputs = new Dictionary<string, object> { ["a"] = "x", ["b"] = "no", ["c"] = "other" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"all": [{"equals": ["${a}", "x"]}, {"default": []}]}""")]
    [InlineData("""{"any": {"default": []}}""")]
    [InlineData("""{"not": {"default": []}}""")]
    public void Default_IsNotAnExpression_SoItCannotBeNested(string json)
    {
        // A default is a property of an edge, not an operator.
        ExpressionRegistry.BuiltIn.Check(Expr.Parse(json))
            .Should().Contain(issue => issue.Code == ExpressionErrorCode.UnknownOperator);
    }

    [Fact]
    public void GetDescription_And_ReturnsNestedString()
    {
        var condition = Expr.Op("all", Expr.Op("equals", Expr.P("a"), Expr.V("x")), Expr.Op("equals", Expr.P("b"), Expr.V("y")));

        condition.GetDescription().Should().Be("(a == \"x\") and (b == \"y\")");
    }

    [Fact]
    public void GetDescription_Or_ReturnsNestedString()
    {
        var condition = Expr.Op("any", Expr.Op("equals", Expr.P("status"), Expr.V("urgent")), Expr.Op("gt", Expr.P("priority"), Expr.V(8)));

        condition.GetDescription().Should().Be("(status == \"urgent\") or (priority > 8)");
    }

    [Fact]
    public void GetDescription_Not_ReturnsNestedString()
    {
        var condition = Expr.Op("not", Expr.Op("equals", Expr.P("verified"), Expr.V(true)));

        condition.GetDescription().Should().Be("not (verified == true)");
    }

    #endregion

    #region Phase 2 — Advanced String Condition Tests

    [Fact]
    public void Evaluate_FieldStartsWith_Match_ReturnsTrue()
    {
        var condition = Expr.Op("startsWith", Expr.P("intent"), Expr.V("billing/"));
        var outputs = new Dictionary<string, object> { ["intent"] = "billing/general" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldStartsWith_NoMatch_ReturnsFalse()
    {
        var condition = Expr.Op("startsWith", Expr.P("intent"), Expr.V("billing/"));
        var outputs = new Dictionary<string, object> { ["intent"] = "general/billing" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldEndsWith_Match_ReturnsTrue()
    {
        var condition = Expr.Op("endsWith", Expr.P("code"), Expr.V("_billing"));
        var outputs = new Dictionary<string, object> { ["code"] = "code_billing" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldEndsWith_NoMatch_ReturnsFalse()
    {
        var condition = Expr.Op("endsWith", Expr.P("code"), Expr.V("_billing"));
        var outputs = new Dictionary<string, object> { ["code"] = "billing_code" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldMatchesRegex_Match_ReturnsTrue()
    {
        var condition = Expr.Op("matches", Expr.P("response"), Expr.V(@"^(yes|sure|ok)$"));
        var outputs = new Dictionary<string, object> { ["response"] = "yes" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldMatchesRegex_NoMatch_ReturnsFalse()
    {
        var condition = Expr.Op("matches", Expr.P("response"), Expr.V(@"^(yes|sure|ok)$"));
        var outputs = new Dictionary<string, object> { ["response"] = "nope" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldMatchesRegex_IgnoreCase_ReturnsTrue()
    {
        var condition = Expr.OpWith("matches", """{"options": "ignoreCase"}""", Expr.P("intent"), Expr.V("^yes$"));
        var outputs = new Dictionary<string, object> { ["intent"] = "YES" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    // Formerly a match that timed out was a non-match. Now it exceeds the expression's evaluation time.
    [Fact]
    public void Evaluate_FieldMatchesRegex_Timeout_IsLimitExceeded()
    {
        var condition = Expr.Op("matches", Expr.P("body"), Expr.V("^(a+)+$"));
        var outputs = new Dictionary<string, object> { ["body"] = new string('a', 30) + "!" };

        var act = () => ExpressionEvaluator.Test(condition, new ExpressionScope
        {
            Outputs = outputs,
            Limits = ExpressionLimits.Default with { EvaluationTime = TimeSpan.FromMilliseconds(1) }
        });

        var failure = act.Should().Throw<ExpressionException>().Which;
        failure.Code.Should().Be(ExpressionErrorCode.LimitExceeded);
        failure.Limit.Should().Be("evaluationTime");
    }

    // Formerly true. A null field is now tested with isNull; isEmpty takes text, lists and objects.
    [Fact]
    public void Evaluate_FieldIsEmpty_NullField_IsMissingValue_UseIsNull()
    {
        var condition = Expr.Op("isEmpty", Expr.P("summary"));
        var outputs = new Dictionary<string, object> { ["summary"] = null! };

        var act = () => Expr.Holds(condition, outputs, null, null);
        act.Should().Throw<ExpressionException>().Which.Code.Should().Be(ExpressionErrorCode.MissingValue);
        Expr.Holds(Expr.Op("isNull", Expr.P("summary")), outputs).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldIsEmpty_EmptyString_ReturnsTrue()
    {
        var condition = Expr.Op("isEmpty", Expr.P("summary"));
        var outputs = new Dictionary<string, object> { ["summary"] = "" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldIsEmpty_WhitespaceOnly_ReturnsTrue()
    {
        var condition = Expr.Op("isEmpty", Expr.P("summary"));
        var outputs = new Dictionary<string, object> { ["summary"] = "   " };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldIsEmpty_NonEmpty_ReturnsFalse()
    {
        var condition = Expr.Op("isEmpty", Expr.P("summary"));
        var outputs = new Dictionary<string, object> { ["summary"] = "hello" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldIsNotEmpty_NonEmpty_ReturnsTrue()
    {
        var condition = Expr.Op("isNotEmpty", Expr.P("draft"));
        var outputs = new Dictionary<string, object> { ["draft"] = "Some content" };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldIsNotEmpty_EmptyString_ReturnsFalse()
    {
        var condition = Expr.Op("isNotEmpty", Expr.P("draft"));
        var outputs = new Dictionary<string, object> { ["draft"] = "" };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldStartsWith_JsonElementField_Works()
    {
        var condition = Expr.Op("startsWith", Expr.P("intent"), Expr.V("billing/"));
        var je = JsonDocument.Parse("\"billing/general\"").RootElement;
        var outputs = new Dictionary<string, object> { ["intent"] = je };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    #endregion

    #region Phase 3 — Collection Condition Tests

    [Fact]
    public void Evaluate_FieldContainsAny_OneMatch_ReturnsTrue()
    {
        var condition = Expr.Op("containsAny", Expr.P("tags"), Expr.V(new[] { "urgent", "escalate" }));
        var outputs = new Dictionary<string, object> { ["tags"] = new List<string> { "billing", "urgent" } };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldContainsAny_NoMatch_ReturnsFalse()
    {
        var condition = Expr.Op("containsAny", Expr.P("tags"), Expr.V(new[] { "urgent", "escalate" }));
        var outputs = new Dictionary<string, object> { ["tags"] = new List<string> { "billing" } };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldContainsAny_EmptyField_ReturnsFalse()
    {
        var condition = Expr.Op("containsAny", Expr.P("tags"), Expr.V(new[] { "urgent" }));
        var outputs = new Dictionary<string, object> { ["tags"] = new List<string>() };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldContainsAny_EmptyValues_ReturnsFalse()
    {
        var condition = Expr.Op("containsAny", Expr.P("tags"), Expr.V(Array.Empty<string>()));
        var outputs = new Dictionary<string, object> { ["tags"] = new List<string> { "urgent" } };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldContainsAll_AllMatch_ReturnsTrue()
    {
        var condition = Expr.Op("containsAll", Expr.P("required_steps"), Expr.V(new[] { "verified", "payment_ok" }));
        var outputs = new Dictionary<string, object> { ["required_steps"] = new List<string> { "verified", "payment_ok", "reviewed" } };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldContainsAll_PartialMatch_ReturnsFalse()
    {
        var condition = Expr.Op("containsAll", Expr.P("required_steps"), Expr.V(new[] { "verified", "payment_ok" }));
        var outputs = new Dictionary<string, object> { ["required_steps"] = new List<string> { "verified" } };

        Expr.Holds(condition, outputs, null, null).Should().BeFalse();
    }

    [Fact]
    public void Evaluate_FieldContainsAll_EmptyValues_ReturnsTrue()
    {
        var condition = Expr.Op("containsAll", Expr.P("required_steps"), Expr.V(Array.Empty<string>()));
        var outputs = new Dictionary<string, object> { ["required_steps"] = new List<string> { "verified" } };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue("vacuously true");
    }

    [Fact]
    public void Evaluate_FieldContainsAny_JsonElementArray_ReturnsTrue()
    {
        var condition = Expr.Op("containsAny", Expr.P("tags"), Expr.V(new[] { "urgent", "escalate" }));
        var je = JsonDocument.Parse("[\"billing\",\"urgent\"]").RootElement;
        var outputs = new Dictionary<string, object> { ["tags"] = je };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldContainsAll_JsonElementArray_ReturnsTrue()
    {
        var condition = Expr.Op("containsAll", Expr.P("required_steps"), Expr.V(new[] { "verified", "payment_ok" }));
        var je = JsonDocument.Parse("[\"verified\",\"payment_ok\",\"reviewed\"]").RootElement;
        var outputs = new Dictionary<string, object> { ["required_steps"] = je };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    #endregion

    #region Phase 4 — Numeric Gap Fix Tests

    [Fact]
    public void Evaluate_FieldGreaterThan_ShortType_Works()
    {
        var condition = Expr.Op("gt", Expr.P("val"), Expr.V(10));
        var outputs = new Dictionary<string, object> { ["val"] = (short)50 };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldGreaterThan_ByteType_Works()
    {
        var condition = Expr.Op("gt", Expr.P("val"), Expr.V(10));
        var outputs = new Dictionary<string, object> { ["val"] = (byte)200 };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    [Fact]
    public void Evaluate_FieldGreaterThan_JsonElementNumeric_Works()
    {
        var condition = Expr.Op("gt", Expr.P("score"), Expr.V(50));
        var je = JsonDocument.Parse("75").RootElement;
        var outputs = new Dictionary<string, object> { ["score"] = je };

        Expr.Holds(condition, outputs, null, null).Should().BeTrue();
    }

    #endregion
}
