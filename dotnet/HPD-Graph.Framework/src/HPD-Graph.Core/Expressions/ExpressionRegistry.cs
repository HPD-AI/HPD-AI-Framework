using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Core.Expressions;

/// <summary>A problem an expression has before it runs.</summary>
/// <param name="At">
/// Where in the checked expression, from its root <c>$</c>: a JSON-path-like location such as <c>$.all[1].gt</c>.
/// </param>
/// <param name="Operator">The operator or function the problem concerns, or null when it concerns none.</param>
public sealed record ExpressionIssue(ExpressionErrorCode Code, string Message, string At, string? Operator = null)
{
    public string CodeName => ExpressionErrors.Code(Code);

    public override string ToString() => $"{CodeName} at {At}: {Message}";
}

/// <summary>
/// Every operator an expression may use: the built-in operators, whose contracts are
/// <see cref="ExpressionOperators.Descriptors"/>, and the functions a host registered. Checks expressions when they are
/// loaded: unknown operators, the number of arguments, options, the types of literal operands, and the depth and node
/// limits.
/// </summary>
public sealed class ExpressionRegistry
{
    private static readonly ConditionalWeakTable<IServiceProvider, ExpressionRegistry> ByServices = new();

    private readonly Dictionary<string, IGraphFunction> _functions;

    private ExpressionRegistry(Dictionary<string, IGraphFunction> functions)
    {
        _functions = functions;
    }

    // Option names are never operator names, so a trailing options object never reads as an operator.
    private static readonly HashSet<string> OptionNames =
        [.. ExpressionOperators.Descriptors.SelectMany(descriptor => descriptor.Options).Select(option => option.Name)];

    /// <summary>The built-in operators alone.</summary>
    public static ExpressionRegistry BuiltIn { get; } = new(new Dictionary<string, IGraphFunction>(StringComparer.Ordinal));

    /// <summary>The built-in operators and <paramref name="functions"/>.</summary>
    /// <exception cref="ArgumentException">A function takes a built-in operator's name, an option's name, a reserved
    /// key, or another function's name.</exception>
    public static ExpressionRegistry Create(IEnumerable<IGraphFunction> functions)
    {
        ArgumentNullException.ThrowIfNull(functions);
        var byName = new Dictionary<string, IGraphFunction>(StringComparer.Ordinal);
        foreach (var function in functions)
        {
            var descriptor = function.Descriptor ?? throw new ArgumentException("A function needs a descriptor.", nameof(functions));
            var name = descriptor.Name;
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("A function needs a name.", nameof(functions));
            if (ExpressionJson.IsReservedKey(name) || ExpressionOperators.Descriptor(name) is not null)
                throw new ArgumentException($"The function '{name}' takes the name of a built-in operator.", nameof(functions));
            if (OptionNames.Contains(name))
                throw new ArgumentException(
                    $"The function '{name}' takes the name of an operator option; an options object would read as a call to it.",
                    nameof(functions));
            if (descriptor.MinArity < 0 || descriptor.MaxArity < descriptor.MinArity)
                throw new ArgumentException($"The function '{name}' has an impossible arity.", nameof(functions));
            if (descriptor.HasOptions || descriptor.PerItem.Count > 0 || descriptor.Fields.Count > 0)
                throw new ArgumentException(
                    $"The function '{name}' declares options, per-item operands or field names; a function takes plain operands only.",
                    nameof(functions));
            if (!byName.TryAdd(name, function))
                throw new ArgumentException($"Two functions are named '{name}'.", nameof(functions));
        }
        return byName.Count == 0 ? BuiltIn : new ExpressionRegistry(byName);
    }

    /// <summary>The registry of the functions registered in <paramref name="services"/>.</summary>
    public static ExpressionRegistry For(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return ByServices.GetValue(services, static provider =>
            Create(provider.GetService(typeof(IEnumerable<IGraphFunction>)) as IEnumerable<IGraphFunction> ?? []));
    }

    /// <summary>The functions registered besides the built-in operators.</summary>
    public IReadOnlyCollection<IGraphFunction> Functions => _functions.Values;

