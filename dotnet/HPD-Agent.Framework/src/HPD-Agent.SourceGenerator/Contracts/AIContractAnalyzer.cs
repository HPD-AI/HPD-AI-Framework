using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace HPD.Agent.SourceGenerator.Contracts;

/// <summary>
/// Builds the compile-time semantic contract for model-facing AI-function types.
/// </summary>
/// <remarks>
/// Input analysis describes what the generated binder accepts. Output analysis describes what
/// HPD's tool-result serializer writes for a value of the type: System.Text.Json web defaults
/// (camel-case names, null properties omitted, string enums, public fields included).
/// </remarks>
internal static class AIContractAnalyzer
{
    private const string AIJsonValueAttribute = "HPD.Agent.AIJsonValueAttribute";
    private const string AIKeyedUnionAttribute = "HPD.Agent.AIKeyedUnionAttribute";
    private const string AIUnionKeyAttribute = "HPD.Agent.AIUnionKeyAttribute";
    private const string AIOpenKeyAttribute = "HPD.Agent.AIOpenKeyAttribute";
    private const string AIOpenKeyOperatorAttribute = "HPD.Agent.AIOpenKeyOperatorAttribute";
    private const string AIOpenKeyValueAttribute = "HPD.Agent.AIOpenKeyValueAttribute";
    private const string AIRecursiveContractAttribute = "HPD.Agent.AIRecursiveContractAttribute";
    private const string JsonPolymorphicAttribute = "System.Text.Json.Serialization.JsonPolymorphicAttribute";
    private const string JsonDerivedTypeAttribute = "System.Text.Json.Serialization.JsonDerivedTypeAttribute";
    private const string JsonIgnoreAttribute = "System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string JsonPropertyNameAttribute = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string JsonConverterAttribute = "System.Text.Json.Serialization.JsonConverterAttribute";
    private const string JsonIncludeAttribute = "System.Text.Json.Serialization.JsonIncludeAttribute";
    private const string JsonExtensionDataAttribute = "System.Text.Json.Serialization.JsonExtensionDataAttribute";
    private const string JsonStringEnumMemberNameAttribute = "System.Text.Json.Serialization.JsonStringEnumMemberNameAttribute";
    private const string OffloadAttribute = "HPD.Agent.OffloadAttribute";
    private const int DefaultMaxDepth = 16;
    private const int MaximumMaxDepth = 64;

    /// <summary>
    /// Analyzes a supported model-facing input contract recursively.
    /// </summary>
    /// <param name="declaredType">The type as declared on the function or containing contract.</param>
    /// <param name="path">The stable model-facing path used in diagnostics.</param>
    /// <param name="description">The optional model-facing description.</param>
    /// <param name="location">The source location to associate with diagnostics.</param>
    /// <param name="member">The declaring parameter or property, whose attributes may opt into a JSON value.</param>
    /// <returns>The analyzed node, or a diagnostic when the type is not supported.</returns>
    public static AIContractAnalysisResult Analyze(
        ITypeSymbol declaredType,
        string path,
        string? description,
        Location? location = null,
        ISymbol? member = null) =>
        new Session(output: false).AnalyzeCore(declaredType, path, description, location ?? Location.None, member);

    /// <summary>
    /// Analyzes the JSON shape HPD's default tool-result serializer writes for a result type.
    /// </summary>
    /// <param name="resultType">The result type after Task/ValueTask unwrapping.</param>
    /// <param name="path">The path used in diagnostics.</param>
    /// <param name="location">The source location to associate with diagnostics.</param>
    /// <returns>The analyzed node, or a diagnostic explaining why the shape cannot be declared.</returns>
    public static AIContractAnalysisResult AnalyzeOutput(
        ITypeSymbol resultType,
        string path,
        Location? location = null) =>
        new Session(output: true).AnalyzeCore(resultType, path, null, location ?? Location.None, member: null);

    private sealed class Frame(bool wrappable, int maxDepth)
    {
        public bool Wrappable { get; } = wrappable;
        public int MaxDepth { get; } = maxDepth;
        public bool Referenced { get; set; }
    }

    private sealed class Session(bool output)
    {
        private readonly Dictionary<ITypeSymbol, Frame> _frames = new(SymbolEqualityComparer.Default);

