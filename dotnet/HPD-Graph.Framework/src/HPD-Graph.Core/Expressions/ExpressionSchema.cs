using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Graph.Core.Expressions;

/// <summary>
/// The JSON Schema (2020-12) of expressions, generated from a registry operator by operator: the built-in operators and
/// the functions a host registered. A graph config schema or a tool's parameter schema embeds it and refers to
/// <c>#/$defs/expression</c>.
/// </summary>
public static class ExpressionSchema
{
    /// <summary>The name of the definition every expression is, under <c>$defs</c>.</summary>
    public const string ExpressionDefinition = "expression";

    /// <summary>
    /// The definition of an expression that is not a bare list: what an operator's value may be when it is its one
    /// argument, since an array there is always the argument list.
    /// </summary>
    public const string SingleDefinition = "single";

    /// <summary>
    /// A schema whose <c>$defs</c> hold <c>expression</c>, <c>literal</c> and one definition per operator
    /// (<c>op.{name}</c>), each with its description, its arguments and options, and <c>x-hpd-result</c>,
    /// <c>x-hpd-approximate</c> and <c>x-hpd-category</c> annotations.
    /// </summary>
    public static JsonObject Generate(ExpressionRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var descriptors = ExpressionOperators.Descriptors
            .Concat(registry.Functions.Select(function => function.Descriptor))
            .ToList();

        var definitions = new JsonObject
        {
            [ExpressionDefinition] = new JsonObject
            {
                ["description"] = "An expression: a list of expressions, or a single one.",
                ["anyOf"] = new JsonArray(
                    Reference(SingleDefinition),
                    new JsonObject
                    {
                        ["type"] = "array",
                        ["description"] = "A list of expressions, the same as {\"list\": [...]}.",
                        ["items"] = Reference(ExpressionDefinition)
                    })
            },
            [SingleDefinition] = new JsonObject
            {
                ["description"] = "A literal, a \"${path}\" reference, text with ${...} references, or an operator applied to arguments.",
                ["anyOf"] = new JsonArray(
                [
                    new JsonObject { ["type"] = new JsonArray("number", "boolean", "null") },
                    new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Literal text, \"${path}\" for the value at a path, or text with ${...} among it. $${ writes a literal ${."
                    },
                    Reference("literal"),
                    .. descriptors.Select(descriptor => (JsonNode?)Reference("op." + descriptor.Name))
                ])
            },
            ["literal"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "A literal object or list.",
                ["properties"] = new JsonObject { ["literal"] = new JsonObject() },
                ["required"] = new JsonArray("literal"),
                ["additionalProperties"] = false
            }
        };
        foreach (var descriptor in descriptors)
            definitions["op." + descriptor.Name] = Operator(descriptor);

        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$ref"] = "#/$defs/" + ExpressionDefinition,
            ["$defs"] = definitions
        };
    }

    private static JsonObject Reference(string definition) => new() { ["$ref"] = "#/$defs/" + definition };

    private static JsonObject Operator(OperatorDescriptor descriptor)
    {
        // The argument list: the operands, then the options object when the operator has options. Options are the
        // last element exactly when every key is a declared option, and option names are never operator names, so an
        // options object never matches an operand that is an operator expression.
        JsonObject arguments;
        if (!descriptor.HasOptions)
            arguments = Arguments(descriptor, withOptions: false, count: null);
        else if (descriptor.MaxArity is { } max)
            arguments = new JsonObject
            {
                ["anyOf"] = new JsonArray(
                [
                    Arguments(descriptor, withOptions: false, count: null),
                    .. Enumerable.Range(descriptor.MinArity, max - descriptor.MinArity + 1)
                        .Select(count => (JsonNode?)Arguments(descriptor, withOptions: true, count))
                ])
            };
        else
            arguments = new JsonObject
            {
                ["anyOf"] = new JsonArray(
                    Arguments(descriptor, withOptions: false, count: null),
                    Arguments(descriptor, withOptions: true, count: null))
            };

        // One argument may be written without the list, unless it is itself a list.
        JsonNode value = descriptor.MinArity <= 1 && descriptor.MaxArity is null or >= 1
            ? new JsonObject { ["anyOf"] = new JsonArray(arguments, Reference(SingleDefinition)) }
            : arguments;

        return new JsonObject
        {
            ["type"] = "object",
            ["description"] = descriptor.Description,
            ["properties"] = new JsonObject { [descriptor.Name] = value },
            ["required"] = new JsonArray(descriptor.Name),
            ["additionalProperties"] = false,
            ["x-hpd-category"] = descriptor.Category.ToString(),
            ["x-hpd-result"] = Types(descriptor.Result),
            ["x-hpd-returns-boolean"] = descriptor.ReturnsBoolean,
            ["x-hpd-approximate"] = descriptor.Approximate
        };
    }

    /// <summary>
    /// An argument list. Without options: every arity the operator takes. With options and a <paramref name="count"/>:
    /// exactly that many operands and then the options. With options and no count (a variadic operator): operands, any
    /// of which may be options; JSON Schema cannot say "only the last", and the reader reads an options object anywhere
    /// else as an operand, which fails.
    /// </summary>
    private static JsonObject Arguments(OperatorDescriptor descriptor, bool withOptions, int? count)
    {
        var arguments = new JsonObject { ["type"] = "array" };
        var prefix = new JsonArray();
        if (count is { } operands)
        {
            for (var position = 0; position < operands; position++)
                prefix.Add((JsonNode?)Operand(descriptor, position));
            prefix.Add((JsonNode?)Options(descriptor));
            arguments["prefixItems"] = prefix;
            arguments["minItems"] = operands + 1;
            arguments["maxItems"] = operands + 1;
            return arguments;
        }

        JsonNode At(int position) => withOptions && position >= descriptor.MinArity
            ? new JsonObject { ["anyOf"] = new JsonArray(Operand(descriptor, position), Options(descriptor)) }
            : Operand(descriptor, position);
        var positional = descriptor.MaxArity ?? Math.Max(descriptor.MinArity, descriptor.Operands.Count);
        for (var position = 0; position < positional; position++)
            prefix.Add((JsonNode?)At(position));
        if (prefix.Count > 0)
            arguments["prefixItems"] = prefix;
        arguments["minItems"] = descriptor.MinArity + (withOptions ? 1 : 0);
        if (descriptor.MaxArity is { } max)
        {
            arguments["maxItems"] = max;
            arguments["items"] = false;
        }
        else
        {
            arguments["items"] = At(positional);
        }
        return arguments;
    }

    private static JsonObject Operand(OperatorDescriptor descriptor, int position)
    {
        var operand = Reference(ExpressionDefinition);
        operand["x-hpd-type"] = Types(descriptor.OperandType(position));
        if (descriptor.IsPerItem(position))
            operand["x-hpd-per-item"] = true;
        if (descriptor.FieldShape(position) is var shape and not FieldShapes.None)
        {
            operand["x-hpd-field"] = true;
            operand["x-hpd-field-shapes"] = new JsonArray(
            [
                .. new[] { (FieldShapes.Path, "path"), (FieldShapes.PathList, "pathList"), (FieldShapes.Renames, "renames") }
                    .Where(pair => shape.HasFlag(pair.Item1))
                    .Select(pair => (JsonNode?)pair.Item2)
            ]);
        }
        return operand;
    }

    private static JsonObject Options(OperatorDescriptor descriptor)
    {
        var properties = new JsonObject();
        foreach (var option in descriptor.Options)
        {
            var schema = new JsonObject { ["description"] = option.Description };
            if (option.Type == ExpressionTypes.Boolean)
                schema["type"] = "boolean";
            else if (option.Type == ExpressionTypes.Text)
                schema["type"] = "string";
            else if (option.Type == ExpressionTypes.Number)
                schema["type"] = "number";
            if (option.Values.Count > 0)
            {
                // One value is an enum; a comma list of several is text whose parts are the values.
                schema["x-hpd-values"] = new JsonArray([.. option.Values.Select(value => (JsonNode?)value)]);
                if (option.CommaList)
                {
                    // Comma-separated text, or a list of the values.
                    schema.Remove("type");
                    schema["x-hpd-comma-list"] = true;
                    schema["anyOf"] = new JsonArray(
                        new JsonObject { ["type"] = "string" },
                        new JsonObject
                        {
                            ["type"] = "array",
                            ["items"] = new JsonObject { ["enum"] = new JsonArray([.. option.Values.Select(value => (JsonNode?)value)]) }
                        });
                }
                else
                    schema["enum"] = new JsonArray([.. option.Values.Select(value => (JsonNode?)value)]);
            }
            properties[option.Name] = schema;
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["description"] = "Options, always the last argument.",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };
    }

    private static JsonArray Types(ExpressionTypes types) => new(
    [
        .. Enum.GetValues<ExpressionTypes>()
            .Where(flag => flag is not (ExpressionTypes.None or ExpressionTypes.Any or ExpressionTypes.Value or ExpressionTypes.Ordered) &&
                           types.HasFlag(flag))
            .Select(flag => (JsonNode?)(flag == ExpressionTypes.DateTime ? "date-time" : flag.ToString().ToLowerInvariant()))
    ]);
}
