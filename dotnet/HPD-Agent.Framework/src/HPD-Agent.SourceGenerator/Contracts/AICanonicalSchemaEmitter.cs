using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace HPD.Agent.SourceGenerator.Contracts;

/// <summary>
/// Emits deterministic canonical JSON Schema from the compile-time AI-function contract.
/// </summary>
/// <remarks>
/// Recursive contracts are published once under the root <c>$defs</c> and referenced with
/// <c>{"$ref":"#/$defs/Name"}</c>. A reference never carries sibling keywords: a described or
/// nullable reference is wrapped in <c>anyOf</c>, which strict provider schemas accept.
/// </remarks>
internal static class AICanonicalSchemaEmitter
{
    /// <summary>Emits the canonical schema for one reusable root contract.</summary>
    public static string EmitRoot(AIContractNode contract)
    {
        var definitions = new Definitions();
        var builder = new StringBuilder();
        if (contract is RecursiveContractNode recursive)
        {
            // Keep the root a concrete schema; nested occurrences refer to the published definition.
            definitions.Register(recursive.DefinitionId, recursive.Body);
            AppendNode(builder, recursive.Body with { AllowsNull = recursive.AllowsNull, Description = recursive.Description }, definitions);
        }
        else
        {
            AppendNode(builder, contract, definitions);
        }

        AppendDefinitions(builder, definitions);
        return builder.ToString();
    }

    /// <summary>Emits the canonical schema for a model-facing method contract.</summary>
    public static string Emit(AIFunctionMethodContract contract)
    {
        var definitions = new Definitions();
        var builder = new StringBuilder();
        builder.Append("{\"type\":\"object\",\"properties\":{");
        for (var index = 0; index < contract.Parameters.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            AppendString(builder, contract.Parameters[index].JsonName);
            builder.Append(':');
            AppendNode(
                builder,
                contract.Parameters[index].Contract,
                definitions,
                contract.Parameters[index].Symbol.HasExplicitDefaultValue,
                contract.Parameters[index].Symbol.HasExplicitDefaultValue
                    ? contract.Parameters[index].Symbol.ExplicitDefaultValue
                    : null);
        }

        builder.Append('}');
        var wroteRequired = false;
        foreach (var parameter in contract.Parameters)
        {
            if (!parameter.IsRequired)
            {
                continue;
            }

            if (!wroteRequired)
            {
                builder.Append(",\"required\":[");
                wroteRequired = true;
            }
            else
            {
                builder.Append(',');
            }

            AppendString(builder, parameter.JsonName);
        }

        if (wroteRequired)
        {
            builder.Append(']');
        }

        builder.Append(",\"additionalProperties\":false}");
        AppendDefinitions(builder, definitions);
        return builder.ToString();
    }

    private sealed class Definitions
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _usedKeys = new(StringComparer.Ordinal);
        public List<(string Key, AIContractNode Body)> Ordered { get; } = new();

        public string Register(string definitionId, AIContractNode body)
        {
            if (_keys.TryGetValue(definitionId, out var existing))
                return existing;
            var baseKey = SanitizeKey(body.Type is Microsoft.CodeAnalysis.INamedTypeSymbol { IsGenericType: true } generic &&
                generic.ConstructedFrom.SpecialType is Microsoft.CodeAnalysis.SpecialType.System_Nullable_T
                    ? generic.TypeArguments[0].Name
                    : body.Type.Name);
            var key = baseKey;
            for (var suffix = 2; !_usedKeys.Add(key); suffix++)
                key = baseKey + "_" + suffix;
            _keys.Add(definitionId, key);
            Ordered.Add((key, body));
            return key;
        }

        public string KeyOf(string definitionId) =>
            _keys.TryGetValue(definitionId, out var key)
                ? key
                : throw new InvalidOperationException($"Recursive contract '{definitionId}' is referenced outside its definition.");