    /// <summary>
    /// The types an expression is known to produce, from the operators' declared result types: a literal's own type,
    /// text for a template, and <see cref="ExpressionTypes.Any"/> for a reference or an unknown operator.
    /// </summary>
    public ExpressionTypes ResultType(Expression expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression switch
        {
            LiteralExpression literal => ExpressionValues.TypeOf(ExpressionValues.KindOf(literal.Value)),
            TextExpression => ExpressionTypes.Text,
            OperatorExpression op => Find(op.Operator)?.Result ?? ExpressionTypes.Any,
            _ => ExpressionTypes.Any
        };
    }

    /// <summary>
    /// Whether an expression is known to produce a boolean, so it can be a condition: its <see cref="ResultType"/> is
    /// exactly <see cref="ExpressionTypes.Boolean"/>. A reference is not known to be one.
    /// </summary>
    public bool ReturnsBoolean(Expression expression) => expression switch
    {
        OperatorExpression op => Find(op.Operator)?.ReturnsBoolean ?? false,
        _ => ResultType(expression) == ExpressionTypes.Boolean
    };

    /// <summary>The contract of the operator or function named <paramref name="name"/>, if there is one.</summary>
    public OperatorDescriptor? Find(string name) =>
        ExpressionOperators.Descriptor(name) ?? (_functions.TryGetValue(name, out var function) ? function.Descriptor : null);

    internal bool TryResolve(
        string name,
        [NotNullWhen(true)] out OperatorDescriptor? descriptor,
        [NotNullWhen(true)] out Func<OperatorCall, object?>? implementation)
    {
        descriptor = ExpressionOperators.Descriptor(name);
        if (descriptor is not null)
            return BuiltInOperators.Implementations.TryGetValue(name, out implementation);
        if (_functions.TryGetValue(name, out var function))
        {
            descriptor = function.Descriptor;
            implementation = call => Call(function, call);
            return true;
        }
        implementation = null;
        return false;
    }

    private static object? Call(IGraphFunction function, OperatorCall call)
    {
        var arguments = new JsonElement[call.Count];
        for (var index = 0; index < call.Count; index++)
            arguments[index] = ExpressionValues.ToJson(call.Value(index), call);
        JsonElement Invoke() => function.Invoke(new GraphFunctionContext(arguments, call.Scope.Graph, call.Scope.Edge));
        // A non-deterministic result is recorded in the journal, so that a resumed run reads the same one.
        var result = !function.IsDeterministic && call.Scope.Recorder is { } recorder && call.NextCallKey() is { } key
            ? recorder.Record(key, call.Name, Invoke)
            : Invoke();
        var kind = ExpressionValues.KindOf(result);
        return (call.Descriptor.Result & ExpressionValues.TypeOf(kind)) != 0
            ? result
            : throw call.Error(ExpressionErrorCode.TypeMismatch,
                $"The function '{call.Name}' returned {ExpressionValues.Describe(kind)}; it declares " +
                $"{OperatorCall.DescribeTypes(call.Descriptor.Result)}.");
    }