        public AIContractAnalysisResult AnalyzeCore(
            ITypeSymbol declaredType,
            string path,
            string? description,
            Location location,
            ISymbol? member)
        {
            var (type, allowsNull) = UnwrapNullable(declaredType);
            if (output && !type.IsValueType && type.NullableAnnotation is NullableAnnotation.None)
                allowsNull = true;

            var jsonValueMember = member is not null &&
                (HasAttribute(member, AIJsonValueAttribute) || HasAttribute(member, AIOpenKeyValueAttribute));
            var isJsonDom = IsJsonDomType(type);
            if (jsonValueMember)
            {
                return Display(type) == "System.Text.Json.JsonElement"
                    ? AIContractAnalysisResult.Success(new JsonValueContractNode(declaredType, allowsNull, description))
                    : Failure(AIContractDiagnosticDescriptors.InvalidJsonValue, location, path, Display(type));
            }

            if (type.SpecialType is SpecialType.System_Object || type.TypeKind is TypeKind.Dynamic || isJsonDom)
            {
                return output
                    ? AIContractAnalysisResult.Success(new JsonValueContractNode(declaredType, true, description))
                    : Failure(AIContractDiagnosticDescriptors.OpenModelType, location, path, Display(type));
            }

            if (output && member is not null && HasAttribute(member, JsonConverterAttribute))
                return AIContractAnalysisResult.Success(new JsonValueContractNode(declaredType, true, description));

            if (type.TypeKind is TypeKind.Enum && HasAttribute(type, "System.FlagsAttribute"))
            {
                if (!output)
                    return Failure(AIContractDiagnosticDescriptors.FlagsEnum, location, path, Display(type));
                return AIContractAnalysisResult.Success(
                    new ScalarContractNode(declaredType, allowsNull, description, AIScalarKind.String));
            }

            if (output && type.TypeKind is not TypeKind.Enum && HasAttribute(type, JsonConverterAttribute))
                return AIContractAnalysisResult.Success(new JsonValueContractNode(declaredType, true, description));

            if (TryAnalyzeScalar(declaredType, type, allowsNull, description, output, out var scalar))
                return AIContractAnalysisResult.Success(scalar);

            if (type is IArrayTypeSymbol array)
            {
                if (output && array.ElementType.SpecialType is SpecialType.System_Byte)
                {
                    return AIContractAnalysisResult.Success(
                        new ScalarContractNode(declaredType, allowsNull, description, AIScalarKind.String));
                }

                var item = AnalyzeCore(array.ElementType, path + "[]", null, location, null);
                return item.Contract is null
                    ? item
                    : AIContractAnalysisResult.Success(
                        new ArrayContractNode(declaredType, allowsNull, description, item.Contract));
            }

            if (output && type is INamedTypeSymbol outputCollection)
            {
                if (TryGetAnyDictionaryValue(outputCollection, out var outputValueType))
                {
                    var value = AnalyzeCore(outputValueType, path + "{}", null, location, null);
                    return value.Contract is null
                        ? value
                        : AIContractAnalysisResult.Success(
                            new DictionaryContractNode(declaredType, allowsNull, description, value.Contract));
                }

                if (TryGetAnyEnumerableItem(outputCollection, out var outputItemType))
                {
                    var item = AnalyzeCore(outputItemType, path + "[]", null, location, null);
                    return item.Contract is null
                        ? item
                        : AIContractAnalysisResult.Success(
                            new ArrayContractNode(declaredType, allowsNull, description, item.Contract));
                }
            }

            if (!output)
            {
                if (type is INamedTypeSymbol named && TryGetDictionaryValue(named, out var valueType))
                {
                    var value = AnalyzeCore(valueType, path + "{}", null, location, null);
                    return value.Contract is null
                        ? value
                        : AIContractAnalysisResult.Success(
                            new DictionaryContractNode(declaredType, allowsNull, description, value.Contract));
                }

                if (type is INamedTypeSymbol possibleDictionary && TryGetNonStringDictionaryKey(possibleDictionary, out var keyType))
                    return Failure(AIContractDiagnosticDescriptors.NonStringDictionaryKey, location, path, Display(keyType));

                if (type is INamedTypeSymbol collection && TryGetCollectionItem(collection, out var itemType))
                {
                    var item = AnalyzeCore(itemType, path + "[]", null, location, null);
                    return item.Contract is null
                        ? item
                        : AIContractAnalysisResult.Success(
                            new ArrayContractNode(declaredType, allowsNull, description, item.Contract));
                }

                if (type is INamedTypeSymbol customCollection && ImplementsKnownCollection(customCollection))
                    return Failure(AIContractDiagnosticDescriptors.UnsupportedModelType, location, path, Display(type));
            }

            if (type is not INamedTypeSymbol objectType)
                return Failure(AIContractDiagnosticDescriptors.UnsupportedModelType, location, path, Display(type));

            return AnalyzeComposite(objectType, declaredType, allowsNull, path, description, location);
        }

        private AIContractAnalysisResult AnalyzeComposite(
            INamedTypeSymbol type,
            ITypeSymbol declaredType,
            bool allowsNull,
            string path,
            string? description,
            Location location)
        {
            if (_frames.TryGetValue(type, out var active))
            {
                if (!active.Wrappable)
                {
                    return Failure(
                        AIContractDiagnosticDescriptors.RecursiveContract,
                        location,
                        path,
                        Display(type),
                        "a union case cannot contain itself; refer to the union base type instead");
                }

                if (!output && GetAttribute(type, AIRecursiveContractAttribute) is null)
                {
                    return Failure(
                        AIContractDiagnosticDescriptors.RecursiveContract,
                        location,
                        path,
                        Display(type),
                        $"mark '{Display(type)}' with [AIRecursiveContract] to allow recursion with a nesting limit");
                }

                active.Referenced = true;
                return AIContractAnalysisResult.Success(
                    new ContractReferenceNode(declaredType, allowsNull, description, DefinitionId(type), active.MaxDepth));
            }

            var maxDepth = ReadMaxDepth(type);
            var frame = new Frame(wrappable: true, maxDepth);
            _frames.Add(type, frame);
            AIContractAnalysisResult result;
            try
            {
                result = TryAnalyzeKeyedUnion(type, declaredType, allowsNull, path, description, location)
                    ?? TryAnalyzeUnion(type, declaredType, allowsNull, path, description, location)
                    ?? AnalyzeObject(type, declaredType, allowsNull, path, description, location);
            }
            finally
            {
                _frames.Remove(type);
            }

            if (result.Contract is null || !frame.Referenced)
                return result;
            if (!output && maxDepth is < 1 or > MaximumMaxDepth)
                return Failure(AIContractDiagnosticDescriptors.InvalidRecursionLimit, location, Display(type), maxDepth);

            var body = result.Contract with { AllowsNull = false, Description = null };
            return AIContractAnalysisResult.Success(
                new RecursiveContractNode(declaredType, allowsNull, description, DefinitionId(type), maxDepth, body));
        }

