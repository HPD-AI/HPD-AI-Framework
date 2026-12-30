using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// Completes each method with [Operation]: it declares the operation from the methods named after it, and refuses here,
/// while the code is written, what would only fail when it runs.
/// </summary>
[Generator]
public sealed class OperationGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var found = context.SyntaxProvider
            .ForAttributeWithMetadataName($"{KnownTypes.Library}.OperationAttribute", (node, _) => node is MethodDeclarationSyntax, Read)
            .WithTrackingName("Operations");
        context.RegisterSourceOutput(found, (output, operation) =>
        {
            foreach (var problem in operation.Problems)
                output.ReportDiagnostic(problem.ToDiagnostic());
            if (operation.Code is { } code)
                output.AddSource(operation.File, code);
        });
    }

    private sealed record Made(string File, string? Code, Many<Problem> Problems);

    private static Made Read(GeneratorAttributeSyntaxContext context, CancellationToken cancel)
    {
        var method = (IMethodSymbol)context.TargetSymbol;
        var type = method.ContainingType;
        var attribute = context.Attributes[0];
        var place = method.Locations[0];
        var problems = new List<Problem>();
        Made Refused() => new("", null, new([.. problems]));
        void Wrong(DiagnosticDescriptor rule, params string[] arguments) => problems.Add(Problem.At(place, rule, arguments));

        string shape = attribute.ConstructorArguments.FirstOrDefault().Value as string ?? "";
        string adds = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Adds").Value.Value as string ?? "";
        bool noGradient = attribute.NamedArguments.FirstOrDefault(a => a.Key == "NoGradient").Value.Value is true;
        string threads = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Threads").Value.Value as string ?? "";
        int group = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Group").Value.Value as int? ?? 256;

        bool translate = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Gpu").Value.Value is true;

        // The same rules as the library has for a shape.
        var sides = shape.Split(new[] { "->" }, StringSplitOptions.None);
        string[] inputs = sides.Length == 2 ? sides[0].Split(',').Select(x => x.Trim()).ToArray() : new string[0];
        string result = sides.Length == 2 ? sides[1].Trim() : "";
        string? why =
            inputs.Length is < 1 or > 4 || result.Length == 0 || inputs.Any(x => x.Length == 0)
                ? "needs one to four inputs and an output, each with at least one axis. Write it like \"rk, kn -> rn\"."
            : inputs.Concat(new[] { result }).Any(x => !x.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z') || x.Distinct().Count() != x.Length)
                ? "needs a different letter for each axis of an input or the output."
            : result.Any(c => !inputs.Any(x => x.IndexOf(c) >= 0))
                ? "has a letter in the output that no input gives a size to."
            : adds.Any(c => result.IndexOf(c) >= 0 || !inputs.Any(x => x.IndexOf(c) >= 0))
                ? $"cannot have Adds = \"{adds}\": those are axes of an input that the output does not have."
            : null;
        if (why is not null)
        {
            Wrong(Errors.BadShape, shape, why);
            return Refused();
        }

        var tensor = context.SemanticModel.Compilation.GetTypeByMetadataName($"{KnownTypes.Library}.Tensor")!;
        bool IsTensor(ITypeSymbol t) => SymbolEqualityComparer.Default.Equals(t.WithNullableAnnotation(NullableAnnotation.None), tensor);
        var syntax = (MethodDeclarationSyntax)context.TargetNode;

        var owners = new List<INamedTypeSymbol>();
        for (var t = type; t is not null; t = t.ContainingType)
            owners.Add(t);
        bool partialOwners = owners.All(t => !t.IsGenericType && t.DeclaringSyntaxReferences.Any(r
            => r.GetSyntax(cancel) is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword)));
        if (!method.IsStatic || !syntax.Modifiers.Any(SyntaxKind.PartialKeyword) || method.IsGenericMethod || !IsTensor(method.ReturnType)
            || method.Parameters.Length != inputs.Length || method.Parameters.Any(p => !IsTensor(p.Type) || p.RefKind != RefKind.None) || !partialOwners)
        {
            Wrong(Errors.BadMethod, method.Name);
            return Refused();
        }

        string name = method.Name;
        string[] given = method.Parameters.Select(p => p.Name).ToArray();
        string axes = new(string.Concat(inputs).Distinct().ToArray());

        // The processor code: the inputs, the output, and the sizes it asks for.
        string spans = string.Join(", ", given.Select(p => $"ReadOnlySpan<float> {p}")) + ", Span<float> result";
        var cpu = type.GetMembers(name + "Cpu").OfType<IMethodSymbol>().SingleOrDefault();
        bool Span(IParameterSymbol p, string kind) => p.RefKind == RefKind.None
            && p.Type is INamedTypeSymbol { Name: var n, TypeArguments.Length: 1 } s && n == kind && s.TypeArguments[0].SpecialType == SpecialType.System_Single;
        bool fits = cpu is { IsStatic: true, ReturnsVoid: true, IsGenericMethod: false } && cpu.Parameters.Length > inputs.Length
            && cpu.Parameters.Take(inputs.Length).All(p => Span(p, "ReadOnlySpan")) && Span(cpu.Parameters[inputs.Length], "Span");
        var sizes = fits ? cpu!.Parameters.Skip(inputs.Length + 1).ToArray() : new IParameterSymbol[0];
        var unknown = sizes.FirstOrDefault(p => p.Type.SpecialType != SpecialType.System_Int32 || p.Name.Length != 1 || axes.IndexOf(p.Name[0]) < 0);
        if (!fits || unknown is not null)
            Wrong(Errors.BadCpu, name, spans + ", then an int for each size it needs", unknown is null ? ""
                : $": '{unknown.Name}' is not an int named after an axis of the shape");

        // The gradient: the inputs, the output and the gradient for it give one for each input.
        var gradient = type.GetMembers(name + "Gradient").OfType<IMethodSymbol>().SingleOrDefault();
        if (!noGradient)
        {
            bool right = gradient is { IsStatic: true, IsGenericMethod: false } && gradient.Parameters.Length == inputs.Length + 2
                && gradient.Parameters.All(p => IsTensor(p.Type) && p.RefKind == RefKind.None)
                && (inputs.Length == 1
                    ? IsTensor(gradient.ReturnType)
                    : gradient.ReturnType is INamedTypeSymbol { IsTupleType: true } tuple && tuple.TupleElements.Length == inputs.Length
                      && tuple.TupleElements.All(e => IsTensor(e.Type)));
            if (!right)
                Wrong(Errors.BadGradient, name,
                    inputs.Length == 1 ? "Tensor?" : "(" + string.Join(", ", inputs.Select(_ => "Tensor?")) + ")",
                    string.Join(", ", given.Select(p => $"Tensor {p}")) + ", Tensor output, Tensor gradient");
        }
        // The GPU code: a constant for each kind of GPU beside the method, and how many threads it runs on.
        var written = new List<(string Parameter, string Constant)>();
        foreach (var (parameter, suffix) in new[] { ("cuda", "Cuda"), ("metal", "Metal") })
        {
            if (type.GetMembers(name + suffix).OfType<IFieldSymbol>().SingleOrDefault() is not { } constant)
                continue;
            if (constant is { IsConst: true, Type.SpecialType: SpecialType.System_String })
                written.Add((parameter, name + suffix));
            else
                Wrong(Errors.BadGpuCode, name, $"'{name + suffix}' must be a 'const string'");
        }
        if (written.Count > 0 && (threads.Length == 0 || threads.Any(c => axes.IndexOf(c) < 0)))
            Wrong(Errors.BadGpuCode, name, "say with Threads = \"...\" which axes of the shape give the number of threads");
        else if (written.Count == 0 && threads.Length > 0 && problems.Count == 0)
            Wrong(Errors.BadGpuCode, name, $"Threads is given, but there is no 'const string {name}Cuda' or '{name}Metal'");
        else if (group is < 1 or > 1024)
            Wrong(Errors.BadGpuCode, name, "a Group has from 1 to 1024 threads");
        if (problems.Count > 0)
            return Refused();

        string code = string.Concat(written.Select(c =>
            $",\n        {c.Parameter}: new({SymbolText.Escape(c.Constant)}, {SymbolDisplay.FormatLiteral(threads, true)}) {{ Group = {group} }}"));
        // For a GPU that no code was written for, the processor code is translated.
        if (translate && written.Count < 2)
        {
            var body = cpu!.DeclaringSyntaxReferences[0].GetSyntax(cancel) as MethodDeclarationSyntax;
            var model = context.SemanticModel.Compilation.GetSemanticModel(body!.SyntaxTree);
            var translated = GpuTranslation.Of(body, model, cpu, inputs, result, name, problems);
            if (translated is null)
                return Refused();
            string start = SymbolDisplay.FormatLiteral(translated.Threads, true);
            if (written.All(c => c.Parameter != "cuda"))
                code += $",\n        cuda: new({SymbolDisplay.FormatLiteral(translated.Cuda, true)}, {start}) {{ Group = {group} }}";
            if (written.All(c => c.Parameter != "metal"))
                code += $",\n        metal: new({SymbolDisplay.FormatLiteral(translated.Metal, true)}, {start}) " +
                    $"{{ Group = {group}, Header = {SymbolDisplay.FormatLiteral(translated.MetalHeader, true)} }}";
        }
        return new(FileName(type, name), Write(method, owners, shape, adds, noGradient, inputs.Length, sizes, code), new(new Problem[0]));
    }

    private static string FileName(INamedTypeSymbol type, string method)
    {
        string full = SymbolText.WhenRunning(type) + "." + method;
        return $"{type.Name}.{method}.{full.Aggregate(2166136261u, (hash, c) => unchecked((hash ^ c) * 16777619)):x8}.g.cs";
    }

    private static string Write(
        IMethodSymbol method, List<INamedTypeSymbol> owners, string shape, string adds, bool noGradient, int inputs, IParameterSymbol[] sizes,
        string gpu)
    {
        string name = method.Name, escaped = SymbolText.Escape(name);
        const string library = "global::" + KnownTypes.Library;
        var code = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
        if (!method.ContainingNamespace.IsGlobalNamespace)
            code.Append($"namespace {SymbolText.Of(method.ContainingNamespace)};\n");
        foreach (var owner in Enumerable.Reverse(owners))
        {
            string kind = owner.IsRecord ? owner.IsValueType ? "record struct" : "record" : owner.TypeKind == TypeKind.Struct ? "struct"
                : owner.TypeKind == TypeKind.Interface ? "interface" : "class";
            code.Append($"partial {kind} {SymbolText.Escape(owner.Name)}\n{{\n");
        }

        string cpu = string.Join(", ", Enumerable.Range(0, inputs).Select(i => $"call.Input({i})").Concat(new[] { "call.Output" })
            .Concat(sizes.Select(p => $"call.Size('{p.Name}')")));
        string rule = $"{library}.TensorOperation.NoGradient";
        if (!noGradient)
        {
            string call = $"{escaped}Gradient({string.Join(", ", Enumerable.Range(0, inputs).Select(i => $"x[{i}]"))}, output, gradient)";
            rule = inputs == 1
                ? $"static (x, output, gradient) => new {library}.Tensor?[] {{ {call} }}"
                : $"static (x, output, gradient) =>\n        {{\n            var found = {call};\n            return new {library}.Tensor?[] {{ " +
                  $"{string.Join(", ", Enumerable.Range(1, inputs).Select(i => $"found.Item{i}"))} }};\n        }}";
        }

        string access = method.DeclaredAccessibility switch
        {
            Accessibility.Public => "public", Accessibility.Internal => "internal", Accessibility.Protected => "protected",
            Accessibility.ProtectedOrInternal => "protected internal", Accessibility.ProtectedAndInternal => "private protected", _ => "private"
        };
        var syntax = (MethodDeclarationSyntax)method.DeclaringSyntaxReferences[0].GetSyntax();
        // Only the modifiers that were written may be written again.
        string written = string.Join(" ", syntax.Modifiers.Select(m => m.Text));
        string parameters = string.Join(", ", method.Parameters.Select(p => $"{library}.Tensor {SymbolText.Escape(p.Name)}"));
        code.Append($@"    /// <summary>The declaration of <c>{name}</c>, such as to check it.</summary>
    {access} static {library}.TensorOperation {name}Operation {{ get; }} = new(
        ""{name}"", {SymbolDisplay.FormatLiteral(shape, true)},
        static (in {library}.OperationCall call) => {escaped}Cpu({cpu}),
        {rule},
        adds: {SymbolDisplay.FormatLiteral(adds, true)}{gpu});

    {written} {library}.Tensor {escaped}({parameters})
        => {name}Operation.Apply({string.Join(", ", method.Parameters.Select(p => SymbolText.Escape(p.Name)))});
");
        foreach (var _ in owners)
            code.Append("}\n");
        return code.ToString();
    }
}
