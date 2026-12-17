using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

/// <summary>Generates immutable settings, patch codecs and schemas from the same symbol model.</summary>
internal static class HarnessConfigurationEmitter
{
    internal static INamedTypeSymbol? ConfigType(INamedTypeSymbol? owner)
    {
        var constructors = owner?.InstanceConstructors.Where(ctor => ctor.DeclaredAccessibility == Accessibility.Public).ToArray();
        if (constructors is not { Length: 1 }) return null;
        var constructor = constructors[0];
        var types = constructor.Parameters.Select(parameter => parameter.Type).OfType<INamedTypeSymbol>()
            .Where(type => type.OriginalDefinition.ToDisplayString() == "HPD.Agent.IConfig<T>")
            .Select(type => type.TypeArguments[0]).OfType<INamedTypeSymbol>().Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToArray();
        return types.SingleOrDefault(candidate => types.All(required => Assignable(candidate, required)));
    }
    private static bool Assignable(INamedTypeSymbol candidate, INamedTypeSymbol required)
    {
        for (var type = candidate; type is not null; type = type.BaseType)
            if (SymbolEqualityComparer.Default.Equals(type, required)) return true;
        return false;
    }
    internal static string Name(INamedTypeSymbol type) => "global::HPD.Agent.Generated.HarnessSettings_" +
        new string(type.ToDisplayString().Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
    private static string TypeName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.UseSpecialTypes));
    private static string Quote(string text) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text, true);
    private static string JsonName(IPropertySymbol property) => char.ToLowerInvariant(property.Name[0]) + property.Name.Substring(1);
    private static List<IPropertySymbol> Properties(INamedTypeSymbol type)
    {
        var result = new List<IPropertySymbol>(); var names = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                if (!property.IsStatic && !property.IsIndexer && (property.DeclaredAccessibility == Accessibility.Public || property.DeclaredAccessibility == Accessibility.Internal && Opaque(property)) && names.Add(property.Name)) result.Add(property);
        return result;
    }
    private static bool HasAttribute(IPropertySymbol property, string name) => property.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == name);
    private static bool ProcessLocal(IPropertySymbol property) => HasAttribute(property, "HPD.Agent.ProcessLocalAttribute");
    /// <summary>A member that is not on the wire: process-local (a live object or delegate) or [JsonIgnore]d (a provider payload bound out of band). It layers as a whole value and is never read, written or described.</summary>
    private static bool Opaque(IPropertySymbol property) => ProcessLocal(property) || HasAttribute(property, "System.Text.Json.Serialization.JsonIgnoreAttribute");
    /// <summary>The property that selects a provider: a layer that changes its key starts the family fresh.</summary>
    private static bool SelectsProvider(IPropertySymbol property) => HasAttribute(property, "HPD.Agent.SelectsProviderAttribute");
    /// <summary>A member that belongs to the selected provider and is dropped when the selection changes.</summary>
    private static bool ProviderBound(IPropertySymbol property) => HasAttribute(property, "HPD.Agent.ProviderBoundAttribute");
    private static bool Run(IPropertySymbol property) => property.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "HPD.Agent.RunOverridableAttribute");
    /// <summary>The <c>Combine</c> rule of a property: 0 Replace, 1 Append, 2 Narrow, 3 Subset.</summary>
    private static int CombineOf(IPropertySymbol property)
    {
        var attribute = property.GetAttributes().FirstOrDefault(value => value.AttributeClass?.ToDisplayString() == "HPD.Agent.RunOverridableAttribute");
        return attribute is { ConstructorArguments: { Length: 1 } arguments } && arguments[0].Value is int rule ? rule : 0;
    }
    private static readonly string[] CombineNames = { "Replace", "Append", "Narrow", "Subset" };

    /// <summary>Finds the records of an assembly that declare a run-overridable setting themselves.</summary>
    internal static List<INamedTypeSymbol> DiscoverRoots(IAssemblySymbol assembly)
    {
        var result = new List<INamedTypeSymbol>();
        void Walk(INamespaceOrTypeSymbol container)
        {
            foreach (var member in container.GetMembers().OrderBy(value => value.Name, StringComparer.Ordinal))
            {
                if (member is INamespaceSymbol child) Walk(child);
                else if (member is INamedTypeSymbol type)
                {
                    if (type.IsRecord && !type.IsValueType && !type.IsAbstract && type.GetMembers().OfType<IPropertySymbol>().Any(Run)) result.Add(type);
                    Walk(type);
                }
            }
        }
        Walk(assembly.GlobalNamespace);
        return result;
    }
    private static bool Array(ITypeSymbol type) => type is INamedTypeSymbol named && named.OriginalDefinition.ToDisplayString() == "System.Collections.Immutable.ImmutableArray<T>";
    private static bool Dictionary(ITypeSymbol type) => type is INamedTypeSymbol named && named.OriginalDefinition.ToDisplayString() == "System.Collections.Immutable.ImmutableDictionary<TKey, TValue>" && named.TypeArguments[0].SpecialType == SpecialType.System_String;
    private static bool Nullable(ITypeSymbol type) => type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
    private static bool IsNullable(ITypeSymbol type) => Nullable(type) || type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated;
    private static ITypeSymbol Underlying(ITypeSymbol type) => Nullable(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
    /// <summary>A record marked <c>[WholeValue]</c>: a run replaces it as a whole and it is read and written through System.Text.Json.</summary>
    private static bool Whole(ITypeSymbol type) => type.TypeKind == TypeKind.Class && type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "HPD.Agent.WholeValueAttribute");
    /// <summary>An enum that carries its own JSON converter, which writes camel-case names and refuses numbers.</summary>
    private static bool NamedEnum(ITypeSymbol type) => type.TypeKind == TypeKind.Enum && type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonConverterAttribute");
    private static bool Leaf(ITypeSymbol type) => Whole(type) || type.SpecialType is SpecialType.System_Object or SpecialType.System_String or SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal || type.TypeKind == TypeKind.Enum ||
        new[] { "System.TimeSpan", "System.DateTime", "System.DateTimeOffset", "System.Guid", "System.Text.Json.JsonElement" }.Contains(type.ToDisplayString());

    internal static string? Validate(INamedTypeSymbol root, IAssemblySymbol assembly)
    {
        var visiting = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        string? Check(ITypeSymbol input)
        {
            var type = Underlying(input);
            if (Whole(type))
                return type is INamedTypeSymbol { IsRecord: true, IsGenericType: false } ? null : $"'{type}' is marked [WholeValue] but is not a non-generic record";
            if (Leaf(type)) return null;
            if (Array(type)) return Check(((INamedTypeSymbol)type).TypeArguments[0]);
            if (Dictionary(type)) return Check(((INamedTypeSymbol)type).TypeArguments[1]);
            if (type is not INamedTypeSymbol record || !record.IsRecord || record.IsValueType || record.IsAbstract || record.IsGenericType)
                return $"'{type}' is not a supported deeply immutable record or scalar";
            if (!visiting.Add(record)) return $"'{type}' contains a recursive settings graph";
            for (var declaration = record; declaration is not null && declaration.SpecialType != SpecialType.System_Object; declaration = declaration.BaseType)
            {
                if (!SymbolEqualityComparer.Default.Equals(declaration.ContainingAssembly, assembly))
                {
                    if (!declaration.ContainingAssembly.GetAttributes().Any(attribute =>
                        attribute.AttributeClass?.ToDisplayString() == "HPD.Agent.GeneratedConfigContractAttribute" &&
                        attribute.ConstructorArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(attribute.ConstructorArguments[0].Value as ITypeSymbol, declaration)))
                        return $"'{declaration}' has no compiled immutable settings contract";
                    continue;
                }
                foreach (var field in declaration.GetMembers().OfType<IFieldSymbol>().Where(field => !field.IsStatic))
                    if (!field.IsReadOnly || !field.IsImplicitlyDeclared) return $"'{record}' contains unverified mutable or custom field '{field.Name}'";
            }
            foreach (var property in Properties(record))
            {
                if (property.SetMethod is null || !property.SetMethod.IsInitOnly || property.SetMethod.DeclaredAccessibility != property.DeclaredAccessibility)
                    return $"'{record}.{property.Name}' must be an init-only setting";
                // An opaque member (process-local or [JsonIgnore]d) is a live object or a provider payload the generator does not walk.
                var error = Opaque(property) ? null : Check(property.Type);
                if (error is not null) return error;
                if (Run(property))
                {
                    if (property.Name == "Resets") return $"'{record}.{property.Name}' collides with the generated Resets member of its overrides type";
                    var rule = CombineOf(property); var propertyType = Underlying(property.Type);
                    var valid = rule == 0 || (rule == 1 && (Array(propertyType) || propertyType.SpecialType == SpecialType.System_String)) || (rule is 2 or 3 && Array(propertyType)) || (rule == 2 && propertyType.TypeKind == TypeKind.Enum && !IsNullable(property.Type));
                    if (!valid)
                        return $"'{record}.{property.Name}' uses Combine.{CombineNames[Math.Min(Math.Max(rule, 0), 3)]}, which is valid only on {(rule == 1 ? "ImmutableArray<T> or string" : rule == 2 ? "ImmutableArray<T> or non-nullable enum" : "ImmutableArray<T>")} settings";
                }
            }
            visiting.Remove(record); return null;
        }
        var failure = Check(root);
        if (failure is not null) return failure;
        if (!root.InstanceConstructors.Any(ctor => ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.Length == 0) || Properties(root).Any(property => property.IsRequired))
            return $"'{root}' must supply parameterless library defaults without required members";
        return null;
    }

    internal static string Generate(IEnumerable<INamedTypeSymbol> roots, IAssemblySymbol assembly)
    {
        var all = new List<INamedTypeSymbol>();
        void Add(ITypeSymbol input)
        {
            var type = Underlying(input);
            if (Array(type)) { Add(((INamedTypeSymbol)type).TypeArguments[0]); return; }
            if (Dictionary(type)) { Add(((INamedTypeSymbol)type).TypeArguments[1]); return; }
            if (Leaf(type) || type is not INamedTypeSymbol named || all.Any(value => SymbolEqualityComparer.Default.Equals(value, named))) return;
            if (!SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, assembly)) return;
            all.Add(named); foreach (var property in Properties(named)) if (!Opaque(property)) Add(property.Type);
        }
        foreach (var root in roots) Add(root);
        var overrides = new RunOverrideShape(roots, assembly);
        var sb = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable\n");
        foreach (var type in all)
            sb.AppendLine($"[assembly: global::HPD.Agent.GeneratedConfigContract(typeof({TypeName(type)}))]");
        foreach (var type in all)
        {
            var fqn = TypeName(type); var codec = Name(type).Replace("global::HPD.Agent.Generated.", ""); var properties = Properties(type).Where(property => !Opaque(property)).ToList();
            sb.AppendLine("namespace HPD.Agent.Generated {");
            sb.AppendLine($"public static class {codec} {{");
            // The overrides type exposes only what a run may change, so a locked setting is a compile error.
            var patchable = overrides.Patchable(type);
            var validator = type.AllInterfaces.Any(value => value.ToDisplayString() == "HPD.Agent.IConfigValidator") ? ", validate: value => ((global::HPD.Agent.IConfigValidator)value).Validate()" : "";
            // A component with patchable settings carries the generated run-layer operations as delegates: no reflection, no boxing of the definition.
            var runDelegates = patchable.Count == 0 ? "" : $", readRun: static (json, path) => {PatchName(type)}.FromJson(json, path), layerRun: static (lower, higher, lowerLayer, higherLayer, path) => {PatchName(type)}.Layer(({PatchName(type)})lower, ({PatchName(type)})higher, lowerLayer, higherLayer, path), applyRun: static (layer, definition, path) => (({PatchName(type)})layer).Apply(definition, path)";
            sb.AppendLine($"public static readonly global::HPD.Agent.ConfigContract<{fqn}> Contract = new(() => new {fqn}(), json => Read(json, \"config\"), value => global::HPD.Agent.ConfigJson.Encode(writer => Write(writer, value)), {Schema(type)}{validator}{runDelegates});");
            sb.AppendLine($"public static {fqn} Read(global::System.Text.Json.JsonElement json, string path) {{");
            sb.AppendLine($"global::HPD.Agent.ConfigJson.Object(json, new string[] {{ {string.Join(", ", properties.Select(property => Quote(JsonName(property))))} }}, path);");
            sb.AppendLine($"return new {fqn} {{");
            foreach (var property in properties)
                sb.AppendLine($"@{property.Name} = global::HPD.Agent.ConfigJson.Read(() => {Read(property.Type, $"json.GetProperty({Quote(JsonName(property))})", $"path + {Quote("." + JsonName(property))}")}, path + {Quote("." + JsonName(property))}),");
            sb.AppendLine("}; }");
            sb.AppendLine($"public static void Write(global::System.Text.Json.Utf8JsonWriter writer, {fqn} value) {{");
            sb.AppendLine($"if (value.GetType() != typeof({fqn})) throw new global::System.InvalidOperationException(\"Unknown settings subtype.\"); writer.WriteStartObject();");
            foreach (var property in properties)
                sb.AppendLine($"writer.WritePropertyName({Quote(JsonName(property))}); {Write(property.Type, "value.@" + property.Name)}");
            sb.AppendLine("writer.WriteEndObject(); } }"); sb.AppendLine("}");
            if (patchable.Count == 0) continue;
            var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
            if (ns is not null) sb.AppendLine($"namespace {ns} {{");
            // System.Text.Json (including the source-generated contexts) reads and writes the type through the strict reader.
            // A source generator cannot see another generator's output, so a type that a JsonSerializerContext of this assembly lists
            // is declared once by hand as a partial stub carrying its own [JsonConverter]; this half then leaves the attribute off.
            if (!HasHandWrittenConverter(assembly, ns, OverridesName(type.Name)))
                sb.AppendLine($"[global::System.Text.Json.Serialization.JsonConverter(typeof(global::HPD.Agent.ConfigOverridesJsonConverter<{OverridesName(type.Name)}>))]");
            sb.AppendLine($"public sealed partial record {OverridesName(type.Name)} : global::HPD.Agent.IConfigOverrides, global::HPD.Agent.IConfigOverridesReader<{OverridesName(type.Name)}> {{");
            sb.AppendLine($"public global::System.Type ConfigurationType => typeof({fqn});");
            sb.AppendLine("public global::System.Collections.Immutable.ImmutableArray<string> Resets { get; init; } = global::System.Collections.Immutable.ImmutableArray<string>.Empty;");
            foreach (var property in patchable)
            {
                var propType = Underlying(property.Type);
                var patchType = IsNested(property) ? PatchName((INamedTypeSymbol)propType) + (IsNullable(property.Type) ? "?" : "") : TypeName(property.Type);
                {
                var access = property.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
                sb.AppendLine($"{access} global::HPD.Agent.OverrideValue<{patchType}> @{property.Name} {{ get; init; }}");
            }
            }
            sb.AppendLine("public global::System.Text.Json.JsonElement ToJson() => global::HPD.Agent.ConfigJson.Encode(writer => { writer.WriteStartObject();");
            foreach (var property in patchable.Where(property => !Opaque(property)))
            {
                var propType = Underlying(property.Type); var value = "this.@" + property.Name + ".Value";
                var write = IsNested(property)
                    ? (IsNullable(property.Type) ? $"if ({value} is null) writer.WriteNullValue(); else " : "") + $"{value}.ToJson().WriteTo(writer);"
                    : NamedEnum(propType) ? (IsNullable(property.Type) ? $"if ({value} is null) writer.WriteNullValue(); else " : "") + $"writer.WriteStringValue(global::HPD.Agent.ConfigOverrideSupport.EnumName({value}{(Nullable(property.Type) ? ".Value" : "")}));"
                    : Write(property.Type, value);
                sb.AppendLine($"if (this.@{property.Name}.IsSpecified) {{ writer.WritePropertyName({Quote(JsonName(property))}); {write} }}");
            }
            sb.AppendLine("if (!this.Resets.IsDefaultOrEmpty) { writer.WritePropertyName(\"resets\"); writer.WriteStartArray(); foreach (var reset in this.Resets) writer.WriteStringValue(reset); writer.WriteEndArray(); }");
            sb.AppendLine("writer.WriteEndObject(); });");
            EmitLayering(sb, type, patchable, overrides);
            EmitFromJson(sb, type, patchable);
            EmitJsonSchema(sb, patchable);
            sb.AppendLine("}");
            if (ns is not null) sb.AppendLine("}");
        }
        return sb.ToString();
    }

    /// <summary>Emits the strict JSON reader of one overrides type.</summary>
    private static void EmitFromJson(StringBuilder sb, INamedTypeSymbol type, List<IPropertySymbol> patchable)
    {
        var self = OverridesName(type.Name);
        const string support = "global::HPD.Agent.ConfigOverrideSupport";
        string Error(string code, string path, string message) => $"throw {support}.Error({Quote(code)}, {path}, {message});";
        sb.AppendLine("/// <summary>Reads one layer from JSON, refusing unknown, non-overridable, duplicate and mistyped members with their full path.</summary>");
        sb.AppendLine($"public static {self} FromJson(global::System.Text.Json.JsonElement json, string path = \"overrides\") {{");
        sb.AppendLine($"if (json.ValueKind != global::System.Text.Json.JsonValueKind.Object) {Error("override_invalid_type", "path", "path + \": expected an object.\"")}");
        sb.AppendLine("var seen = new global::System.Collections.Generic.HashSet<string>(global::System.StringComparer.Ordinal); var resets = global::System.Collections.Immutable.ImmutableArray<string>.Empty;");
        foreach (var property in patchable)
        {
            var patchType = IsNested(property) ? PatchName((INamedTypeSymbol)Underlying(property.Type)) + (IsNullable(property.Type) ? "?" : "") : TypeName(property.Type);
            sb.AppendLine($"global::HPD.Agent.OverrideValue<{patchType}> v_{property.Name} = default;");
        }
        sb.AppendLine("foreach (var property in json.EnumerateObject()) {");
        sb.AppendLine($"var member = path + \".\" + property.Name; if (!seen.Add(property.Name)) {Error("override_duplicate_member", "member", "member + \" is given more than once.\"")}");
        sb.AppendLine("switch (property.Name) {");
        sb.AppendLine("case \"resets\": {");
        sb.AppendLine($"if (property.Value.ValueKind != global::System.Text.Json.JsonValueKind.Array) {Error("override_invalid_type", "member", "member + \" must be an array of RFC 6901 pointers.\"")}");
        sb.AppendLine("var list = new global::System.Collections.Generic.List<string>(); var index = 0;");
        sb.AppendLine($"foreach (var item in property.Value.EnumerateArray()) {{ if (item.ValueKind != global::System.Text.Json.JsonValueKind.String) {Error("override_invalid_type", "member + \"[\" + index + \"]\"", "member + \"[\" + index + \"] must be a string pointer.\"")} var pointer = item.GetString()!; {support}.Pointer(pointer, path); if (!list.Contains(pointer)) list.Add(pointer); index++; }}");
        sb.AppendLine("resets = global::System.Collections.Immutable.ImmutableArray.CreateRange(list); break; }");
        foreach (var property in patchable.Where(Opaque))
            sb.AppendLine($"case {Quote(JsonName(property))}: {Error("override_member_not_readable", "member", "member + \" is set in code or bound by the run configuration serializer; it is not read from this JSON.\"")}");
        foreach (var property in patchable.Where(property => !Opaque(property)))
        {
            var name = property.Name; var json = Quote(JsonName(property)); var nested = IsNested(property); var underlying = Underlying(property.Type);
            sb.AppendLine($"case {json}: {{");
            if (!IsNullable(property.Type))
                sb.AppendLine($"if (property.Value.ValueKind == global::System.Text.Json.JsonValueKind.Null) {Error("override_null_not_allowed", "member", "member + \" cannot be null.\"")}");
            if (nested)
            {
                var patch = PatchName((INamedTypeSymbol)underlying);
                sb.AppendLine(IsNullable(property.Type)
                    ? $"if (property.Value.ValueKind == global::System.Text.Json.JsonValueKind.Null) v_{name} = ({patch}?)null; else v_{name} = {patch}.FromJson(property.Value, member);"
                    : $"v_{name} = {patch}.FromJson(property.Value, member);");
            }
            else
            {
                var nullable = IsNullable(property.Type);
                var read = underlying.TypeKind == TypeKind.Enum && !Array(underlying)
                    ? $"{support}.{(NamedEnum(underlying) ? "EnumNamed" : "EnumValue")}<{TypeName(underlying)}>(property.Value)"
                    : Read(underlying, "property.Value", "member");
                var expression = nullable ? $"(property.Value.ValueKind == global::System.Text.Json.JsonValueKind.Null ? ({TypeName(property.Type)})null : {read})" : read;
                sb.AppendLine($"v_{name} = {support}.ReadValue(() => {expression}, member);");
            }
            sb.AppendLine("break; }");
        }
        var locked = Properties(type).Where(property => !patchable.Contains(property, SymbolEqualityComparer.Default)).ToList();
        foreach (var property in locked)
            sb.AppendLine($"case {Quote(JsonName(property))}: {Error("override_not_overridable", "member", "member + \" cannot be changed for a run.\"")}");
        sb.AppendLine($"default: {Error("override_unknown_member", "member", "member + \" is not a known run-overridable setting; names are case-sensitive.\"")}");
        sb.AppendLine("} }");
        sb.AppendLine($"var result = new {self} {{ Resets = resets,");
        foreach (var property in patchable)
            sb.AppendLine($"@{property.Name} = v_{property.Name},");
        sb.AppendLine("}; result.Validate(path); return result; }");
    }

    /// <summary>Emits the JSON Schema of one overrides type, for contract documents that cannot see through its converter.</summary>
    private static void EmitJsonSchema(StringBuilder sb, List<IPropertySymbol> patchable)
    {
        sb.AppendLine("/// <summary>Describes the wire shape of this type as a JSON Schema.</summary>");
        sb.AppendLine("public static global::System.Text.Json.Nodes.JsonObject JsonSchema() { var properties = new global::System.Text.Json.Nodes.JsonObject {");
        foreach (var property in patchable.Where(property => !Opaque(property)))
        {
            var value = IsNested(property)
                ? PatchName((INamedTypeSymbol)Underlying(property.Type)) + ".JsonSchema()"
                : $"global::System.Text.Json.Nodes.JsonNode.Parse({Quote(SchemaJson(property.Type))})!";
            if (IsNested(property) && IsNullable(property.Type)) value = $"global::HPD.Agent.ConfigOverrideSupport.NullableSchema({value})";
            sb.AppendLine($"[{Quote(JsonName(property))}] = {value},");
        }
        sb.AppendLine("[\"resets\"] = global::System.Text.Json.Nodes.JsonNode.Parse(\"{\\\"type\\\":\\\"array\\\",\\\"items\\\":{\\\"type\\\":\\\"string\\\"}}\")! };");
        sb.AppendLine("return new global::System.Text.Json.Nodes.JsonObject { [\"type\"] = \"object\", [\"properties\"] = properties, [\"additionalProperties\"] = false }; }");
    }

    private static string SchemaJson(ITypeSymbol input)
    {
        var type = Underlying(input); var nullable = IsNullable(input);
        string Typed(string name) => nullable ? $"[\"{name}\",\"null\"]" : $"\"{name}\"";
        if (Array(type)) return $"{{\"type\":{Typed("array")},\"items\":{SchemaJson(((INamedTypeSymbol)type).TypeArguments[0])}}}";
        if (Dictionary(type)) return $"{{\"type\":{Typed("object")},\"additionalProperties\":{SchemaJson(((INamedTypeSymbol)type).TypeArguments[1])}}}";
        if (type.TypeKind == TypeKind.Enum)
        {
            var camel = NamedEnum(type);
            var names = string.Join(",", type.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue).Select(field => "\"" + (camel ? char.ToLowerInvariant(field.Name[0]) + field.Name.Substring(1) : field.Name) + "\""));
            return $"{{\"type\":{Typed("string")},\"enum\":[{names}{(nullable ? ",null" : "")}]}}";
        }
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: return $"{{\"type\":{Typed("boolean")}}}";
            case SpecialType.System_Byte: case SpecialType.System_SByte: case SpecialType.System_Int16: case SpecialType.System_UInt16:
            case SpecialType.System_Int32: case SpecialType.System_UInt32: case SpecialType.System_Int64: case SpecialType.System_UInt64:
                return $"{{\"type\":{Typed("integer")}}}";
            case SpecialType.System_Single: case SpecialType.System_Double: case SpecialType.System_Decimal: return $"{{\"type\":{Typed("number")}}}";
            case SpecialType.System_String: return $"{{\"type\":{Typed("string")}}}";
        }
        // A whole value is described by its own record schema; the document exporter resolves the named type (x-hpd-whole).
        if (type.SpecialType == SpecialType.System_Object) return "{}";
        if (Whole(type)) return $"{{\"type\":{Typed("object")},\"x-hpd-whole\":\"{type.ToDisplayString()}\"}}";
        return type.ToDisplayString() == "System.Text.Json.JsonElement" ? "{}" : $"{{\"type\":{Typed("string")}}}";
    }

    private static bool HasHandWrittenConverter(IAssemblySymbol assembly, string? ns, string name) =>
        assembly.GetTypeByMetadataName((ns is null ? "" : ns + ".") + name)?.GetAttributes()
            .Any(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonConverterAttribute") == true;

    private static bool IsNested(IPropertySymbol property) { if (Opaque(property)) return false; var type = Underlying(property.Type); return !Leaf(type) && !Array(type) && !Dictionary(type); }

    /// <summary>Emits Normalize, Validate, Apply and Layer for one overrides type.</summary>
    private static void EmitLayering(StringBuilder sb, INamedTypeSymbol type, List<IPropertySymbol> patchable, RunOverrideShape shape)
    {
        var self = OverridesName(type.Name); var fqn = TypeName(type);
        const string support = "global::HPD.Agent.ConfigOverrideSupport";
        const string hidden = "[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)] ";
        string Error(string code, string path, string message) => $"throw {support}.Error({Quote(code)}, {path}, {message});";
        // Whether the type has a public parameterless constructor (a nested overrides base for a null definition value).
        bool HasDefaultConstructor(ITypeSymbol value) => value is INamedTypeSymbol named && named.InstanceConstructors.Any(ctor => ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.Length == 0);

        // Names a reset pointer may target, resolved without allocating overrides.
        sb.AppendLine(hidden + "public static bool CanReset(string[] segments, int index) { if (index >= segments.Length) return false; switch (segments[index]) {");
        foreach (var property in patchable)
        {
            var nested = IsNested(property);
            sb.AppendLine($"case {Quote(JsonName(property))}: return index == segments.Length - 1{(nested ? $" || {PatchName((INamedTypeSymbol)Underlying(property.Type))}.CanReset(segments, index + 1)" : "")};");
        }
        sb.AppendLine("default: return false; } }");

        // HasValues: whether the layer gives any value (resets alone do not count).
        sb.AppendLine(hidden + "public bool HasValues() {");
        foreach (var property in patchable)
            sb.AppendLine($"if (this.@{property.Name}.IsSpecified{(IsNested(property) ? $" && (this.@{property.Name}.Value is null || this.@{property.Name}.Value.HasValues())" : "")}) return true;");
        sb.AppendLine("return false; }");

        // Normalize: validate pointers and move nested pointers into the nested overrides, so every object holds direct pointers only.
        sb.AppendLine(hidden + $"public {self} Normalize(string path = \"overrides\", global::System.Collections.Immutable.ImmutableArray<string> extraResets = default) {{");
        sb.AppendLine("var direct = new global::System.Collections.Generic.List<string>(); var deep = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.List<string>>(global::System.StringComparer.Ordinal);");
        sb.AppendLine($"foreach (var pointer in {support}.MergeResets(this.Resets, extraResets)) {{");
        sb.AppendLine($"var segments = {support}.Pointer(pointer, path);");
        sb.AppendLine($"if (!CanReset(segments, 0)) {Error("override_reset_unknown", "path + \".resets\"", "$\"{path}.resets: '{pointer}' does not name a run-overridable setting.\"")};");
        sb.AppendLine("if (segments.Length == 1) { if (!direct.Contains(pointer)) direct.Add(pointer); }");
        sb.AppendLine("else { if (!deep.TryGetValue(segments[0], out var list)) deep[segments[0]] = list = new(); list.Add(pointer.Substring(pointer.IndexOf('/', 1))); } }");
        foreach (var property in patchable.Where(IsNested))
        {
            var name = property.Name; var json = Quote(JsonName(property)); var patch = PatchName((INamedTypeSymbol)Underlying(property.Type)) + (IsNullable(property.Type) ? "?" : "");
            var plain = PatchName((INamedTypeSymbol)Underlying(property.Type));
            sb.AppendLine($"global::HPD.Agent.OverrideValue<{patch}> v_{name} = this.@{name};");
            sb.AppendLine($"if (deep.TryGetValue({json}, out var deep_{name}) && !direct.Contains(\"/\" + {json})) {{");
            sb.AppendLine($"if (v_{name}.IsSpecified && v_{name}.Value is null) {Error("override_reset_conflict", $"path + \".\" + {json}", $"$\"{{path}}.\" + {json} + \" is set to null and has a nested reset in the same layer.\"")};");
            sb.AppendLine($"var current_{name} = v_{name}.IsSpecified ? v_{name}.Value! : new {plain}(); v_{name} = current_{name}.Normalize(path + \".\" + {json}, global::System.Collections.Immutable.ImmutableArray.CreateRange(deep_{name})); }}");
            sb.AppendLine($"else if (v_{name}.IsSpecified && v_{name}.Value is not null) v_{name} = v_{name}.Value.Normalize(path + \".\" + {json});");
        }
        sb.AppendLine($"return new {self} {{ Resets = global::System.Collections.Immutable.ImmutableArray.CreateRange(direct),");
        foreach (var property in patchable) sb.AppendLine($"@{property.Name} = {(IsNested(property) ? "v_" + property.Name : "this.@" + property.Name)},");
        sb.AppendLine("}; }");

        // Validate
        sb.AppendLine("/// <summary>Validates one layer as supplied: pointers, reset/value conflicts and nulls.</summary>");
        sb.AppendLine("public void Validate(string path = \"overrides\") { var layer = Normalize(path);");
        foreach (var property in patchable)
        {
            var name = property.Name; var json = Quote(JsonName(property)); var nested = IsNested(property);
            sb.AppendLine($"if (layer.@{name}.IsSpecified) {{");
            sb.AppendLine($"if ({support}.HasReset(layer.Resets, \"/\" + {json}){(nested ? $" && (layer.@{name}.Value is null || layer.@{name}.Value.HasValues())" : "")}) {Error("override_reset_conflict", $"path + \".\" + {json}", $"$\"{{path}}.\" + {json} + \" is both given a value and reset in the same layer.\"")};");
            if (!IsNullable(property.Type) && (nested || Underlying(property.Type).IsReferenceType))
                sb.AppendLine($"if ((object?)layer.@{name}.Value is null) {Error("override_null_not_allowed", $"path + \".\" + {json}", $"$\"{{path}}.\" + {json} + \" cannot be null.\"")};");
            if (nested) sb.AppendLine($"if (layer.@{name}.Value is not null) layer.@{name}.Value.Validate(path + \".\" + {json});");
            sb.AppendLine("}");
        }
        sb.AppendLine("}");

        // Apply
        sb.AppendLine($"/// <summary>Returns the effective settings: this layer's values combined with <paramref name=\"definition\"/>.</summary>");
        sb.AppendLine($"public {fqn} Apply({fqn} definition, string path = \"overrides\") {{");
        sb.AppendLine("if (definition is null) throw new global::System.ArgumentNullException(nameof(definition)); var layer = Normalize(path); var result = definition;");
        var selector = patchable.FirstOrDefault(SelectsProvider);
        var bound = selector is null ? new List<IPropertySymbol>() : patchable.Where(ProviderBound).ToList();
        if (selector is not null && bound.Count > 0)
        {
            // A layer that selects a different provider starts the family fresh: what belongs to the previous provider is dropped before the layer's own members apply.
            var sel = "@" + selector.Name;
            sb.AppendLine($"if (layer.{sel}.IsSpecified && layer.{sel}.Value is {{ }} selected && definition.{sel} is {{ }} current && !string.Equals(selected.Key, current.Key, global::System.StringComparison.OrdinalIgnoreCase)) result = result with {{ {string.Join(", ", bound.Select(property => $"@{property.Name} = default"))} }};");
        }
        foreach (var property in patchable)
        {
            var name = property.Name; var json = Quote(JsonName(property)); var rule = CombineOf(property); var nested = IsNested(property);
            var member = $"path + \".\" + {json}";
            sb.AppendLine($"if (layer.@{name}.IsSpecified) {{");
            if (nested)
            {
                var underlying = Underlying(property.Type);
                sb.AppendLine($"var patch = layer.@{name}.Value;");
                sb.AppendLine("if (patch is null) {");
                sb.AppendLine(IsNullable(property.Type) ? $"result = result with {{ @{name} = null }};" : Error("override_null_not_allowed", member, $"$\"{{path}}.\" + {json} + \" cannot be null.\""));
                sb.AppendLine("}");
                if (IsNullable(property.Type))
                {
                    sb.AppendLine($"else if (definition.@{name} is null) {{ if (patch.HasValues()) {(HasDefaultConstructor(underlying) ? $"result = result with {{ @{name} = patch.Apply(new {TypeName(underlying)}(), {member}) }};" : Error("override_base_missing", member, $"$\"{{path}}.\" + {json} + \" is not set in the definition and has no default to apply to.\"")) }; }}");
                    sb.AppendLine($"else result = result with {{ @{name} = patch.Apply(definition.@{name}, {member}) }};");
                }
                else sb.AppendLine($"else result = result with {{ @{name} = patch.Apply(definition.@{name}, {member}) }};");
            }
            else
            {
                var value = $"layer.@{name}.Value";
                if (!IsNullable(property.Type) && Underlying(property.Type).IsReferenceType)
                    sb.AppendLine($"if ((object?){value} is null) {Error("override_null_not_allowed", member, $"$\"{{path}}.\" + {json} + \" cannot be null.\"")};");
                var expression = rule switch
                {
                    1 when Array(Underlying(property.Type)) => $"{support}.AppendArray(definition.@{name}, {value})",
                    1 => $"{support}.AppendString(definition.@{name}, {value})!",
                    2 when Underlying(property.Type).TypeKind == TypeKind.Enum => $"{support}.NarrowEnum(definition.@{name}, {value}, {member}, \"the definition\", \"the run overrides\")",
                    2 => $"{support}.Narrow(definition.@{name}, {value}, {member}, \"the definition\", \"the run overrides\")",
                    3 => $"{support}.Subset(definition.@{name}, {value}, {member}, \"the definition\", \"the run overrides\")",
                    _ => value
                };
                sb.AppendLine($"result = result with {{ @{name} = {expression} }};");
            }
            sb.AppendLine("}");
        }
        sb.AppendLine("return result; }");

        // Layer
        sb.AppendLine($"/// <summary>Combines two run layers into one; <paramref name=\"higher\"/> wins by each setting's rule, and its resets are kept.</summary>");
        sb.AppendLine($"public static {self} Layer({self} lower, {self} higher, string lowerLayer = \"the lower layer\", string higherLayer = \"the higher layer\", string path = \"overrides\") {{");
        sb.AppendLine("if (lower is null) throw new global::System.ArgumentNullException(nameof(lower)); if (higher is null) throw new global::System.ArgumentNullException(nameof(higher));");
        sb.AppendLine("lower = lower.Normalize(path); higher = higher.Normalize(path);");
        var layerSelector = patchable.FirstOrDefault(SelectsProvider);
        var layerBound = layerSelector is null ? new List<IPropertySymbol>() : patchable.Where(ProviderBound).ToList();
        if (layerSelector is not null && layerBound.Count > 0)
            sb.AppendLine($"var switched = lower.@{layerSelector.Name}.IsSpecified && higher.@{layerSelector.Name}.IsSpecified && lower.@{layerSelector.Name}.Value is {{ }} lowerSelection && higher.@{layerSelector.Name}.Value is {{ }} higherSelection && !string.Equals(lowerSelection.Key, higherSelection.Key, global::System.StringComparison.OrdinalIgnoreCase);");
        foreach (var property in patchable)
        {
            var name = property.Name; var json = Quote(JsonName(property)); var rule = CombineOf(property); var nested = IsNested(property);
            var member = $"path + \".\" + {json}";
            var patch = nested ? PatchName((INamedTypeSymbol)Underlying(property.Type)) + (IsNullable(property.Type) ? "?" : "") : TypeName(property.Type);
            var dropped = layerBound.Any(value => value.Name == name) ? " || switched" : "";
            if (shape.Tightens(property))
                sb.AppendLine($"if (lower.@{name}.IsSpecified && {support}.HasReset(higher.Resets, \"/\" + {json})) {support}.RefuseReset({member}, lowerLayer, higherLayer);");
            sb.AppendLine($"global::HPD.Agent.OverrideValue<{patch}> v_{name} = {support}.HasReset(higher.Resets, \"/\" + {json}){dropped} ? default : lower.@{name};");
            sb.AppendLine($"if (higher.@{name}.IsSpecified) {{");
            if (nested)
                sb.AppendLine($"if (!v_{name}.IsSpecified || v_{name}.Value is null || higher.@{name}.Value is null) v_{name} = higher.@{name}; else v_{name} = {PatchName((INamedTypeSymbol)Underlying(property.Type))}.Layer(v_{name}.Value, higher.@{name}.Value, lowerLayer, higherLayer, {member});");
            else
            {
                var combined = rule switch
                {
                    1 when Array(Underlying(property.Type)) => $"{support}.AppendArray(v_{name}.Value, higher.@{name}.Value)",
                    1 => $"{support}.AppendString(v_{name}.Value, higher.@{name}.Value)!",
                    2 when Underlying(property.Type).TypeKind == TypeKind.Enum => $"{support}.NarrowEnum(v_{name}.Value, higher.@{name}.Value, {member}, lowerLayer, higherLayer)",
                    2 => $"{support}.Narrow(v_{name}.Value, higher.@{name}.Value, {member}, lowerLayer, higherLayer)",
                    3 => $"{support}.Subset(v_{name}.Value, higher.@{name}.Value, {member}, lowerLayer, higherLayer)",
                    _ => null
                };
                sb.AppendLine(combined is null ? $"v_{name} = higher.@{name};" : $"v_{name} = v_{name}.IsSpecified ? {combined} : higher.@{name};");
            }
            sb.AppendLine("}");
        }
        sb.AppendLine($"return new {self} {{ Resets = {support}.MergeResets(lower.Resets, higher.Resets),");
        foreach (var property in patchable) sb.AppendLine($"@{property.Name} = v_{property.Name},");
        sb.AppendLine("}; }");

        // SpecifiedMembers: the names of the members this layer gives (resets alone do not count), for provenance.
        sb.AppendLine("/// <summary>Gets the names of the members this layer gives a value for; resets alone do not count.</summary>");
        sb.AppendLine("public global::System.Collections.Generic.IEnumerable<string> SpecifiedMembers() {");
        foreach (var property in patchable)
            sb.AppendLine($"if (this.@{property.Name}.IsSpecified) yield return {Quote(property.Name)};");
        sb.AppendLine("yield break; }");

        // FromDefinition: a definition value read as a run layer. Every member the definition gives is specified; an absent (null) member is left to the layer beneath.
        sb.AppendLine("/// <summary>Reads a definition value as a layer: every member it gives is specified, and a null member is left unspecified.</summary>");
        sb.AppendLine($"public static {self} FromDefinition({fqn} value) {{");
        sb.AppendLine("if (value is null) throw new global::System.ArgumentNullException(nameof(value));");
        foreach (var property in patchable)
        {
            var name = property.Name; var nested = IsNested(property);
            var patch = nested ? PatchName((INamedTypeSymbol)Underlying(property.Type)) + (IsNullable(property.Type) ? "?" : "") : TypeName(property.Type);
            sb.AppendLine($"global::HPD.Agent.OverrideValue<{patch}> v_{name} = default;");
            if (nested)
                sb.AppendLine($"if (value.@{name} is not null) v_{name} = {PatchName((INamedTypeSymbol)Underlying(property.Type))}.FromDefinition(value.@{name});");
            else if (Array(Underlying(property.Type)) && !IsNullable(property.Type))
                sb.AppendLine($"if (!value.@{name}.IsDefault) v_{name} = global::HPD.Agent.OverrideValue<{patch}>.Of(value.@{name});");
            else if (IsNullable(property.Type) || Underlying(property.Type).IsReferenceType)
                sb.AppendLine($"if (value.@{name} is not null) v_{name} = global::HPD.Agent.OverrideValue<{patch}>.Of(value.@{name});");
            else
                sb.AppendLine($"v_{name} = global::HPD.Agent.OverrideValue<{patch}>.Of(value.@{name});");
        }
        sb.AppendLine($"return new {self} {{");
        foreach (var property in patchable) sb.AppendLine($"@{property.Name} = v_{property.Name},");
        sb.AppendLine("}; }");
    }
    internal static string MiddlewareDefinitionName(string middlewareTypeName) =>
        // Encode the complete type name so distinct middleware cannot collide.
        "MiddlewareConfig_" + string.Concat(middlewareTypeName.Select(character => ((int)character).ToString("x4")));

    /// <summary>Computes which settings properties a run may change, mirroring the runtime schema rules.</summary>
    private sealed class RunOverrideShape
    {
        private readonly HashSet<INamedTypeSymbol> _underRun = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<INamedTypeSymbol, List<IPropertySymbol>> _patchable = new(SymbolEqualityComparer.Default);

        private readonly IAssemblySymbol _assembly;

        public RunOverrideShape(IEnumerable<INamedTypeSymbol> roots, IAssemblySymbol assembly)
        {
            _assembly = assembly;
            var plain = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            void Visit(ITypeSymbol input, bool run)
            {
                var type = Underlying(input);
                if (Array(type)) { Visit(((INamedTypeSymbol)type).TypeArguments[0], run); return; }
                if (Dictionary(type)) { Visit(((INamedTypeSymbol)type).TypeArguments[1], run); return; }
                if (Leaf(type) || type is not INamedTypeSymbol named) return;
                // A type reached through a run-settable property is run-settable in full.
                if (!(run ? _underRun.Add(named) : plain.Add(named))) return;
                foreach (var property in Properties(named)) if (!Opaque(property)) Visit(property.Type, run || Run(property));
            }
            foreach (var root in roots) Visit(root, false);
        }

        public List<IPropertySymbol> Patchable(INamedTypeSymbol type)
        {
            if (_patchable.TryGetValue(type, out var cached)) return cached;
            var result = new List<IPropertySymbol>();
            _patchable[type] = result;
            foreach (var property in Properties(type))
            {
                var value = Underlying(property.Type);
                var include = Opaque(property) ? Run(property) : !Leaf(value) && !Array(value) && !Dictionary(value) && value is INamedTypeSymbol nested
                    ? HasOverrides(nested)
                    : _underRun.Contains(type) || Run(property);
                if (include) result.Add(property);
            }
            return result;
        }

        /// <summary>Whether a member only tightens: it is Narrow or Subset, or a nested record that holds such a member.</summary>
        public bool Tightens(IPropertySymbol property) => Tightens(property, new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default));

        private bool Tightens(IPropertySymbol property, HashSet<INamedTypeSymbol> seen)
        {
            if (CombineOf(property) is 2 or 3) return true;
            var value = Underlying(property.Type);
            if (Opaque(property) || Leaf(value) || Array(value) || Dictionary(value) || value is not INamedTypeSymbol nested ||
                !SymbolEqualityComparer.Default.Equals(nested.ContainingAssembly, _assembly) || !seen.Add(nested)) return false;
            return Patchable(nested).Any(inner => Tightens(inner, seen));
        }

        // A nested type contributes a patch only when it has something a run may change. Types from
        // another assembly were generated there, so their compiled overrides type is the answer.
        private bool HasOverrides(INamedTypeSymbol type) =>
            SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _assembly)
                ? Patchable(type).Count > 0
                : type.ContainingNamespace.GetTypeMembers(OverridesName(type.Name)).Any();
    }

    /// <summary>The generated overrides type of a setting: the type name without a trailing "Config", then "Overrides" (<c>ToolOutputConfig</c> becomes <c>ToolOutputOverrides</c>).</summary>
    internal static string OverridesName(string typeName) =>
        (typeName.Length > "Config".Length && typeName.EndsWith("Config", System.StringComparison.Ordinal)
            ? typeName.Substring(0, typeName.Length - "Config".Length) : typeName) + "Overrides";

    private static string PatchName(INamedTypeSymbol type) => "global::" + (type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString() + ".") + OverridesName(type.Name);
    private static string Schema(ITypeSymbol input)
    {
        var type = Underlying(input); var kind = type.ToDisplayString() == "System.Text.Json.JsonElement" || Whole(type) ? "Json" : Leaf(type) ? "Scalar" : Array(type) ? "Array" : Dictionary(type) ? "Dictionary" : "Object";
        var extra = kind == "Object" ? ", new global::System.Collections.Generic.Dictionary<string, global::HPD.Agent.ConfigSchema> { " + string.Join(", ", Properties((INamedTypeSymbol)type).Where(property => !Opaque(property)).Select(property => $"[{Quote(JsonName(property))}] = {Schema(property.Type)}")) + " }" : "";
        return $"new global::HPD.Agent.ConfigSchema(global::HPD.Agent.ConfigKind.{kind}, {IsNullable(input).ToString().ToLowerInvariant()}{extra})";
    }
    private static string Read(ITypeSymbol input, string json, string path)
    {
        var type = Underlying(input);
        if (IsNullable(input)) return $"({json}.ValueKind == global::System.Text.Json.JsonValueKind.Null ? ({TypeName(input)})null : {Read(type, json, path)})";
        if (Array(type)) return $"global::HPD.Agent.ConfigJson.Array({json}, static (item, itemPath) => {Read(((INamedTypeSymbol)type).TypeArguments[0], "item", "itemPath")}, {path})";
        if (Dictionary(type)) return $"global::HPD.Agent.ConfigJson.Dictionary({json}, static (item, itemPath) => {Read(((INamedTypeSymbol)type).TypeArguments[1], "item", "itemPath")}, {path})";
        if (Whole(type)) return $"global::HPD.Agent.ConfigJson.Whole<{TypeName(type)}>({json})";
        // A free-form JSON value (a context property): read as its JSON element.
        if (type.SpecialType == SpecialType.System_Object) return $"(object){json}.Clone()";
        if (type.TypeKind == TypeKind.Enum) return $"global::HPD.Agent.ConfigJson.EnumValue<{TypeName(type)}>({json})";
        var method = type.SpecialType switch
        {
            SpecialType.System_String => "GetString() ?? throw new global::System.Text.Json.JsonException(\"Null string is not allowed.\")", SpecialType.System_Boolean => "GetBoolean()", SpecialType.System_Byte => "GetByte()", SpecialType.System_SByte => "GetSByte()",
            SpecialType.System_Int16 => "GetInt16()", SpecialType.System_UInt16 => "GetUInt16()", SpecialType.System_Int32 => "GetInt32()", SpecialType.System_UInt32 => "GetUInt32()", SpecialType.System_Int64 => "GetInt64()", SpecialType.System_UInt64 => "GetUInt64()", SpecialType.System_Single => "GetSingle()", SpecialType.System_Double => "GetDouble()", SpecialType.System_Decimal => "GetDecimal()", _ => null
        };
        if (method is not null) return json + "." + method;
        return type.ToDisplayString() switch
        {
            "System.TimeSpan" => $"global::System.TimeSpan.ParseExact({json}.GetString()!, \"c\", global::System.Globalization.CultureInfo.InvariantCulture)",
            "System.DateTime" => json + ".GetDateTime()", "System.DateTimeOffset" => json + ".GetDateTimeOffset()", "System.Guid" => json + ".GetGuid()", "System.Text.Json.JsonElement" => json + ".Clone()",
            _ => $"{Name((INamedTypeSymbol)type)}.Read({json}, {path})"
        };
    }
    private static string Write(ITypeSymbol input, string value)
    {
        var type = Underlying(input);
        if (IsNullable(input)) return $"if ({value} is null) writer.WriteNullValue(); else {{ {Write(type, Nullable(input) ? value + ".Value" : value)} }}";
        if (Array(type)) return $"global::HPD.Agent.ConfigJson.WriteArray(writer, {value}, static (writer, item) => {{ {Write(((INamedTypeSymbol)type).TypeArguments[0], "item")} }});";
        if (Dictionary(type)) return $"global::HPD.Agent.ConfigJson.WriteDictionary(writer, {value}, static (writer, item) => {{ {Write(((INamedTypeSymbol)type).TypeArguments[1], "item")} }});";
        if (Whole(type)) return $"global::HPD.Agent.ConfigJson.WriteWhole(writer, {value});";
        if (type.SpecialType == SpecialType.System_Object) return $"global::HPD.Agent.ConfigJson.WriteObject(writer, {value});";
        if (type.TypeKind == TypeKind.Enum) return $"writer.WriteStringValue({value}.ToString());";
        if (type.SpecialType == SpecialType.System_String) return $"writer.WriteStringValue({value});";
        if (type.SpecialType == SpecialType.System_Boolean) return $"writer.WriteBooleanValue({value});";
        if (Leaf(type)) return type.ToDisplayString() switch
        {
            "System.TimeSpan" => $"writer.WriteStringValue({value}.ToString(\"c\", global::System.Globalization.CultureInfo.InvariantCulture));",
            "System.DateTime" or "System.DateTimeOffset" or "System.Guid" => $"writer.WriteStringValue({value});",
            "System.Text.Json.JsonElement" => $"{value}.WriteTo(writer);",
            _ => $"writer.WriteNumberValue({value});"
        };
        return $"{Name((INamedTypeSymbol)type)}.Write(writer, {value});";
    }
}