        private static string SanitizeKey(string name) =>
            new(name.Select(static character => char.IsLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
    }

    private static void AppendDefinitions(StringBuilder builder, Definitions definitions)
    {
        if (definitions.Ordered.Count == 0)
            return;

        builder.Length--; // Reopen the root object.
        builder.Append(",\"$defs\":{");
        // Definitions may register further definitions while they are written.
        var bodies = new StringBuilder();
        for (var index = 0; index < definitions.Ordered.Count; index++)
        {
            if (index > 0)
                bodies.Append(',');
            var (key, body) = definitions.Ordered[index];
            AppendString(bodies, key);
            bodies.Append(':');
            AppendNode(bodies, body, definitions);
        }

        builder.Append(bodies).Append("}}");
    }

    private static void AppendNode(
        StringBuilder builder,
        AIContractNode node,
        Definitions definitions,
        bool hasDefault = false,
        object? defaultValue = null)
    {
        builder.Append('{');
        switch (node)
        {
            case ScalarContractNode scalar:
                AppendScalar(builder, scalar);
                break;
            case ArrayContractNode array:
                AppendType(builder, "array", array.AllowsNull);
                builder.Append(",\"items\":");
                AppendNode(builder, array.Item, definitions);
                break;
            case DictionaryContractNode dictionary:
                AppendType(builder, "object", dictionary.AllowsNull);
                builder.Append(",\"additionalProperties\":");
                AppendNode(builder, dictionary.Value, definitions);
                break;
            case ObjectContractNode objectContract:
                AppendObject(builder, objectContract, definitions, discriminatorName: null, discriminatorValue: null);
                break;
            case UnionContractNode union:
                AppendUnion(builder, union, definitions);
                break;
            case KeyedUnionContractNode keyedUnion:
                AppendKeyedUnion(builder, keyedUnion, definitions);
                break;
            case RecursiveContractNode recursive:
                AppendReference(builder, definitions.Register(recursive.DefinitionId, recursive.Body), recursive);
                break;
            case ContractReferenceNode reference:
                AppendReference(builder, definitions.KeyOf(reference.DefinitionId), reference);
                break;
            case JsonValueContractNode:
                // An opaque JSON value is unconstrained; only its description is published.
                break;
            default:
                throw new InvalidOperationException($"Canonical schema emission is not implemented for contract node '{node.GetType().Name}'.");
        }

        if (!string.IsNullOrWhiteSpace(node.Description))
        {
            if (builder[builder.Length - 1] != '{')
                builder.Append(',');
            builder.Append("\"description\":");
            AppendString(builder, node.Description!);
        }
        // An omitted optional parameter may bind to a CLR null default even when explicit JSON null
        // is outside its wire contract. Do not publish an invalid schema default in that case.
        if (hasDefault && (defaultValue is not null || node.AllowsNull))
        {
            if (builder[builder.Length - 1] != '{')
                builder.Append(',');
            builder.Append("\"default\":");
            AppendDefault(builder, node, defaultValue);
        }

        builder.Append('}');
    }

    private static void AppendReference(StringBuilder builder, string key, AIContractNode site)
    {
        if (site.AllowsNull)
        {
            builder.Append("\"anyOf\":[{\"$ref\":");
            AppendString(builder, "#/$defs/" + key);
            builder.Append("},{\"type\":\"null\"}]");
        }
        else if (!string.IsNullOrWhiteSpace(site.Description))
        {
            builder.Append("\"anyOf\":[{\"$ref\":");
            AppendString(builder, "#/$defs/" + key);
            builder.Append("}]");
        }
        else
        {
            builder.Append("\"$ref\":");
            AppendString(builder, "#/$defs/" + key);
        }
    }

    private static void AppendKeyedUnion(StringBuilder builder, KeyedUnionContractNode union, Definitions definitions)
    {
        if (union.AllowsNull)
        {
            builder.Append("\"anyOf\":[{");
        }

        builder.Append("\"oneOf\":[");
        for (var index = 0; index < union.Cases.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }
            builder.Append('{');
            AppendObject(builder, union.Cases[index].Contract, definitions, discriminatorName: null, discriminatorValue: null, firstRequired: union.Cases[index].Key);
            builder.Append('}');
        }

        if (union.OpenKey is { } openKey)
        {
            builder.Append(",{");
            AppendOpenKeyBranch(builder, union, openKey);
            builder.Append('}');
        }
        builder.Append(']');

        if (union.AllowsNull)
        {
            builder.Append("},{\"type\":\"null\"}]");
        }
    }