        private AIContractAnalysisResult? TryAnalyzeKeyedUnion(
            INamedTypeSymbol type,
            ITypeSymbol declaredType,
            bool allowsNull,
            string path,
            string? description,
            Location location)
        {
            if (!HasAttribute(type, AIKeyedUnionAttribute))
                return null;

            AIContractAnalysisResult Invalid(string reason) =>
                Failure(AIContractDiagnosticDescriptors.InvalidKeyedUnion, location, path, reason);

            if (HasAttribute(type, JsonPolymorphicAttribute))
                return Invalid("a key-discriminated union cannot also declare [JsonPolymorphic]; its cases are selected by key, not by a discriminator property");
            if (!type.IsAbstract)
                return Invalid($"'{Display(type)}' must be abstract so every value is one of its cases");

            var derivedAttributes = type.GetAttributes()
                .Where(static attribute => AttributeName(attribute) == JsonDerivedTypeAttribute)
                .ToArray();
            if (derivedAttributes.Length == 0)
                return Invalid("list each case with [JsonDerivedType(typeof(Case))]");

            var cases = ImmutableArray.CreateBuilder<AIKeyedUnionCase>(derivedAttributes.Length);
            AIOpenKeyCase? openKey = null;
            foreach (var attribute in derivedAttributes)
            {
                if (attribute.ConstructorArguments.Length == 0 ||
                    attribute.ConstructorArguments[0].Value is not INamedTypeSymbol concreteType)
                    return Invalid("every [JsonDerivedType] must name a case type");
                if (attribute.ConstructorArguments.Length > 1)
                    return Invalid($"case '{Display(concreteType)}' declares a type discriminator; key-discriminated cases are selected by their [AIUnionKey] member instead");
                if (!IsAssignableTo(concreteType, type) || concreteType.IsAbstract)
                    return Invalid($"case type '{Display(concreteType)}' must be a non-abstract subtype of '{Display(type)}'");

                var caseResult = AnalyzeCase(concreteType, path, location);
                if (caseResult.Contract is not ObjectContractNode objectContract)
                    return caseResult;

                if (objectContract.Properties.Any(static property => HasAttribute(property.Symbol, AIOpenKeyAttribute)))
                {
                    if (output)
                        return Invalid($"open-key case '{Display(concreteType)}' has no default result shape; it cannot appear in a tool result");
                    if (openKey is not null)
                        return Invalid($"more than one open-key case: '{Display(openKey.ConcreteType)}' and '{Display(concreteType)}'");
                    var open = AnalyzeOpenKeyCase(concreteType, objectContract, out var reason);
                    if (open is null)
                        return Invalid(reason!);
                    openKey = open;
                    continue;
                }

                var keys = objectContract.Properties
                    .Where(static property => HasAttribute(property.Symbol, AIUnionKeyAttribute))
                    .ToArray();
                if (keys.Length != 1)
                    return Invalid($"case '{Display(concreteType)}' must mark exactly one member with [AIUnionKey]");
                var key = keys[0];
                if (!key.IsRequired || key.Contract.AllowsNull)
                    return Invalid($"the key member '{key.JsonName}' of case '{Display(concreteType)}' must be required and non-nullable");
                if (cases.Any(existing => string.Equals(existing.Key, key.JsonName, StringComparison.Ordinal)))
                    return Invalid($"more than one case uses key '{key.JsonName}'");

                cases.Add(new AIKeyedUnionCase(key.JsonName, concreteType, objectContract));
            }

            if (cases.Count == 0)
                return Invalid("a union needs at least one case with an [AIUnionKey] member besides its open-key case");

            foreach (var unionCase in cases)
            {
                foreach (var other in cases)
                {
                    if (!ReferenceEquals(unionCase, other) &&
                        other.Contract.Properties.Any(property => string.Equals(property.JsonName, unionCase.Key, StringComparison.Ordinal)))
                    {
                        return Invalid($"key '{unionCase.Key}' of case '{Display(unionCase.ConcreteType)}' is also a member of case '{Display(other.ConcreteType)}'; a case key must belong to one case only");
                    }
                }
            }

            return AIContractAnalysisResult.Success(
                new KeyedUnionContractNode(declaredType, allowsNull, description, cases.ToImmutable(), openKey));
        }

