using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Core.Expressions;

/// <summary>A problem an expression has before it runs.</summary>
/// <param name="At">Where in the expression: a JSON-path-like location such as <c>$.all[1].gt</c>.</param>
public sealed record ExpressionIssue(ExpressionErrorCode Code, string Message, string At)
{
    public string CodeName => ExpressionErrors.Code(Code);

    public override string ToString() => $"{CodeName} at {At}: {Message}";
}

/// <summary>
/// Every operator an expression may use: the built-in operators, whose contracts are
/// <see cref="ExpressionOperators.Descriptors"/>. Checks expressions when they are loaded: unknown operators, the number of
/// arguments, options, the types of literal operands, and the depth and node limits.
/// </summary>
public sealed class ExpressionRegistry
{
    private ExpressionRegistry()
    {
    }

    /// <summary>The built-in operators.</summary>
    public static ExpressionRegistry BuiltIn { get; } = new();

    /// <summary>The contract of the operator named <paramref name="name"/>, if there is one.</summary>
    public OperatorDescriptor? Find(string name) => ExpressionOperators.Find(name);

    internal bool TryResolve(
        string name,
        [NotNullWhen(true)] out OperatorDescriptor? descriptor,
        [NotNullWhen(true)] out Func<OperatorCall, object?>? implementation)
    {
        descriptor = ExpressionOperators.Find(name);
        implementation = null;
        return descriptor is not null && BuiltInOperators.Implementations.TryGetValue(name, out implementation);
    }

    /// <summary>The problems an expression has, empty when it can run.</summary>
    public IReadOnlyList<ExpressionIssue> Check(Expression expression, ExpressionLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        limits ??= ExpressionLimits.Default;
        var issues = new List<ExpressionIssue>();
        var nodes = 0;
        Visit(expression, "$", 0);
        return issues;

        void Visit(Expression current, string at, int depth)
        {
            switch (current)
            {
                case ItemExpression:
                    issues.Add(new ExpressionIssue(ExpressionErrorCode.InvalidArgument,
                        "An item is read only inside a list operator.", at));
                    return;
                case OperatorExpression op:
                    var here = $"{at}.{op.Operator}";
                    if (depth >= limits.Depth)
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.LimitExceeded,
                            $"Expressions nest at most {limits.Depth} deep.", here));
                        return;
                    }
                    if (++nodes == limits.Nodes + 1)
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.LimitExceeded,
                            $"An expression has at most {limits.Nodes} operators.", here));
                    }
                    var descriptor = Find(op.Operator);
                    if (descriptor is null)
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.UnknownOperator,
                            $"No operator or registered function is named '{op.Operator}'.", here));
                        foreach (var (argument, index) in op.Arguments.Select((argument, index) => (argument, index)))
                            Visit(argument, $"{here}[{index}]", depth + 1);
                        return;
                    }

                    var operands = ExpressionSyntax.Operands(op, descriptor);
                    if (operands.Count < descriptor.MinArity || (descriptor.MaxArity is { } max && operands.Count > max))
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.Arity,
                            $"'{op.Operator}' takes {DescribeArity(descriptor)}, not {operands.Count}.", here));
                    }
                    if (ExpressionSyntax.Options(op, descriptor) is { } options)
                        CheckOptions(descriptor, options, $"{here}[{op.Arguments.Count - 1}]");

                    for (var index = 0; index < operands.Count; index++)
                    {
                        var operandAt = $"{here}[{index}]";
                        CheckOperandType(descriptor, index, operands[index], operandAt);
                        Visit(operands[index], operandAt, depth + 1);
                    }
                    CheckLiteralKinds(descriptor, operands, here);
                    return;
            }
        }

        void CheckOptions(OperatorDescriptor descriptor, JsonElement options, string at)
        {
            foreach (var property in options.EnumerateObject())
            {
                var option = descriptor.Option(property.Name)!;
                var kind = ExpressionValues.KindOf(property.Value);
                if ((option.Type & ExpressionValues.TypeOf(kind)) == 0)
                {
                    issues.Add(new ExpressionIssue(ExpressionErrorCode.TypeMismatch,
                        $"The option '{option.Name}' of '{descriptor.Name}' takes {OperatorCall.DescribeTypes(option.Type)}.",
                        at));
                    continue;
                }
                if (option.Values.Count > 0 && kind == ExpressionValues.Kind.Text)
                {
                    foreach (var part in property.Value.GetString()!.Split(',', StringSplitOptions.TrimEntries))
                    {
                        if (!option.Values.Contains(part))
                        {
                            issues.Add(new ExpressionIssue(ExpressionErrorCode.InvalidArgument,
                                $"The option '{option.Name}' of '{descriptor.Name}' takes {string.Join(", ", option.Values)}; " +
                                $"not '{part}'.", at));
                        }
                    }
                }
            }
        }

        void CheckOperandType(OperatorDescriptor descriptor, int index, Expression operand, string at)
        {
            var type = descriptor.OperandType(index);
            var produced = operand switch
            {
                LiteralExpression literal => ExpressionValues.TypeOf(ExpressionValues.KindOf(literal.Value)),
                OperatorExpression op when Find(op.Operator) is { } inner => inner.Result,
                _ => ExpressionTypes.Any
            };
            if (produced == ExpressionTypes.Null && !type.HasFlag(ExpressionTypes.Null) && !descriptor.AcceptsMissing)
            {
                issues.Add(new ExpressionIssue(ExpressionErrorCode.MissingValue,
                    $"'{descriptor.Name}' does not take null there; test for null with isNull or exists.", at));
            }
            else if ((produced & type) == 0)
            {
                issues.Add(new ExpressionIssue(ExpressionErrorCode.TypeMismatch,
                    $"'{descriptor.Name}' takes {OperatorCall.DescribeTypes(type)} there, not " +
                    $"{OperatorCall.DescribeTypes(produced)}.", at));
            }
        }

        // Comparisons need operands of one type; literals of different types can never be compared.
        void CheckLiteralKinds(OperatorDescriptor descriptor, IReadOnlyList<Expression> operands, string at)
        {
            if (descriptor.Category != OperatorCategory.Comparison || descriptor.Operands.Count != 1 ||
                descriptor.Operands[0] is not (ExpressionTypes.Value or ExpressionTypes.Ordered))
                return;
            var kinds = operands.OfType<LiteralExpression>()
                .Select(literal => ExpressionValues.KindOf(literal.Value))
                .Where(kind => kind != ExpressionValues.Kind.Null)
                .Distinct()
                .ToList();
            if (kinds.Count > 1)
            {
                issues.Add(new ExpressionIssue(ExpressionErrorCode.TypeMismatch,
                    $"'{descriptor.Name}' compares {string.Join(" with ", kinds.Select(ExpressionValues.Describe))}.", at));
            }
        }
    }

    /// <summary>Throws the first problem an expression has, as an <see cref="ExpressionException"/>.</summary>
    public void Validate(Expression expression, ExpressionLimits? limits = null)
    {
        if (Check(expression, limits) is [var first, ..])
            throw new ExpressionException(first.Code, $"{first.Message} (at {first.At})");
    }

    internal static string DescribeArity(OperatorDescriptor descriptor) => descriptor.MaxArity switch
    {
        null => $"at least {descriptor.MinArity} operand{(descriptor.MinArity == 1 ? "" : "s")}",
        { } max when max == descriptor.MinArity => $"{max} operand{(max == 1 ? "" : "s")}",
        { } max => $"{descriptor.MinArity} to {max} operands"
    };
}