    /// <summary>The problems an expression has, empty when it can run.</summary>
    /// <param name="unregisteredFunctions">
    /// Names that are neither built-in operators nor registered functions are functions the host has yet to register,
    /// not <c>unknown_operator</c>: for checking a graph before it runs, when its functions are not known.
    /// </param>
    /// <param name="inItem">
    /// The expression is evaluated per item, as an operand of a list operator is, so <c>${item}</c> may be read
    /// anywhere in it.
    /// </param>
    public IReadOnlyList<ExpressionIssue> Check(
        Expression expression,
        ExpressionLimits? limits = null,
        bool unregisteredFunctions = false,
        bool inItem = false)
    {
        ArgumentNullException.ThrowIfNull(expression);
        limits ??= ExpressionLimits.Default;
        var issues = new List<ExpressionIssue>();
        var nodes = 0;
        Visit(expression, "$", 0, item: inItem);
        return issues;

        void Visit(Expression current, string at, int depth, bool item)
        {
            switch (current)
            {
                case ItemExpression when !item:
                    issues.Add(new ExpressionIssue(ExpressionErrorCode.InvalidArgument,
                        "An item is read only inside a list operator.", at));
                    return;
                case TextExpression text:
                    for (var index = 0; index < text.Parts.Count; index++)
                        Visit(text.Parts[index], $"{at}.text[{index}]", depth, item);
                    return;
                case OperatorExpression op:
                    // A bare array's elements are at the array's own indexes: $.in[1][0], not $.in[1].list[0].
                    var here = op.WrittenAsArray ? at : $"{at}.{op.Operator}";
                    if (depth >= limits.Depth)
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.LimitExceeded,
                            $"Expressions nest at most {limits.Depth} deep.", here, op.Operator));
                        return;
                    }
                    if (++nodes == limits.Nodes + 1)
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.LimitExceeded,
                            $"An expression has at most {limits.Nodes} operators.", here, op.Operator));
                    }
                    var descriptor = Find(op.Operator);
                    if (descriptor is null)
                    {
                        if (ExpressionJson.IsReservedKey(op.Operator) || !unregisteredFunctions)
                        {
                            issues.Add(new ExpressionIssue(ExpressionErrorCode.UnknownOperator,
                                $"No operator or registered function is named '{op.Operator}'.", here, op.Operator));
                        }
                        foreach (var (argument, index) in op.Arguments.Select((argument, index) => (argument, index)))
                            Visit(argument, $"{here}[{index}]", depth + 1, item);
                        return;
                    }

                    var operands = op.Arguments;
                    if (operands.Count < descriptor.MinArity || (descriptor.MaxArity is { } max && operands.Count > max))
                    {
                        issues.Add(new ExpressionIssue(ExpressionErrorCode.Arity,
                            $"'{op.Operator}' takes {DescribeArity(descriptor)}, not {operands.Count}.", here, op.Operator));
                    }
                    if (op.Options is { } options)
                        CheckOptions(descriptor, options, $"{here}[{op.Arguments.Count}]");

                    for (var index = 0; index < operands.Count; index++)
                    {
                        var operandAt = $"{here}[{index}]";
                        CheckOperandType(descriptor, index, operands[index], operandAt);
                        if (descriptor.FieldShape(index) is var shape and not FieldShapes.None)
                            CheckFieldPaths(descriptor, shape, operands[index], operandAt);
                        Visit(operands[index], operandAt, depth + 1, item || descriptor.IsPerItem(index));
                    }
                    CheckLiteralKinds(descriptor, operands, here);
                    return;
            }
        }

        void CheckOptions(OperatorDescriptor descriptor, JsonElement options, string at)
        {
            if (!descriptor.HasOptions)
            {
                issues.Add(new ExpressionIssue(ExpressionErrorCode.Arity, $"'{descriptor.Name}' takes no options.", at, descriptor.Name));
                return;
            }
            foreach (var property in options.EnumerateObject())
            {
                if (descriptor.Option(property.Name) is not { } option)
                {
                    issues.Add(new ExpressionIssue(ExpressionErrorCode.Arity,
                        $"'{descriptor.Name}' has no option '{property.Name}'; it takes " +
                        $"{string.Join(", ", descriptor.Options.Select(declared => declared.Name))}.", at, descriptor.Name));
                    continue;
                }
                var kind = ExpressionValues.KindOf(property.Value);
                // A comma-list option may also be written as a list of text: ["ignoreCase", "multiline"].
                var listed = option.CommaList && kind == ExpressionValues.Kind.List;
                if (listed ? property.Value.EnumerateArray().Any(element => element.ValueKind != JsonValueKind.String)
                           : (option.Type & ExpressionValues.TypeOf(kind)) == 0)
                {
                    issues.Add(new ExpressionIssue(ExpressionErrorCode.TypeMismatch,
                        $"The option '{option.Name}' of '{descriptor.Name}' takes {OperatorCall.DescribeTypes(option.Type)}" +
                        (option.CommaList ? " or a list of text." : "."),
                        at, descriptor.Name));
                    continue;
                }
                if (option.Values.Count > 0 && (kind == ExpressionValues.Kind.Text || listed))
                {
                    IEnumerable<string> parts = listed
                        ? property.Value.EnumerateArray().Select(element => element.GetString()!)
                        : option.CommaList
                            ? property.Value.GetString()!.Split(',', StringSplitOptions.TrimEntries)
                            : [property.Value.GetString()!];
                    foreach (var part in parts)
                    {
                        if (!option.Values.Contains(part))
                        {
                            issues.Add(new ExpressionIssue(ExpressionErrorCode.InvalidArgument,
                                $"The option '{option.Name}' of '{descriptor.Name}' takes {string.Join(", ", option.Values)}; " +
                                $"not '{part}'.", at, descriptor.Name));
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
                TextExpression => ExpressionTypes.Text,
                OperatorExpression op when Find(op.Operator) is { } inner => inner.Result,
                _ => ExpressionTypes.Any
            };
            if (produced == ExpressionTypes.Null && !type.HasFlag(ExpressionTypes.Null) && !descriptor.AcceptsMissing)
            {
                issues.Add(new ExpressionIssue(ExpressionErrorCode.MissingValue,
                    $"'{descriptor.Name}' does not take null there; test for null with isNull or exists.", at, descriptor.Name));
            }
            else if ((produced & type) == 0)
            {
                issues.Add(new ExpressionIssue(ExpressionErrorCode.TypeMismatch,
                    $"'{descriptor.Name}' takes {OperatorCall.DescribeTypes(type)} there, not " +
                    $"{OperatorCall.DescribeTypes(produced)}.", at, descriptor.Name));
            }
        }

        // A path written as literal text at a field position follows the path grammar, in each shape the position takes.
        void CheckFieldPaths(OperatorDescriptor descriptor, FieldShapes shape, Expression operand, string at)
        {
            var paths = new List<JsonElement>();
            switch (operand)
            {
                case LiteralExpression { Value.ValueKind: JsonValueKind.String } text:
                    paths.Add(text.Value);
                    break;
                case LiteralExpression { Value.ValueKind: JsonValueKind.Array } list when shape.HasFlag(FieldShapes.PathList):
                    paths.AddRange(list.Value.EnumerateArray());
                    break;
                case OperatorExpression { Operator: ExpressionOperators.List } list when shape.HasFlag(FieldShapes.PathList):
                    paths.AddRange(list.Arguments.OfType<LiteralExpression>().Select(literal => literal.Value));
                    break;
                case LiteralExpression { Value.ValueKind: JsonValueKind.Object } renames when shape.HasFlag(FieldShapes.Renames):
                    paths.AddRange(renames.Value.EnumerateObject().Select(pair => pair.Value));
                    break;
                case OperatorExpression { Operator: ExpressionOperators.Object } renames when shape.HasFlag(FieldShapes.Renames):
                    paths.AddRange(renames.Arguments.Where((_, index) => index % 2 == 1)
                        .OfType<LiteralExpression>().Select(literal => literal.Value));
                    break;
            }
            foreach (var path in paths.Where(path => path.ValueKind == JsonValueKind.String))
            {
                if (!ExpressionPath.TryParseRelative(path.GetString()!, out _, out var error))
                    issues.Add(new ExpressionIssue(ExpressionErrorCode.InvalidPath, error!, at, descriptor.Name));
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
                    $"'{descriptor.Name}' compares {string.Join(" with ", kinds.Select(ExpressionValues.Describe))}.", at, descriptor.Name));
            }
        }
    }

    /// <summary>Throws the first problem an expression has, as an <see cref="ExpressionException"/>.</summary>
    public void Validate(
        Expression expression,
        ExpressionLimits? limits = null,
        bool unregisteredFunctions = false,
        bool inItem = false)
    {
        if (Check(expression, limits, unregisteredFunctions, inItem) is [var first, ..])
            throw new ExpressionException(first.Code, $"{first.Message} (at {first.At})", first.Operator);
    }

    internal static string DescribeArity(OperatorDescriptor descriptor) => descriptor.MaxArity switch
    {
        null => $"at least {descriptor.MinArity} operand{(descriptor.MinArity == 1 ? "" : "s")}",
        { } max when max == descriptor.MinArity => $"{max} operand{(max == 1 ? "" : "s")}",
        { } max => $"{descriptor.MinArity} to {max} operands"
    };
}