        private static AIOpenKeyCase? AnalyzeOpenKeyCase(
            INamedTypeSymbol concreteType,
            ObjectContractNode contract,
            out string? reason)
        {
            reason = null;
            var name = Display(concreteType);
            string? failure = null;
            AIContractProperty? Single(string attribute, string label)
            {
                var found = contract.Properties.Where(property => HasAttribute(property.Symbol, attribute)).ToArray();
                if (found.Length == 1)
                    return found[0];
                failure = $"open-key case '{name}' must mark exactly one member with {label}";
                return null;
            }

            var key = Single(AIOpenKeyAttribute, "[AIOpenKey]");
            var op = key is null ? null : Single(AIOpenKeyOperatorAttribute, "[AIOpenKeyOperator]");
            var value = op is null ? null : Single(AIOpenKeyValueAttribute, "[AIOpenKeyValue]");
            if (key is null || op is null || value is null)
            {
                reason = failure;
                return null;
            }

            if (contract.Properties.Length != 3)
            {
                reason = $"open-key case '{name}' must declare only its key, operator and value members";
                return null;
            }

            if (key.Contract is not ScalarContractNode { Kind: AIScalarKind.String, AllowsNull: false } ||
                key.Symbol is not IPropertySymbol { Type.SpecialType: SpecialType.System_String } || !key.IsRequired)
            {
                reason = $"the [AIOpenKey] member '{key.Symbol.Name}' of '{name}' must be a required non-nullable string";
                return null;
            }

            if (op.Contract is not ScalarContractNode { Kind: AIScalarKind.Enum, AllowsNull: false } operatorEnum || !op.IsRequired)
            {
                reason = $"the [AIOpenKeyOperator] member '{op.Symbol.Name}' of '{name}' must be a required non-nullable enum";
                return null;
            }

            var literal = GetAttribute(op.Symbol, AIOpenKeyOperatorAttribute)?.ConstructorArguments.FirstOrDefault().Value as string;
            if (literal is null || !operatorEnum.AllowedValues.Contains(literal, StringComparer.Ordinal))
            {
                reason = $"the literal operator '{literal}' of '{name}' is not a member of enum '{Display(operatorEnum.Type)}'";
                return null;
            }

            if (value.Contract is not JsonValueContractNode { AllowsNull: false } || !value.IsRequired)
            {
                reason = $"the [AIOpenKeyValue] member '{value.Symbol.Name}' of '{name}' must be a required non-nullable System.Text.Json.JsonElement";
                return null;
            }

            return new AIOpenKeyCase(concreteType, contract, key, op, value, literal);
        }

        private AIContractAnalysisResult? TryAnalyzeUnion(
            INamedTypeSymbol type,
            ITypeSymbol declaredType,
            bool allowsNull,
            string path,
            string? description,
            Location location)
        {
            var polymorphic = GetAttribute(type, JsonPolymorphicAttribute);
            var derivedAttributes = type.GetAttributes()
                .Where(static attribute => AttributeName(attribute) == JsonDerivedTypeAttribute)
                .ToArray();
            if (polymorphic is null && (!output || derivedAttributes.Length == 0))
                return null;

            var discriminatorName = polymorphic?.NamedArguments
                .FirstOrDefault(static pair => pair.Key == "TypeDiscriminatorPropertyName")
                .Value.Value as string;
            if (output && discriminatorName is null)
                discriminatorName = "$type";
            if (string.IsNullOrWhiteSpace(discriminatorName))
                return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, "the discriminator property name must be a nonblank string");

