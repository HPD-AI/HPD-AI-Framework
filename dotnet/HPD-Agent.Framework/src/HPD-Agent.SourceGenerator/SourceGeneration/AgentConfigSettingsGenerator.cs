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
    private const string SettingsJsonAttribute = "HPD.Agent.SettingsJsonAttribute";
    private const string ProcessLocalAttribute = "HPD.Agent.ProcessLocalAttribute";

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
        "'{0}' has type '{1}', which a settings record cannot read from JSON; use a bool, number, string, enum, TimeSpan, a nullable of those, ImmutableArray<T> of one, ImmutableDictionary<string, string>? or ImmutableDictionary<string, object>?, ImmutableArray<T> of a sealed record marked [SettingsJson], a sealed record marked [SettingsValue] (a whole value), a sealed record marked [SettingsJson], or a sealed record marked [AgentConfig] (a nested group)", "HPD.Agent.Config", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InvalidAgentSection = new("HPDCFG016", "Invalid agent section declaration",
        "'{0}' is marked AgentSection = true but {1}", "HPD.Agent.Config", DiagnosticSeverity.Error, true);
    private static readonly DiagnosticDescriptor SectionNameCollision = new("HPDCFG017", "Setting section name collides",
        "'{0}' declares the section name '{1}', which {2}; choose a different Section", "HPD.Agent.Config", DiagnosticSeverity.Error, true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var records = context.SyntaxProvider.ForAttributeWithMetadataName(
            AgentConfigAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, _) => Analyze((INamedTypeSymbol)attributeContext.TargetSymbol, attributeContext.SemanticModel.Compilation));
        context.RegisterSourceOutput(records, static (production, model) =>
        {
            foreach (var diagnostic in model.Diagnostics) production.ReportDiagnostic(diagnostic.ToDiagnostic());
            if (model.Source is not null) production.AddSource(model.HintName, model.Source);
            if (model.SectionSource is not null) production.AddSource(model.SectionHintName!, model.SectionSource);
        });

        // Two records of one compilation may not claim the same section name; another loaded library's claim is refused when it registers.
        context.RegisterSourceOutput(records.Where(static model => model.Declaration is not null).Collect(), static (production, models) =>
        {
            foreach (var group in models.GroupBy(static model => model.Declaration!.Value.Name, StringComparer.OrdinalIgnoreCase).Where(static group => group.Count() > 1))
                foreach (var model in group)
                    production.ReportDiagnostic(model.Declaration!.Value.Location.At(SectionNameCollision, model.Declaration.Value.Type, group.Key,
                        "another [AgentConfig(AgentSection = true)] record in this project also declares").ToDiagnostic());
        });

        // A [SettingsValue] record is a nested whole value: ordinary properties, no presence, replaced as a unit by a run.
        var values = context.SyntaxProvider.ForAttributeWithMetadataName(
            SettingsValueAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, _) => Analyze((INamedTypeSymbol)attributeContext.TargetSymbol, null, whole: true));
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
        private string? _path; private Microsoft.CodeAnalysis.Text.TextSpan _span; private Microsoft.CodeAnalysis.Text.LinePositionSpan _lines;

        public DiagnosticInfo(DiagnosticDescriptor descriptor, Location? location, params string[] args)
        {
            _descriptor = descriptor; _args = args;
            if (location is { IsInSource: true }) { _path = location.SourceTree?.FilePath ?? ""; _span = location.SourceSpan; _lines = location.GetLineSpan().Span; }
        }

        /// <summary>The same place, reported under another descriptor.</summary>
        public DiagnosticInfo At(DiagnosticDescriptor descriptor, params string[] args)
        {
            var copy = new DiagnosticInfo(descriptor, null, args) { _path = _path, _span = _span, _lines = _lines };
            return copy;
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
        public Model(string hintName, string? source, List<DiagnosticInfo> diagnostics, string? sectionSource = null, SectionDeclaration? declaration = null)
        { HintName = hintName; Source = source; Diagnostics = diagnostics; SectionSource = sectionSource; Declaration = declaration; }
        public string HintName { get; }
        public string? Source { get; }
        public List<DiagnosticInfo> Diagnostics { get; }
        public string? SectionSource { get; }
        public string? SectionHintName => HintName.Replace(".AgentConfig.g.cs", ".AgentSection.g.cs");
        public SectionDeclaration? Declaration { get; }
        public bool Equals(Model? other) => other is not null && HintName == other.HintName && Source == other.Source && SectionSource == other.SectionSource
            && Declaration.Equals(other.Declaration) && Diagnostics.SequenceEqual(other.Diagnostics);
        public override bool Equals(object? obj) => Equals(obj as Model);
        public override int GetHashCode() => HintName.GetHashCode() ^ (Source?.GetHashCode() ?? 0);
    }

    /// <summary>A record that claims a top-level section name, kept to compare claims across the records of one compilation.</summary>
    private readonly struct SectionDeclaration : IEquatable<SectionDeclaration>
    {
        public SectionDeclaration(string name, string type, DiagnosticInfo location) { Name = name; Type = type; Location = location; }
        public string Name { get; }
        public string Type { get; }
        public DiagnosticInfo Location { get; }
        public bool Equals(SectionDeclaration other) => Name == other.Name && Type == other.Type && Location.Equals(other.Location);
        public override bool Equals(object? obj) => obj is SectionDeclaration other && Equals(other);
        public override int GetHashCode() => Name.GetHashCode() ^ Type.GetHashCode();
    }

    private enum Kind { Value, List, Enum, Group, Map, ObjectMap, ProcessLocal }

    private sealed class Member
    {
        public string Name = "", Camel = "", Accessibility = "public", TypeText = "", ItemTypeText = "", Codec = "", PropertyType = "";
        public Kind Kind; public bool Run, CodeOnly, Nullable, OutOfBand; public int Combine; public bool IsEnum; public string GroupType = ""; public string? LimitRule; public bool GroupRun;
    }

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
    private static readonly string[] CombineNames = { "Replace", "Narrow", "Subset", "Limit" };

    private static bool IsSettingsValue(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsRecord: true, IsSealed: true, TypeKind: TypeKind.Class, IsGenericType: false }
        && type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == SettingsValueAttribute);

    private static bool HasAttribute(ITypeSymbol type, string name) =>
        type.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == name);

    private static bool IsRecordClass(ITypeSymbol type) =>
        type is INamedTypeSymbol { IsRecord: true, IsSealed: true, TypeKind: TypeKind.Class, IsGenericType: false };

    private static bool IsSettingsJson(ITypeSymbol type) => IsRecordClass(type) && HasAttribute(type, SettingsJsonAttribute);

    private static bool IsGroupType(ITypeSymbol type) =>
        IsRecordClass(type) && type.NullableAnnotation != NullableAnnotation.Annotated && HasAttribute(type, AgentConfigAttribute);

    /// <summary>A group is run-settable when any member inside it carries [RunConfig], or any nested group does.</summary>
    private static bool GroupHasRun(INamedTypeSymbol group, HashSet<ISymbol>? seen = null)
    {
        seen ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        if (!seen.Add(group)) return false;
        foreach (var property in group.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == RunConfigAttribute)) return true;
            if (property.Type is INamedTypeSymbol nested && IsGroupType(nested) && GroupHasRun(nested, seen)) return true;
        }
        return false;
    }

    private static Model Analyze(INamedTypeSymbol type, Compilation? compilation, bool whole = false)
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

            var local = property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ProcessLocalAttribute);
            var member = local ? DescribeProcessLocal(property) : Describe(property, allowGroup: true);
            if (member is null)
            { diagnostics.Add(new DiagnosticInfo(UnsupportedType, where, property.Name, property.Type.ToDisplayString())); continue; }
            if (member.Kind == Kind.Group)
            {
                if (run is not null)
                { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "is a nested settings group, which is run-settable when any member inside it carries [RunConfig]; remove the attribute from the group")); continue; }
                member.Run = member.GroupRun;
                members.Add(member);
                continue;
            }
            member.Run = run is not null;
            member.CodeOnly = run?.NamedArguments.FirstOrDefault(pair => pair.Key == "CodeOnly").Value.Value is true;
            if (member.Kind == Kind.ProcessLocal && run is { ConstructorArguments: { Length: 1 } localArguments } && localArguments[0].Value is int localRule && localRule != 0)
            { diagnostics.Add(new DiagnosticInfo(InvalidMember, where, property.Name, "is a [ProcessLocal] member, which a run replaces as a whole; only Combine.Replace is valid")); continue; }
            if (run is { ConstructorArguments: { Length: 1 } arguments } && arguments[0].Value is int rule) member.Combine = rule;
            if (member.Run && !ValidCombine(member))
            {
                var name = CombineNames[Math.Min(Math.Max(member.Combine, 0), 3)];
                diagnostics.Add(new DiagnosticInfo(InvalidCombine, where, property.Name, name,
                    member.Combine switch { 1 => "ImmutableArray<T> or non-nullable enum members", 3 => "nullable bool, enum, AgentFileAccess, AgentServiceNames or AgentDesktopChoice members", _ => "ImmutableArray<T> members" }));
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
        var attribute = type.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == AgentConfigAttribute);
        var section = attribute?.NamedArguments.FirstOrDefault(pair => pair.Key == "Section").Value.Value as string;
        var source = Emit(type, members, whole, string.IsNullOrWhiteSpace(section) ? "settings" : section!);
        var agentSection = !whole && attribute?.NamedArguments.FirstOrDefault(pair => pair.Key == "AgentSection").Value.Value is true;
        if (!agentSection) return new Model(hint, source, diagnostics);

        var problem = InvalidSection(type, section, compilation, out var pascal);
        if (problem is not null)
        {
            diagnostics.Add(problem.Value.Collision
                ? new DiagnosticInfo(SectionNameCollision, location, type.Name, section ?? "", problem.Value.Text)
                : new DiagnosticInfo(InvalidAgentSection, location, type.Name, problem.Value.Text));
            return new Model(hint, source, diagnostics);
        }
        var located = new DiagnosticInfo(InvalidAgentSection, location);
        return new Model(hint, source, diagnostics, EmitSection(type, section!, pascal, members.Any(member => member.Run)),
            new SectionDeclaration(section!, type.Name, located));
    }

    /// <summary>Checks that a record may be a section of the agent definition and returns why not, with the property name it would use.</summary>
    private static (string Text, bool Collision)? InvalidSection(INamedTypeSymbol type, string? section, Compilation? compilation, out string pascal)
    {
        pascal = "";
        if (string.IsNullOrEmpty(section))
            return ("has no Section; give the section its wire name, for example [AgentConfig(Section = \"browser\", AgentSection = true)]", false);
        if (!char.IsLower(section![0]) || !section.All(static character => character < 128 && char.IsLetterOrDigit(character)))
            return ($"has the Section '{section}', which is not a camelCase name of ASCII letters and digits starting with a lowercase letter", false);
        pascal = char.ToUpperInvariant(section[0]) + section.Substring(1);
        if (compilation is null) return null;
        foreach (var core in new[] { "HPD.Agent.AgentConfig", "HPD.Agent.AgentRunConfig" })
        {
            if (compilation.GetTypeByMetadataName(core) is not { } coreType) continue;
            if (coreType.GetMembers(pascal).Length > 0 || coreType.GetMembers("With" + pascal).Length > 0)
                return ($"is already a member of {coreType.Name} (core, or '{(coreType.GetMembers(pascal).Length > 0 ? pascal : "With" + pascal)}'); an extension member would never be called", true);
        }
        return null;
    }

    private static string EmitSection(INamedTypeSymbol type, string section, string pascal, bool run)
    {
        var self = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var access = type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        var ns = type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString();
        var holder = type.Name + "AgentSection";
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CA2255 // the registration runs when this library's module loads");
        if (ns is not null) sb.AppendLine($"namespace {ns}").AppendLine("{");
        sb.AppendLine($"/// <summary>The <c>{section}</c> section of an agent definition and of a run, from <see cref=\"{self.Replace("global::", "")}\"/>.</summary>");
        sb.AppendLine($"{access} static class {holder}");
        sb.AppendLine("{");
        sb.AppendLine("    extension(global::HPD.Agent.AgentConfig config)");
        sb.AppendLine("    {");
        sb.AppendLine($"        /// <summary>Gets the {section} settings of the definition; the defaults when none were set.</summary>");
        sb.AppendLine($"        public {self} {pascal} => global::HPD.Agent.AgentSettingsSections.Get<{self}>(config);");
        sb.AppendLine($"        /// <summary>Sets the {section} settings of the definition, typically <c>c =&gt; c with {{ ... }}</c>, and returns the same definition.</summary>");
        sb.AppendLine($"        public global::HPD.Agent.AgentConfig With{pascal}(global::System.Func<{self}, {self}>? configure = null)");
        sb.AppendLine("        {");
        sb.AppendLine("            global::System.ArgumentNullException.ThrowIfNull(config);");
        sb.AppendLine($"            var current = global::HPD.Agent.AgentSettingsSections.Get<{self}>(config);");
        sb.AppendLine($"            return global::HPD.Agent.AgentSettingsSections.Set(config, configure is null ? current : configure(current) ?? throw new global::System.InvalidOperationException(\"The With{pascal} callback returned null. Return the settings to use, such as c => c with {{ ... }}.\"));");
        sb.AppendLine("        }");
        sb.AppendLine($"        /// <summary>Sets the {section} settings of the definition and returns the same definition.</summary>");
        sb.AppendLine($"        public global::HPD.Agent.AgentConfig With{pascal}({self} value) => global::HPD.Agent.AgentSettingsSections.Set(config, value);");
        sb.AppendLine("    }");
        if (run)
        {
            sb.AppendLine("    extension(global::HPD.Agent.AgentRunConfig run)");
            sb.AppendLine("    {");
            sb.AppendLine($"        /// <summary>Gets what this run sets of the {section} settings; null when the run does not set the section.</summary>");
            sb.AppendLine($"        public {self}? {pascal} => global::HPD.Agent.AgentSettingsSections.Get<{self}>(run);");
            sb.AppendLine($"        /// <summary>Sets the {section} settings of this run, typically <c>c =&gt; c with {{ ... }}</c> over what the run already sets, and returns the same run.</summary>");
            sb.AppendLine($"        public global::HPD.Agent.AgentRunConfig With{pascal}(global::System.Func<{self}, {self}> configure)");
            sb.AppendLine("        {");
            sb.AppendLine("            global::System.ArgumentNullException.ThrowIfNull(run);");
            sb.AppendLine("            global::System.ArgumentNullException.ThrowIfNull(configure);");
            sb.AppendLine($"            return global::HPD.Agent.AgentSettingsSections.Set(run, configure(global::HPD.Agent.AgentSettingsSections.Get<{self}>(run) ?? new {self}()) ?? throw new global::System.InvalidOperationException(\"The With{pascal} callback returned null. Return the settings to use, such as c => c with {{ ... }}.\"));");
            sb.AppendLine("        }");
            sb.AppendLine($"        /// <summary>Sets the {section} settings of this run and returns the same run.</summary>");
            sb.AppendLine($"        public global::HPD.Agent.AgentRunConfig With{pascal}({self} value) => global::HPD.Agent.AgentSettingsSections.Set(run, value);");
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        sb.AppendLine($"internal static class {holder}Registration");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine($"    internal static void Register() => global::HPD.Agent.AgentSettingsSections.Register<{self}>();");
        sb.AppendLine("}");
        if (ns is not null) sb.AppendLine("}");
        return sb.ToString();
    }

    private static bool ValidCombine(Member member) => member.Combine switch
    {
        0 => true,
        _ when member.Kind == Kind.ProcessLocal => false,
        1 => member.Kind == Kind.List || member.Kind == Kind.Enum && !member.Nullable,
        2 => member.Kind == Kind.List,
        3 => member.LimitRule is not null,
        _ => false,
    };

    private const string DesktopChoice = "HPD.Environment.Contracts.AgentDesktopChoice";

    private static bool IsFileAccess(ITypeSymbol type) =>
        type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString() == "HPD.Environment.Contracts.AgentFileAccess";

    private static bool IsServiceNames(ITypeSymbol type) =>
        type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString() == "HPD.Environment.Contracts.AgentServiceNames";

    /// <summary>The Combine.Limit rule of a nullable member, or null when the type has none.</summary>
    private static string? LimitRule(ITypeSymbol inner) =>
        inner.SpecialType == SpecialType.System_Boolean ? "global::HPD.Agent.SettingsLimits.Boolean"
        : inner.TypeKind == TypeKind.Enum ? $"global::HPD.Agent.SettingsLimits.Enum<{inner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>"
        : inner.ToDisplayString() == DesktopChoice ? "global::HPD.Agent.SettingsLimits.Desktop"
        : IsFileAccess(inner) ? "global::HPD.Agent.SettingsLimits.Files"
        : IsServiceNames(inner) ? "global::HPD.Agent.SettingsLimits.Services"
        : null;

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
        if (IsFileAccess(type)) return "global::HPD.Agent.SettingsCodecs.FileAccess";
        if (IsServiceNames(type)) return "global::HPD.Agent.SettingsCodecs.ServiceNames";
        if (type.ToDisplayString() == DesktopChoice) return "global::HPD.Agent.SettingsCodecs.DesktopChoice";
        return null;
    }

    private static Member DescribeProcessLocal(IPropertySymbol property)
    {
        var type = property.Type;
        var member = new Member
        {
            Name = property.Name, Camel = char.ToLowerInvariant(property.Name[0]) + property.Name.Substring(1),
            Accessibility = property.DeclaredAccessibility == Accessibility.Internal ? "internal" : "public",
            PropertyType = type.ToDisplayString(TypeFormat), Kind = Kind.ProcessLocal,
            Nullable = type.NullableAnnotation == NullableAnnotation.Annotated || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T },
        };
        member.TypeText = member.PropertyType;
        member.OutOfBand = property.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ProcessLocalAttribute
            && a.NamedArguments.Any(pair => pair.Key == "OutOfBand" && pair.Value.Value is true));
        if (type is INamedTypeSymbol { OriginalDefinition: { Name: "ImmutableArray", ContainingNamespace: { Name: "Immutable" } } } list && list.TypeArguments.Length == 1)
            member.ItemTypeText = list.TypeArguments[0].ToDisplayString(TypeFormat);
        return member;
    }

    private static Member? Describe(IPropertySymbol property, bool allowGroup = false)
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
            member.Kind = Kind.Value; member.Nullable = true; member.TypeText = member.PropertyType; member.Codec = $"global::HPD.Agent.SettingsCodecs.Nullable({inner})"; member.LimitRule = LimitRule(nullable.TypeArguments[0]);
            return member;
        }
        if (type is INamedTypeSymbol { OriginalDefinition: { Name: "ImmutableArray", ContainingNamespace: { Name: "Immutable" } } } list && list.TypeArguments.Length == 1)
        {
            var item = list.TypeArguments[0];
            if (item.NullableAnnotation == NullableAnnotation.Annotated || item is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }) return null;
            var codec = ScalarCodec(item);
            // A list may also hold [SettingsJson] records (a list of permission decisions); each item is read and written by System.Text.Json.
            if (codec is null && IsSettingsJson(item)) codec = $"global::HPD.Agent.SettingsCodecs.Json<{item.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}>()";
            if (codec is null) return null;
            member.Kind = Kind.List; member.TypeText = member.PropertyType; member.ItemTypeText = item.ToDisplayString(TypeFormat); member.Codec = codec;
            return member;
        }
        if (allowGroup && IsGroupType(type))
        {
            member.Kind = Kind.Group; member.GroupType = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            member.GroupRun = GroupHasRun((INamedTypeSymbol)type); member.TypeText = member.PropertyType;
            return member;
        }
        if (type is INamedTypeSymbol { OriginalDefinition: { Name: "ImmutableDictionary", ContainingNamespace: { Name: "Immutable" } }, TypeArguments.Length: 2 } objectMap
            && objectMap.TypeArguments[0].SpecialType == SpecialType.System_String && objectMap.TypeArguments[1].SpecialType == SpecialType.System_Object)
        {
            if (type.NullableAnnotation != NullableAnnotation.Annotated) return null;
            member.Kind = Kind.ObjectMap; member.Nullable = true; member.TypeText = member.PropertyType;
            return member;
        }
        if (type is INamedTypeSymbol { OriginalDefinition: { Name: "ImmutableDictionary", ContainingNamespace: { Name: "Immutable" } }, TypeArguments.Length: 2 } map
            && map.TypeArguments[0].SpecialType == SpecialType.System_String && map.TypeArguments[1].NullableAnnotation != NullableAnnotation.Annotated
            && ScalarCodec(map.TypeArguments[1]) is { } mapValue)
        {
            if (type.NullableAnnotation != NullableAnnotation.Annotated) return null;
            member.Codec = mapValue; member.ItemTypeText = map.TypeArguments[1].ToDisplayString(TypeFormat);
            member.Kind = Kind.Map; member.Nullable = true; member.TypeText = member.PropertyType;
            return member;
        }
        if (IsSettingsJson(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)))
        {
            var text = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            member.Kind = Kind.Value; member.Nullable = type.NullableAnnotation == NullableAnnotation.Annotated;
            member.TypeText = member.PropertyType; member.Codec = $"global::HPD.Agent.SettingsCodecs.Json<{text}>()";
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
        if (member.Nullable) member.LimitRule = LimitRule(type);
        return member;
    }

    private static string Emit(INamedTypeSymbol type, List<Member> members, bool whole, string section)
    {
        var self = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS8620 // a nullable reference member shares the non-nullable codec of its type");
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
                if (m.Kind == Kind.Group)
                {
                    sb.AppendLine($"    {m.Accessibility} partial {m.PropertyType} {m.Name} {{ get => field; init {{ field = value ?? throw new global::System.ArgumentNullException(nameof(value)); }} }}");
                    continue;
                }
                var getter = m.Kind == Kind.List || m.Kind == Kind.ProcessLocal && m.ItemTypeText.Length > 0 ? $"field.IsDefault ? global::System.Collections.Immutable.ImmutableArray<{m.ItemTypeText}>.Empty : field" : "field";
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
                case Kind.Group:
                    call = $"global::HPD.Agent.SettingsMember.Group<{self}, {m.GroupType}>(\"{m.Camel}\", \"{m.Name}\", {run}, {get}, {set})"; break;
                case Kind.ProcessLocal:
                    call = $"global::HPD.Agent.SettingsMember.ProcessLocal<{self}, {m.TypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {bit}, {(m.Nullable ? "true" : "false")}, {get}, {set}, {clear}, {isSet}, {(m.OutOfBand ? "true" : "false")})"; break;
                case Kind.Map:
                    call = $"global::HPD.Agent.SettingsMember.Map<{self}, {m.ItemTypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {bit}, {get}, {set}, {clear}, {isSet}, {m.Codec})"; break;
                case Kind.ObjectMap:
                    call = $"global::HPD.Agent.SettingsMember.ObjectMap<{self}>(\"{m.Camel}\", \"{m.Name}\", {run}, {bit}, {get}, {set}, {clear}, {isSet})"; break;
                case Kind.List:
                    call = $"global::HPD.Agent.SettingsMember.List<{self}, {m.ItemTypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {combine}, {bit}, {get}, {set}, {clear}, {isSet}, {m.Codec})"; break;
                case Kind.Enum:
                    call = $"global::HPD.Agent.SettingsMember.Enum<{self}, {m.TypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {combine}, {bit}, {get}, {set}, {clear}, {isSet})"; break;
                default:
                    if (m.Run && m.Combine == 3)
                    {
                        call = $"global::HPD.Agent.SettingsMember.Limit<{self}, {m.TypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {bit}, {get}, {set}, {clear}, {isSet}, {m.Codec}, {m.LimitRule})"; break;
                    }
                    call = $"global::HPD.Agent.SettingsMember.Value<{self}, {m.TypeText}>(\"{m.Camel}\", \"{m.Name}\", {run}, {bit}, {(m.Nullable ? "true" : "false")}, {get}, {set}, {clear}, {isSet}, {m.Codec})"; break;
            }
            sb.AppendLine($"        {call}{(m.CodeOnly ? ".OnlyInCode()" : "")},");
        }
        sb.AppendLine("    };");
        sb.AppendLine("}");
        if (ns is not null) sb.AppendLine("}");
        return sb.ToString();
    }
}
