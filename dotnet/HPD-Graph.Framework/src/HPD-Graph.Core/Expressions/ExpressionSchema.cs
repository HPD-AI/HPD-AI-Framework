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
        var arguments = new JsonObject { ["type"] = "array" };
        var prefix = new JsonArray();
        var positional = descriptor.MaxArity ?? Math.Max(descriptor.MinArity, descriptor.Operands.Count);
        for (var position = 0; position < positional; position++)
            prefix.Add((JsonNode?)Operand(descriptor, position));
        if (prefix.Count > 0)
            arguments["prefixItems"] = prefix;
        arguments["minItems"] = descriptor.MinArity;
        if (descriptor.MaxArity is { } max)
        {
            arguments["maxItems"] = max + (descriptor.HasOptions ? 1 : 0);
            arguments["items"] = descriptor.HasOptions ? Options(descriptor) : (JsonNode)false;
        }
        else
        {
            arguments["items"] = descriptor.HasOptions
                ? new JsonObject { ["anyOf"] = new JsonArray(Operand(descriptor, positional), Options(descriptor)) }
                : Operand(descriptor, positional);
        }

        // One argument may be written without the list.
        JsonNode value = descriptor.MinArity <= 1 && descriptor.MaxArity is null or >= 1
            ? new JsonObject { ["anyOf"] = new JsonArray(arguments, Reference(ExpressionDefinition)) }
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
            ["x-hpd-approximate"] = descriptor.Approximate
        };
    }

    private static JsonObject Operand(OperatorDescriptor descriptor, int position)
    {
        var operand = Reference(ExpressionDefinition);
        operand["x-hpd-type"] = Types(descriptor.OperandType(position));
        if (descriptor.IsPerItem(position))
            operand["x-hpd-per-item"] = true;
        if (descriptor.IsField(position))
            operand["x-hpd-field"] = true;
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
                schema["x-hpd-values"] = new JsonArray([.. option.Values.Select(value => (JsonNode?)value)]);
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
