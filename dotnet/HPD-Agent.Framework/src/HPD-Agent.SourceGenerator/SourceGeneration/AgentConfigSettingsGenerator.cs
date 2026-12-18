using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.Agent.SourceGenerator.SourceGeneration;

/// <summary>
/// Completes an <c>[AgentConfig] sealed partial record</c>: writes the presence-tracking property bodies (C# 14 <c>field</c> keyword),
/// the internal <c>Presence</c> bit set, value equality and the <c>Members</c> table the runtime walks. Everything else is library code.
/// </summary>
[Generator]
public sealed class AgentConfigSettingsGenerator : IIncrementalGenerator
{
    private const string AgentConfigAttribute = "HPD.Agent.AgentConfigAttribute";
    private const string RunConfigAttribute = "HPD.Agent.RunConfigAttribute";
    private const string SettingsValueAttribute = "HPD.Agent.SettingsValueAttribute";

    private static readonly DiagnosticDescriptor InvalidDeclaration = new("HPDCFG010", "Invalid [AgentConfig] declaration",
        "'{0}' is marked {2} but {1}", "HPD.Agent.Config", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor RunConfigOutsideAgentConfig = new("HPDCFG011", "[RunConfig] outside an [AgentConfig] record",
        "'{0}' is marked [RunConfig] but its record '{1}' is not marked [AgentConfig]", "HPD.Agent.Config", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor InvalidCombine = new("HPDCFG012", "Combine rule not valid for the member type",
        "'{0}' uses Combine.{1}, which is valid only on {2}", "HPD.Agent.Config", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor InvalidMember = new("HPDCFG013", "Invalid [AgentConfig] member",
        "'{0}' {1}", "HPD.Agent.Config", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor TooManyMembers = new("HPDCFG014", "Too many [AgentConfig] members",
        "'{0}' declares {1} settings; presence tracking supports at most 64", "HPD.Agent.Config", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor UnsupportedType = new("HPDCFG015", "Unsupported [AgentConfig] member type",
        "'{0}' has type '{1}', which a settings record cannot read from JSON; use a bool, number, string, enum, TimeSpan, a nullable of those, ImmutableArray<T> of one, or a sealed record marked [SettingsValue] (a whole value)", "HPD.Agent.Config", DiagnosticSeverity.Error, true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var records = context.SyntaxProvider.ForAttributeWithMetadataName(
            AgentConfigAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, _) => Analyze((INamedTypeSymbol)attributeContext.TargetSymbol));
        context.RegisterSourceOutput(records, static (production, model) =>
        {
            foreach (var diagnostic in model.Diagnostics) production.ReportDiagnostic(diagnostic.ToDiagnostic());
            if (model.Source is not null) production.AddSource(model.HintName, model.Source);
        });

        // A [SettingsValue] record is a nested whole value: ordinary properties, no presence, replaced as a unit by a run.
        var values = context.SyntaxProvider.ForAttributeWithMetadataName(
            SettingsValueAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, _) => Analyze((INamedTypeSymbol)attributeContext.TargetSymbol, whole: true));
        context.RegisterSourceOutput(values, static (production, model) =>
        {
            foreach (var diagnostic in model.Diagnostics) production.ReportDiagnostic(diagnostic.ToDiagnostic());
            if (model.Source is not null) production.AddSource(model.HintName, model.Source);
        });

        var misplaced = context.SyntaxProvider.ForAttributeWithMetadataName(
            RunConfigAttribute,
            static (node, _) => node is PropertyDeclarationSyntax,
            static (attributeContext, _) =>
            {
                var property = (IPropertySymbol)attributeContext.TargetSymbol;
                var type = property.ContainingType;
                if (type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == AgentConfigAttribute)) return null;
                return new DiagnosticInfo(RunConfigOutsideAgentConfig, property.Locations.FirstOrDefault(), property.Name, type.Name);
            });
        context.RegisterSourceOutput(misplaced, static (production, info) => { if (info is not null) production.ReportDiagnostic(info.ToDiagnostic()); });
    }

    private sealed class DiagnosticInfo : IEquatable<DiagnosticInfo>
    {
        private readonly DiagnosticDescriptor _descriptor; private readonly string[] _args;
        private readonly string? _path; private readonly Microsoft.CodeAnalysis.Text.TextSpan _span; private readonly Microsoft.CodeAnalysis.Text.LinePositionSpan _lines;

        public DiagnosticInfo(DiagnosticDescriptor descriptor, Location? location, params string[] args)
        {
            _descriptor = descriptor; _args = args;
            if (location is { IsInSource: true }) { _path = location.SourceTree?.FilePath ?? ""; _span = location.SourceSpan; _lines = location.GetLineSpan().Span; }
        }

        public Diagnostic ToDiagnostic() => Diagnostic.Create(_descriptor,
            _path is null ? Location.None : Location.Create(_path, _span, _lines), _args.Cast<object>().ToArray());

        public bool Equals(DiagnosticInfo? other) => other is not null && _descriptor.Id == other._descriptor.Id && _path == other._path
            && _span.Equals(other._span) && _args.SequenceEqual(other._args);
        public override bool Equals(object? obj) => Equals(obj as DiagnosticInfo);
        public override int GetHashCode() => _descriptor.Id.GetHashCode() ^ (_path?.GetHashCode() ?? 0) ^ _span.GetHashCode();
    }

    private sealed class Model : IEquatable<Model>
    {
        public Model(string hintName, string? source, List<DiagnosticInfo> diagnostics) { HintName = hintName; Source = source; Diagnostics = diagnostics; }
        public string HintName { get; }
        public string? Source { get; }
        public List<DiagnosticInfo> Diagnostics { get; }
        public bool Equals(Model? other) => other is not null && HintName == other.HintName && Source == other.Source && Diagnostics.SequenceEqual(other.Diagnostics);
        public override bool Equals(object? obj) => Equals(obj as Model);
        public override int GetHashCode() => HintName.GetHashCode() ^ (Source?.GetHashCode() ?? 0);
    }

    private enum Kind { Value, List, Enum }

    private sealed class Member
    {
        public string Name = "", Camel = "", Accessibility = "public", TypeText = "", ItemTypeText = "", Codec = "", PropertyType = "";
        public Kind Kind; public bool Run, Nullable; public int Combine; public bool IsEnum;
    }

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly string[] CombineNames = { "Replace", "Narrow", "Subset" };

    private static bool IsSettingsValue(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsRecord: true, IsSealed: true, TypeKind: TypeKind.Class, IsGenericType: false }
        && type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == SettingsValueAttribute);

    private static Model Analyze(INamedTypeSymbol type, bool whole = false)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var location = type.Locations.FirstOrDefault();
        var hint = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "").Replace('<', '_').Replace('>', '_') + (whole ? ".SettingsValue.g.cs" : ".AgentConfig.g.cs");
        string? Invalid()
        {
            if (!type.IsRecord || type.TypeKind != TypeKind.Class) return "is not a record class; write 'public sealed partial record'";
            if (!type.IsSealed) return "is not sealed; write 'public sealed partial record'";
            if (type.IsGenericType) return "is generic, which settings records cannot be";
            if (type.ContainingType is not null) return "is nested; declare it at namespace level";
            if (type.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() is TypeDeclarationSyntax declaration && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                return "is not partial; write 'public sealed partial record'";
            return null;
        }
        var invalid = Invalid();
        if (invalid is not null)
        {
            diagnostics.Add(new DiagnosticInfo(InvalidDeclaration, location, type.Name, invalid, whole ? "[SettingsValue]" : "[AgentConfig]"));
            return new Model(hint, null, diagnostics);
        }

        var members = new List<Member>();
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>().Where(p => !p.IsStatic && !p.IsImplicitlyDeclared && !p.IsIndexer))
        {
            var where = property.Locations.FirstOrDefault();
            var run = property.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == RunConfigAttribute);
            if (whole)
            {
                // A whole value keeps ordinary properties: nothing tracks whether one is set, because a run replaces the value as a unit.
                if (property.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || property.IsPartialDefinition) continue;
                if (property.Name is "Members" or "Section")
                { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "collides with a member the generator writes; rename it")); continue; }
                if (run is not null)
                { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "is inside a [SettingsValue] record, which a run replaces as a whole, so it cannot carry [RunConfig]")); continue; }
                if (property.GetMethod is null || property.SetMethod is null || !property.SetMethod.IsInitOnly || property.IsReadOnly
                    || property.DeclaredAccessibility != Accessibility.Public || property.GetMethod.DeclaredAccessibility != Accessibility.Public || property.SetMethod.DeclaredAccessibility != Accessibility.Public)
                { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "must be a public auto property declared exactly '{ get; init; }'")); continue; }
                var plain = Describe(property);
                if (plain is null)
                { diagnostics.Add(new DiagnosticInfo(UnsupportedType, where, property.Name, property.Type.ToDisplayString())); continue; }
                if (plain.Kind == Kind.List)
                { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "is a list inside a [SettingsValue] record, which is not supported: a default ImmutableArray would not compare or enumerate; make the list a member of the [AgentConfig] record or use a scalar")); continue; }
                members.Add(plain);
                continue;
            }
            if (!property.IsPartialDefinition)
            {
                if (property.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
                    diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "must be a 'partial' property so the generator can track whether it is set"));
                continue;
            }
            if (property.Name is "Presence" or "Members" or "Section")
            { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "collides with a member the generator writes; rename it")); continue; }
            if (property.GetMethod is null || property.SetMethod is null || !property.SetMethod.IsInitOnly || property.IsReadOnly)
            { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "must declare exactly '{ get; init; }'")); continue; }
            if (property.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal) || property.GetMethod.DeclaredAccessibility != Accessibility.NotApplicable && property.GetMethod.DeclaredAccessibility != property.DeclaredAccessibility
                || property.SetMethod.DeclaredAccessibility != property.DeclaredAccessibility && property.SetMethod.DeclaredAccessibility != Accessibility.NotApplicable)
            { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "must be public or internal with accessors of the same accessibility")); continue; }

            var member = Describe(property);
            if (member is null)
            { diagnostics.Add(new DiagnosticInfo(UnsupportedType, where, property.Name, property.Type.ToDisplayString())); continue; }
            member.Run = run is not null;
            if (run is { ConstructorArguments: { Length: 1 } arguments } && arguments[0].Value is int rule) member.Combine = rule;
            if (member.Run && !ValidCombine(member))
            {
                var name = CombineNames[Math.Min(Math.Max(member.Combine, 0), 2)];
                diagnostics.Add(new DiagnosticInfo(InvalidCombine, where, property.Name, name,
                    member.Combine == 1 ? "ImmutableArray<T> or non-nullable enum members" : "ImmutableArray<T> members"));
                continue;
            }
            members.Add(member);
        }
        if (members.Count > 64)
        {
            diagnostics.Add(new DiagnosticInfo(TooManyMembers, location, type.Name, members.Count.ToString()));
            return new Model(hint, null, diagnostics);
        }
        if (diagnostics.Count > 0) return new Model(hint, null, diagnostics);
        var section = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == AgentConfigAttribute)
            ?.NamedArguments.FirstOrDefault(pair => pair.Key == "Section").Value.Value as string;
        return new Model(hint, Emit(type, members, whole, string.IsNullOrWhiteSpace(section) ? "settings" : section!), diagnostics);
    }

    private static bool ValidCombine(Member member) => member.Combine switch
    {
        0 => true,
        1 => member.Kind == Kind.List || member.Kind == Kind.Enum && !member.Nullable,
        2 => member.Kind == Kind.List,
        _ => false,
    };

    private static string? ScalarCodec(ITypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: return "global::HPD.Agent.SettingsCodecs.Boolean";
            case SpecialType.System_Byte: return "global::HPD.Agent.SettingsCodecs.Byte";
            case SpecialType.System_SByte: return "global::HPD.Agent.SettingsCodecs.SByte";
            case SpecialType.System_Int16: return "global::HPD.Agent.SettingsCodecs.Int16";
            case SpecialType.System_UInt16: return "global::HPD.Agent.SettingsCodecs.UInt16";
            case SpecialType.System_Int32: return "global::HPD.Agent.SettingsCodecs.Int32";
            case SpecialType.System_UInt32: return "global::HPD.Agent.SettingsCodecs.UInt32";
            case SpecialType.System_Int64: return "global::HPD.Agent.SettingsCodecs.Int64";
            case SpecialType.System_UInt64: return "global::HPD.Agent.SettingsCodecs.UInt64";
            case SpecialType.System_Single: return "global::HPD.Agent.SettingsCodecs.Single";
            case SpecialType.System_Double: return "global::HPD.Agent.SettingsCodecs.Double";
            case SpecialType.System_Decimal: return "global::HPD.Agent.SettingsCodecs.Decimal";
            case SpecialType.System_String: return "global::HPD.Agent.SettingsCodecs.String";
        }
        if (type.TypeKind == TypeKind.Enum) return $"global::HPD.Agent.SettingsCodecs.Enum<{type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()";
        if (type.ToDisplayString() == "System.TimeSpan") return "global::HPD.Agent.SettingsCodecs.TimeSpan";
        return null;
    }

    private static Member? Describe(IPropertySymbol property)
    {
        var type = property.Type;
        var member = new Member
        {
            Name = property.Name, Camel = char.ToLowerInvariant(property.Name[0]) + property.Name.Substring(1),
            Accessibility = property.DeclaredAccessibility == Accessibility.Internal ? "internal" : "public",
            PropertyType = type.ToDisplayString(TypeFormat),
        };
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            var inner = ScalarCodec(nullable.TypeArguments[0]);
            if (inner is null) return null;
            member.Kind = Kind.Value; member.Nullable = true; member.TypeText = member.PropertyType; member.Codec = $"global::HPD.Agent.SettingsCodecs.Nullable({inner})";
            return member;
        }
        if (type is INamedTypeSymbol { OriginalDefinition: { Name: "ImmutableArray", ContainingNamespace: { Name: "Immutable" } } } list && list.TypeArguments.Length == 1)
        {
            var item = list.TypeArguments[0];
            if (item.NullableAnnotation == NullableAnnotation.Annotated || item is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) return null;
            var codec = ScalarCodec(item);
            if (codec is null) return null;
            member.Kind = Kind.List; member.TypeText = member.PropertyType; member.ItemTypeText = item.ToDisplayString(TypeFormat); member.Codec = codec;
            return member;
        }
        var scalar = ScalarCodec(type);
        if (scalar is null && IsSettingsValue(type))
        {
            var text = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            member.Kind = Kind.Value;
            member.Nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
            member.TypeText = member.PropertyType; member.Codec = $"global::HPD.Agent.SettingsCodecs.Whole<{text}>()";
            return member;
        }
        if (scalar is null) return null;
        member.Kind = type.TypeKind == TypeKind.Enum ? Kind.Enum : Kind.Value;
        member.IsEnum = type.TypeKind == TypeKind.Enum;
        member.Nullable = type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated;
        member.TypeText = member.PropertyType; member.Codec = scalar;
        return member;
    }

    private static string Emit(INamedTypeSymbol type, List<Member> members, bool whole, string section)
    {
        var self = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        if (ns is not null) sb.AppendLine($"namespace {ns}").AppendLine("{");
        sb.AppendLine($"partial record {type.Name} : global::HPD.Agent.ISettings<{self}>");
        sb.AppendLine("{");
        if (!whole)
        {
            sb.AppendLine("    /// <summary>Which members are set; written by the generated init accessors and excluded from JSON, schema and clients.</summary>");
            sb.AppendLine("    internal ulong Presence { get; init; }");
        }
        sb.AppendLine($"    private static readonly {self} s_defaults = new();");
        sb.AppendLine($"    public static string Section {{ get; }} = \"{section.Replace("\\", "\\\\").Replace("\"", "\\\"")}\";");
        if (!whole)
        {
            for (var i = 0; i < members.Count; i++)
            {
                var m = members[i];
                var getter = m.Kind == Kind.List ? $"field.IsDefault ? global::System.Collections.Immutable.ImmutableArray<{m.ItemTypeText}>.Empty : field" : "field";
                sb.AppendLine($"    {m.Accessibility} partial {m.PropertyType} {m.Name} {{ get => {getter}; init {{ field = value; Presence |= {1UL << i}UL; }} }}");
            }
            sb.AppendLine("    /// <summary>Value equality: two instances are equal when they set the same members to equal values.</summary>");
            sb.AppendLine($"    public bool Equals({type.Name}? other) => global::HPD.Agent.Settings.AreEqual(this, other);");
            sb.AppendLine("    public override int GetHashCode() => global::HPD.Agent.Settings.Hash(this);");
        }
        sb.AppendLine($"    public static global::System.Collections.Generic.IReadOnlyList<global::HPD.Agent.SettingsMember<{self}>> Members {{ get; }} = new global::HPD.Agent.SettingsMember<{self}>[]");
        sb.AppendLine("    {");
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i]; var bit = $"{1UL << i}UL";
            var get = $"static t => t.{m.Name}";
            var set = $"static (t, v) => t with {{ {m.Name} = v }}";
            var clear = whole ? $"static t => t with {{ {m.Name} = s_defaults.{m.Name} }}" : $"static t => t with {{ {m.Name} = s_defaults.{m.Name}, Presence = t.Presence & ~{bit} }}";
            var isSet = whole ? "static _ => true" : $"static t => (t.Presence & {bit}) != 0";
            var run = m.Run ? "true" : "false"; var combine = $"global::HPD.Agent.Combine.{CombineNames[m.Combine]}";
            string call;
            switch (m.Kind)
            {
                case Kind.List:
                    call = $"global::HPD.Agent.SettingsMember.List<{self}, {m.ItemTypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {combine}, {bit}, {get}, {set}, {clear}, {isSet}, {m.Codec})"; break;
                case Kind.Enum:
                    call = $"global::HPD.Agent.SettingsMember.Enum<{self}, {m.TypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {combine}, {bit}, {get}, {set}, {clear}, {isSet})"; break;
                default:
                    call = $"global::HPD.Agent.SettingsMember.Value<{self}, {m.TypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {bit}, {(m.Nullable ? "true" : "false")}, {get}, {set}, {clear}, {isSet}, {m.Codec})"; break;
            }
            sb.AppendLine($"        {call},");
        }
        sb.AppendLine("    };");
        sb.AppendLine("}");
        if (ns is not null) sb.AppendLine("}");
        return sb.ToString();
    }
}