    /// <summary>
    /// The open-key case: an object with exactly one key that is not a key of another case, whose value is a
    /// literal that is not an object or an object with exactly one operator key.
    /// </summary>
    private static void AppendOpenKeyBranch(StringBuilder builder, KeyedUnionContractNode union, AIOpenKeyCase openKey)
    {
        builder.Append("\"type\":\"object\",\"minProperties\":1,\"maxProperties\":1,\"propertyNames\":{\"not\":{\"enum\":[");
        AppendStrings(builder, union.Cases.Select(static unionCase => unionCase.Key));
        builder.Append("]}},\"additionalProperties\":{\"anyOf\":[");
        builder.Append("{\"type\":\"string\"},{\"type\":\"number\"},{\"type\":\"boolean\"},{\"type\":\"null\"},{\"type\":\"array\",\"items\":{}},");
        builder.Append("{\"type\":\"object\",\"minProperties\":1,\"maxProperties\":1,\"propertyNames\":{\"enum\":[");
        AppendStrings(builder, ((ScalarContractNode)openKey.Operator.Contract).AllowedValues);
        builder.Append("]},\"additionalProperties\":{}}]}");
        if (!string.IsNullOrWhiteSpace(openKey.Key.Description))
        {
            builder.Append(",\"description\":");
            AppendString(builder, openKey.Key.Description!);
        }
    }

    private static void AppendStrings(StringBuilder builder, IEnumerable<string> values)
    {
        var first = true;
        foreach (var value in values)
        {
            if (!first)
                builder.Append(',');
            first = false;
            AppendString(builder, value);
        }
    }

    private static void AppendObject(
        StringBuilder builder,
        ObjectContractNode contract,
        Definitions definitions,
        string? discriminatorName,
        string? discriminatorValue,
        string? firstRequired = null)
    {
        AppendType(builder, "object", contract.AllowsNull);
        builder.Append(",\"properties\":{");
        var wroteProperty = false;
        if (discriminatorName is not null)
        {
            AppendString(builder, discriminatorName);
            builder.Append(":{\"type\":\"string\",\"const\":");
            AppendString(builder, discriminatorValue!);
            builder.Append('}');
            wroteProperty = true;
        }

        foreach (var property in contract.Properties)
        {
            if (wroteProperty)
            {
                builder.Append(',');
            }
            AppendString(builder, property.JsonName);
            builder.Append(':');
            var binding = contract.Construction.Members.FirstOrDefault(member =>
                Microsoft.CodeAnalysis.SymbolEqualityComparer.Default.Equals(member.Property, property.Symbol));
            var hasDefault = binding?.ConstructorParameter?.HasExplicitDefaultValue == true;
            AppendNode(
                builder,
                property.Contract,
                definitions,
                hasDefault,
                hasDefault ? binding!.ConstructorParameter!.ExplicitDefaultValue : null);
            wroteProperty = true;
        }
        builder.Append('}');

        var wroteRequired = false;
        var leadingRequired = discriminatorName ?? firstRequired;
        if (leadingRequired is not null)
        {
            builder.Append(",\"required\":[");
            AppendString(builder, leadingRequired);
            wroteRequired = true;
        }
        foreach (var property in contract.Properties)
        {
            if (!property.IsRequired || string.Equals(property.JsonName, firstRequired, StringComparison.Ordinal))
            {
                continue;
            }
            if (!wroteRequired)
            {
                builder.Append(",\"required\":[");
                wroteRequired = true;
            }
            else
            {
                builder.Append(',');
            }
            AppendString(builder, property.JsonName);
        }
        if (wroteRequired)
        {
            builder.Append(']');
        }
        builder.Append(",\"additionalProperties\":false");
    }