            if (derivedAttributes.Length == 0)
                return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, "at least one JsonDerivedType case is required");
            if (output && !type.IsAbstract)
                return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, $"'{Display(type)}' is not abstract, so a value may be written without a discriminator");

            var seenDiscriminators = new HashSet<string>(StringComparer.Ordinal);
            var cases = ImmutableArray.CreateBuilder<AIUnionCase>(derivedAttributes.Length);
            foreach (var attribute in derivedAttributes)
            {
                if (attribute.ConstructorArguments.Length < 2 ||
                    attribute.ConstructorArguments[0].Value is not INamedTypeSymbol concreteType ||
                    attribute.ConstructorArguments[1].Value is not string discriminator ||
                    string.IsNullOrWhiteSpace(discriminator))
                {
                    return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, "every case must use a nonblank string discriminator");
                }

                if (!seenDiscriminators.Add(discriminator))
                    return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, $"duplicate discriminator '{discriminator}'");

                if (!IsAssignableTo(concreteType, type) || concreteType.IsAbstract)
                    return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, $"case type '{Display(concreteType)}' must be a non-abstract subtype of '{Display(type)}'");

                var caseResult = AnalyzeCase(concreteType, path + "." + discriminator, location);
                if (caseResult.Contract is not ObjectContractNode objectContract)
                    return caseResult;

                if (objectContract.Properties.Any(property => string.Equals(property.JsonName, discriminatorName, StringComparison.Ordinal)))
                    return Failure(AIContractDiagnosticDescriptors.InvalidUnion, location, path, $"case '{discriminator}' declares a property that collides with discriminator '{discriminatorName}'");

                cases.Add(new AIUnionCase(discriminator, concreteType, objectContract));
            }

            return AIContractAnalysisResult.Success(
                new UnionContractNode(declaredType, allowsNull, description, discriminatorName!, cases.ToImmutable()));
        }

        private AIContractAnalysisResult AnalyzeCase(INamedTypeSymbol concreteType, string path, Location location)
        {
            if (_frames.ContainsKey(concreteType))
            {
                return Failure(
                    AIContractDiagnosticDescriptors.RecursiveContract,
                    location,
                    path,
                    Display(concreteType),
                    "a union case cannot contain itself; refer to the union base type instead");
            }

            _frames.Add(concreteType, new Frame(wrappable: false, maxDepth: 0));
            try
            {
                return AnalyzeObject(concreteType, concreteType, allowsNull: false, path, description: null, location);
            }
            finally
            {
                _frames.Remove(concreteType);
            }
        }

        private AIContractAnalysisResult AnalyzeObject(
            INamedTypeSymbol type,
            ITypeSymbol declaredType,
            bool allowsNull,
            string path,
            string? description,
            Location location) =>
            output
                ? AnalyzeOutputObject(type, declaredType, allowsNull, path, description, location)
                : AnalyzeInputObject(type, declaredType, allowsNull, path, description, location);

        private AIContractAnalysisResult AnalyzeInputObject(
            INamedTypeSymbol type,
            ITypeSymbol declaredType,
            bool allowsNull,
            string path,
            string? description,
            Location location)
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || type.IsRefLikeType || type.IsAbstract)
                return Failure(AIContractDiagnosticDescriptors.UnsupportedModelType, location, path, Display(type));

            var properties = GetSerializableProperties(type).ToArray();
            var byClrName = properties.ToDictionary(static property => property.Name, StringComparer.OrdinalIgnoreCase);
            var constructors = type.InstanceConstructors
                .Where(IsAccessibleConstructor)
                .Where(constructor => constructor.Parameters.All(parameter => byClrName.ContainsKey(parameter.Name)))
                .ToArray();
            var attributedConstructors = constructors.Where(constructor => HasAttribute(constructor, "System.Text.Json.Serialization.JsonConstructorAttribute")).ToArray();
            if (attributedConstructors.Length > 1)
                return Failure(AIContractDiagnosticDescriptors.AmbiguousConstruction, location, path, Display(type));

            IMethodSymbol? constructor = attributedConstructors.SingleOrDefault();
            if (constructor is null)
            {
                var parameterized = constructors.Where(static candidate => candidate.Parameters.Length > 0).ToArray();
                var parameterless = constructors.Where(static candidate => candidate.Parameters.Length == 0).ToArray();
                if (parameterized.Length == 1)
                    constructor = parameterized[0];
                else if (parameterized.Length == 0 && parameterless.Length == 1)
                    constructor = parameterless[0];
                else
                    return Failure(AIContractDiagnosticDescriptors.AmbiguousConstruction, location, path, Display(type));
            }

            var constructorParameters = constructor.Parameters.ToDictionary(static parameter => parameter.Name, StringComparer.OrdinalIgnoreCase);
            var contractProperties = ImmutableArray.CreateBuilder<AIContractProperty>(properties.Length);
            var bindings = ImmutableArray.CreateBuilder<AIContractMemberBinding>(properties.Length);
            var jsonNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var property in properties)
            {
                var jsonName = GetInputJsonName(property);
                if (!jsonNames.Add(jsonName))
                    return Failure(AIContractDiagnosticDescriptors.DuplicateJsonName, property.Locations.FirstOrDefault() ?? location, path, jsonName);

                constructorParameters.TryGetValue(property.Name, out var constructorParameter);
                if (constructorParameter is null &&
                    (property.SetMethod is null || property.SetMethod.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)))
                {
                    return Failure(AIContractDiagnosticDescriptors.AmbiguousConstruction, property.Locations.FirstOrDefault() ?? location, path + "." + jsonName, Display(type));
                }

                var nested = AnalyzeCore(property.Type, path + "." + jsonName, GetDescription(property), property.Locations.FirstOrDefault() ?? location, property);
                if (nested.Contract is null)
                    return nested;

                var required = constructorParameter is not null
                    ? !constructorParameter.HasExplicitDefaultValue
                    : property.IsRequired ||
                        HasAttribute(property, "System.Text.Json.Serialization.JsonRequiredAttribute") ||
                        !AllowsNull(property.Type);

                // An optional init-only member can only be set conditionally through a record 'with' expression.
                if (constructorParameter is null && !required && property.SetMethod?.IsInitOnly == true && !type.IsRecord)
                {
                    return Failure(AIContractDiagnosticDescriptors.AmbiguousConstruction, property.Locations.FirstOrDefault() ?? location, path + "." + jsonName, Display(type));
                }

                contractProperties.Add(new AIContractProperty(property, jsonName, nested.Contract, required, GetDescription(property)));
                bindings.Add(new AIContractMemberBinding(property, constructorParameter));
            }

            var orderedProperties = contractProperties
                .OrderBy(property => ConstructorOrdinal(constructor, property.Symbol.Name))
                .ThenBy(static property => property.JsonName, StringComparer.Ordinal)
                .ToImmutableArray();
            return AIContractAnalysisResult.Success(
                new ObjectContractNode(
                    declaredType,
                    allowsNull,
                    description,
                    orderedProperties,
                    new AIContractConstructionPlan(constructor, bindings.ToImmutable())));
        }

        private AIContractAnalysisResult AnalyzeOutputObject(
            INamedTypeSymbol type,
            ITypeSymbol declaredType,
            bool allowsNull,
            string path,
            string? description,
            Location location)
        {
            if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface) || type.IsRefLikeType ||
                type.IsGenericType && type.ConstructedFrom.SpecialType is SpecialType.System_Nullable_T)
                return Failure(AIContractDiagnosticDescriptors.UnsupportedModelType, location, path, Display(type));

            var contractProperties = ImmutableArray.CreateBuilder<AIContractProperty>();
            var jsonNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in GetOutputMembers(type))
            {
                if (HasAttribute(member, JsonExtensionDataAttribute))
                    return Failure(AIContractDiagnosticDescriptors.UnsupportedModelType, location, path + "." + member.Name, "[JsonExtensionData] " + Display(type));

                var memberType = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;
                var jsonName = GetOutputJsonName(member);
                if (!jsonNames.Add(jsonName))
                    return Failure(AIContractDiagnosticDescriptors.DuplicateJsonName, member.Locations.FirstOrDefault() ?? location, path, jsonName);

                AIContractNode nestedContract;
                if (HasAttribute(member, OffloadAttribute))
                {
                    // Offloaded members publish as content references, not their declared shape.
                    nestedContract = new JsonValueContractNode(memberType, true, GetDescription(member));
                }
                else
                {
                    var nested = AnalyzeCore(memberType, path + "." + jsonName, GetDescription(member), member.Locations.FirstOrDefault() ?? location, member);
                    if (nested.Contract is null)
                        return nested;
                    nestedContract = nested.Contract;
                }

                var ignoreCondition = GetIgnoreCondition(member);
                var required = ignoreCondition switch
                {
                    IgnoreNever => true,
                    IgnoreWhenWritingDefault => false,
                    _ => !nestedContract.AllowsNull && nestedContract is not JsonValueContractNode
                };
                contractProperties.Add(new AIContractProperty(member, jsonName, nestedContract, required, GetDescription(member)));
            }

            return AIContractAnalysisResult.Success(
                new ObjectContractNode(
                    declaredType,
                    allowsNull,
                    description,
                    contractProperties.ToImmutable(),
                    new AIContractConstructionPlan(null, ImmutableArray<AIContractMemberBinding>.Empty)));
        }
    }

    private const string IgnoreNever = "Never";
    private const string IgnoreAlways = "Always";
    private const string IgnoreWhenWritingDefault = "WhenWritingDefault";
    private const string IgnoreWhenWriting = "WhenWriting";
    private const string IgnoreUnset = "";

    private static int ReadMaxDepth(INamedTypeSymbol type)
    {
        var attribute = GetAttribute(type, AIRecursiveContractAttribute);
        var value = attribute?.NamedArguments.FirstOrDefault(static pair => pair.Key == "MaxDepth").Value.Value;
        return value is int depth ? depth : DefaultMaxDepth;
    }

    private static string DefinitionId(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static bool IsJsonDomType(ITypeSymbol type) => Display(type) is
        "System.Text.Json.JsonElement" or
        "System.Text.Json.JsonDocument" or
        "System.Text.Json.Nodes.JsonNode" or
        "System.Text.Json.Nodes.JsonObject" or
        "System.Text.Json.Nodes.JsonArray" or
        "System.Text.Json.Nodes.JsonValue";

    private static bool TryAnalyzeScalar(
        ITypeSymbol declaredType,
        ITypeSymbol effectiveType,
        bool allowsNull,
        string? description,
        bool output,
        out ScalarContractNode contract)
    {
        if (effectiveType.TypeKind is TypeKind.Enum)
        {
            var fields = effectiveType.GetMembers()
                .OfType<IFieldSymbol>()
                .Where(static field => field.HasConstantValue && !field.IsImplicitlyDeclared)
                .ToImmutableArray();
            var values = fields.Select(field => output ? GetEnumMemberName(field) : field.Name).ToImmutableArray();
            var describedValues = fields.Select(field => (Name: output ? GetEnumMemberName(field) : field.Name, Description: GetDescription(field)))
                .Where(static field => !string.IsNullOrWhiteSpace(field.Description))
                .Select(static field => field.Name + ": " + field.Description);
            var valueDocumentation = string.Join(" ", describedValues);
            var effectiveDescription = valueDocumentation.Length == 0 ? description
                : string.IsNullOrWhiteSpace(description) ? valueDocumentation : description + " " + valueDocumentation;
            contract = new ScalarContractNode(declaredType, allowsNull, effectiveDescription, AIScalarKind.Enum, AllowedValues: values);
            return true;
        }

        var kind = effectiveType.SpecialType switch
        {
            SpecialType.System_String or SpecialType.System_Char => AIScalarKind.String,
            SpecialType.System_Boolean => AIScalarKind.Boolean,
            SpecialType.System_Byte or SpecialType.System_SByte or
            SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or
            SpecialType.System_Int64 or SpecialType.System_UInt64 => AIScalarKind.Integer,
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal => AIScalarKind.Number,
            _ => (AIScalarKind?)null
        };

        if (kind is null && output)
        {
            kind = Display(effectiveType) switch
            {
                "System.Int128" or "System.UInt128" => AIScalarKind.Integer,
                "System.Half" => AIScalarKind.Number,
                "System.Uri" or "System.Version" => AIScalarKind.String,
                _ => null
            };
        }

        var format = GetWellKnownStringFormat(effectiveType);
        if (kind is null && format is not null)
            kind = AIScalarKind.String;

        if (kind is null)
        {
            contract = null!;
            return false;
        }

        contract = new ScalarContractNode(declaredType, allowsNull, description, kind.Value, format);
        return true;
    }

    private static string GetEnumMemberName(IFieldSymbol field) =>
        GetAttribute(field, JsonStringEnumMemberNameAttribute)?.ConstructorArguments.FirstOrDefault().Value as string
            ?? field.Name;

    private static string? GetWellKnownStringFormat(ITypeSymbol type) => Display(type) switch
    {
        "System.Guid" => "uuid",
        "System.DateTime" or "System.DateTimeOffset" => "date-time",
        "System.DateOnly" => "date",
        "System.TimeOnly" => "time",
        "System.TimeSpan" => "duration",
        _ => null
    };

    private static bool TryGetCollectionItem(INamedTypeSymbol type, out ITypeSymbol itemType)
    {
        if (type.TypeArguments.Length == 1 && CollectionMetadataNames.Contains(MetadataName(type.OriginalDefinition)))
        {
            itemType = type.TypeArguments[0];
            return true;
        }

        itemType = null!;
        return false;
    }

    private static bool TryGetDictionaryValue(INamedTypeSymbol type, out ITypeSymbol valueType)
    {
        if (type.TypeArguments.Length == 2 && DictionaryMetadataNames.Contains(MetadataName(type.OriginalDefinition)) &&
            type.TypeArguments[0].SpecialType is SpecialType.System_String)
        {
            valueType = type.TypeArguments[1];
            return true;
        }

        valueType = null!;
        return false;
    }

    private static bool TryGetNonStringDictionaryKey(INamedTypeSymbol type, out ITypeSymbol keyType)
    {
        foreach (var candidate in type.AllInterfaces.Concat(new[] { type }))
        {
            if (candidate.TypeArguments.Length == 2 && DictionaryMetadataNames.Contains(MetadataName(candidate.OriginalDefinition)))
            {
                keyType = candidate.TypeArguments[0];
                return keyType.SpecialType is not SpecialType.System_String;
            }
        }

        keyType = null!;
        return false;
    }

    private static bool TryGetAnyDictionaryValue(INamedTypeSymbol type, out ITypeSymbol valueType)
    {
        foreach (var candidate in new[] { type }.Concat(type.AllInterfaces))
        {
            if (candidate.TypeArguments.Length == 2 && DictionaryMetadataNames.Contains(MetadataName(candidate.OriginalDefinition)))
            {
                valueType = candidate.TypeArguments[1];
                return true;
            }
        }

        valueType = null!;
        return false;
    }

    private static bool TryGetAnyEnumerableItem(INamedTypeSymbol type, out ITypeSymbol itemType)
    {
        foreach (var candidate in new[] { type }.Concat(type.AllInterfaces))
        {
            if (candidate.TypeArguments.Length == 1 &&
                MetadataName(candidate.OriginalDefinition) == "System.Collections.Generic.IEnumerable`1")
            {
                itemType = candidate.TypeArguments[0];
                return true;
            }
        }

        itemType = null!;
        return false;
    }

    private static bool ImplementsKnownCollection(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(candidate =>
            CollectionMetadataNames.Contains(MetadataName(candidate.OriginalDefinition)) ||
            DictionaryMetadataNames.Contains(MetadataName(candidate.OriginalDefinition)));

    private static IEnumerable<IPropertySymbol> GetSerializableProperties(INamedTypeSymbol type)
    {
        var hierarchy = new Stack<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType is not SpecialType.System_Object; current = current.BaseType)
            hierarchy.Push(current);

        while (hierarchy.Count > 0)
        {
            foreach (var property in hierarchy.Pop().GetMembers().OfType<IPropertySymbol>())
            {
                if (!property.IsStatic && !property.IsIndexer && property.GetMethod is not null &&
                    property.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal &&
                    !property.IsOverride &&
                    GetIgnoreCondition(property) != IgnoreAlways)
                {
                    yield return property;
                }
            }
        }
    }

    private static IEnumerable<ISymbol> GetOutputMembers(INamedTypeSymbol type)
    {
        var declaringTypes = new List<INamedTypeSymbol>();
        if (type.TypeKind is TypeKind.Interface)
        {
            declaringTypes.AddRange(type.AllInterfaces.Reverse());
            declaringTypes.Add(type);
        }
        else
        {
            for (var current = type; current is not null && current.SpecialType is not SpecialType.System_Object and not SpecialType.System_ValueType; current = current.BaseType)
                declaringTypes.Insert(0, current);
        }

        var members = new List<ISymbol>();
        foreach (var declaringType in declaringTypes)
        {
            foreach (var member in declaringType.GetMembers())
            {
                if (member.IsStatic || member.IsImplicitlyDeclared)
                    continue;
                var included = member switch
                {
                    IPropertySymbol property => !property.IsIndexer && property.GetMethod is not null &&
                        (property.GetMethod.DeclaredAccessibility is Accessibility.Public &&
                            property.DeclaredAccessibility is Accessibility.Public || HasAttribute(property, JsonIncludeAttribute)),
                    IFieldSymbol field => !field.IsConst &&
                        (field.DeclaredAccessibility is Accessibility.Public || HasAttribute(field, JsonIncludeAttribute)),
                    _ => false
                };
                var ignore = included ? GetIgnoreCondition(member) : IgnoreUnset;
                if (!included || ignore is IgnoreAlways or IgnoreWhenWriting)
                    continue;

                // A derived declaration of the same name replaces the inherited one, as System.Text.Json does.
                members.RemoveAll(existing => string.Equals(existing.Name, member.Name, StringComparison.Ordinal));
                members.Add(member);
            }
        }

        return members;
    }

    private static string GetIgnoreCondition(ISymbol member)
    {
        var attribute = GetAttribute(member, JsonIgnoreAttribute);
        if (attribute is null)
            return IgnoreUnset;

        var condition = attribute.NamedArguments.FirstOrDefault(static pair => pair.Key == "Condition").Value;
        if (condition.IsNull || condition.Value is null || condition.Type is not INamedTypeSymbol conditionType)
            return IgnoreAlways;
        return conditionType.GetMembers()
            .OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, condition.Value))
            ?.Name ?? IgnoreAlways;
    }

    private static string GetInputJsonName(IPropertySymbol property)
    {
        if (GetAttribute(property, JsonPropertyNameAttribute)?.ConstructorArguments.FirstOrDefault().Value is string explicitName)
            return explicitName;

        return property.Name.Length == 0 || char.IsLower(property.Name[0])
            ? property.Name
            : char.ToLowerInvariant(property.Name[0]) + property.Name.Substring(1);
    }

    private static string GetOutputJsonName(ISymbol member) =>
        GetAttribute(member, JsonPropertyNameAttribute)?.ConstructorArguments.FirstOrDefault().Value as string
            ?? ToCamelCase(member.Name);

    /// <summary>Applies System.Text.Json's camel-case naming policy.</summary>
    internal static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
            return name;

        var characters = name.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            if (index == 1 && !char.IsUpper(characters[index]))
                break;

            var hasNext = index + 1 < characters.Length;
            if (index > 0 && hasNext && !char.IsUpper(characters[index + 1]))
            {
                if (characters[index + 1] == ' ')
                    characters[index] = char.ToLowerInvariant(characters[index]);
                break;
            }

            characters[index] = char.ToLowerInvariant(characters[index]);
        }

        return new string(characters);
    }

    private static string? GetDescription(ISymbol symbol) =>
        GetAttribute(symbol, "System.ComponentModel.DescriptionAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;

    private static bool AllowsNull(ITypeSymbol type) =>
        type.NullableAnnotation is NullableAnnotation.Annotated ||
        type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType is SpecialType.System_Nullable_T;

    private static bool IsAccessibleConstructor(IMethodSymbol constructor) =>
        !constructor.IsStatic && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal;

    private static int ConstructorOrdinal(IMethodSymbol constructor, string propertyName)
    {
        for (var index = 0; index < constructor.Parameters.Length; index++)
        {
            if (string.Equals(constructor.Parameters[index].Name, propertyName, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return int.MaxValue;
    }

    private static bool IsAssignableTo(INamedTypeSymbol type, INamedTypeSymbol expectedBase)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, expectedBase))
                return true;
        }

        return type.AllInterfaces.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, expectedBase));
    }

    private static bool HasAttribute(ISymbol symbol, string metadataName) => GetAttribute(symbol, metadataName) is not null;

    private static AttributeData? GetAttribute(ISymbol symbol, string metadataName) =>
        symbol.GetAttributes().FirstOrDefault(attribute => AttributeName(attribute) == metadataName);

    private static string? AttributeName(AttributeData attribute) =>
        attribute.AttributeClass?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    private static (ITypeSymbol Type, bool AllowsNull) UnwrapNullable(ITypeSymbol type)
    {
        var allowsNull = type.NullableAnnotation is NullableAnnotation.Annotated;
        if (type is INamedTypeSymbol named &&
            named.OriginalDefinition.SpecialType is SpecialType.System_Nullable_T)
        {
            return (named.TypeArguments[0], true);
        }

        return (type, allowsNull);
    }

    private static AIContractAnalysisResult Failure(
        DiagnosticDescriptor descriptor,
        Location location,
        params object[] arguments) =>
        new(null, ImmutableArray.Create(Diagnostic.Create(descriptor, location, arguments)));

    private static string MetadataName(INamedTypeSymbol type) =>
        type.ContainingNamespace.IsGlobalNamespace
            ? type.MetadataName
            : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;

    private static string Display(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);

    private static readonly ImmutableHashSet<string> CollectionMetadataNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Collections.Generic.IEnumerable`1",
            "System.Collections.Generic.IReadOnlyCollection`1",
            "System.Collections.Generic.IReadOnlyList`1",
            "System.Collections.Generic.ICollection`1",
            "System.Collections.Generic.IList`1",
            "System.Collections.Generic.List`1");

    private static readonly ImmutableHashSet<string> DictionaryMetadataNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "System.Collections.Generic.IReadOnlyDictionary`2",
            "System.Collections.Generic.IDictionary`2",
            "System.Collections.Generic.Dictionary`2");
}

/// <summary>
/// Contains either an analyzed contract or diagnostics explaining why analysis failed.
/// </summary>
internal sealed record AIContractAnalysisResult(
    AIContractNode? Contract,
    ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>Creates a successful analysis result.</summary>
    public static AIContractAnalysisResult Success(AIContractNode contract) =>
        new(contract, ImmutableArray<Diagnostic>.Empty);
}