    private static void AppendUnion(StringBuilder builder, UnionContractNode union, Definitions definitions)
    {
        if (union.AllowsNull)
        {
            builder.Append("\"anyOf\":[{");
        }

        builder.Append("\"oneOf\":[");
        for (var index = 0; index < union.Cases.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }
            builder.Append('{');
            var unionCase = union.Cases[index];
            var caseContract = unionCase.Contract;
            AppendObject(
                builder,
                caseContract,
                definitions,
                union.DiscriminatorPropertyName,
                unionCase.Discriminator);
            builder.Append('}');
        }
        builder.Append(']');

        if (union.AllowsNull)
        {
            builder.Append("},{\"type\":\"null\"}]");
        }
    }

    private static void AppendScalar(StringBuilder builder, ScalarContractNode scalar)
    {
        var jsonType = scalar.Kind switch
        {
            AIScalarKind.String or AIScalarKind.Enum => "string",
            AIScalarKind.Boolean => "boolean",
            AIScalarKind.Integer => "integer",
            AIScalarKind.Number => "number",
            _ => throw new InvalidOperationException($"Unknown scalar kind '{scalar.Kind}'.")
        };
        AppendType(builder, jsonType, scalar.AllowsNull);

        if (scalar.Kind is AIScalarKind.Enum)
        {
            builder.Append(",\"enum\":[");
            for (var index = 0; index < scalar.AllowedValues.Length; index++)
            {
                if (index > 0)
                {
                    builder.Append(',');
                }

                AppendString(builder, scalar.AllowedValues[index]);
            }
            builder.Append(']');
        }

        if (scalar.Format is not null)
        {
            builder.Append(",\"format\":");
            AppendString(builder, scalar.Format);
        }
    }

    private static void AppendType(StringBuilder builder, string type, bool allowsNull)
    {
        builder.Append("\"type\":");
        if (allowsNull)
        {
            builder.Append('[');
            AppendString(builder, type);
            builder.Append(",\"null\"]");
        }
        else
        {
            AppendString(builder, type);
        }
    }

    private static void AppendString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (character < 0x20)
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4"));
                    }
                    else
                    {
                        builder.Append(character);
                    }
                    break;
            }
        }
        builder.Append('"');
    }

    private static void AppendConstant(StringBuilder builder, object? value)
    {
        if (value is null) { builder.Append("null"); return; }
        switch (value)
        {
            case string text: AppendString(builder, text); break;
            case char character: AppendString(builder, character.ToString()); break;
            case bool boolean: builder.Append(boolean ? "true" : "false"); break;
            case float number: builder.Append(number.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
            case double number: builder.Append(number.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
            case decimal number: builder.Append(number.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
            default: builder.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)); break;
        }
    }

    private static void AppendDefault(StringBuilder builder, AIContractNode node, object? value)
    {
        if (value is not null &&
            node is ScalarContractNode { Kind: AIScalarKind.Enum } scalar &&
            scalar.Type is Microsoft.CodeAnalysis.INamedTypeSymbol enumType)
        {
            var member = enumType.GetMembers()
                .OfType<Microsoft.CodeAnalysis.IFieldSymbol>()
                .FirstOrDefault(field =>
                    field.HasConstantValue &&
                    Equals(
                        Convert.ToInt64(field.ConstantValue, System.Globalization.CultureInfo.InvariantCulture),
                        Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)));
            if (member is null)
                throw new InvalidOperationException($"Enum default '{value}' is not declared by '{enumType.Name}'.");
            AppendString(builder, member.Name);
            return;
        }

        AppendConstant(builder, value);
    }
}
