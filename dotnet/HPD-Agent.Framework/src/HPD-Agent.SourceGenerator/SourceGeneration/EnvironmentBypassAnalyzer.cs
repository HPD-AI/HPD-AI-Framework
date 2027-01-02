using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

/// <summary>
/// Warns when a harness that says it uses the environment opens files or starts programs on the computer of the application instead.
/// It looks at a class with the attribute, its own or a base class's, and at the types inside it. What a harness calls elsewhere is not followed.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EnvironmentBypassAnalyzer : DiagnosticAnalyzer
{
    private const string Attribute = "HPD.Agent.UsesEnvironmentAttribute";
    private const string AnythingElse = "context.Environment.Files";
    private const string Appending = "context.Environment.EditTextAsync, or WriteTextAsync when the file is not there";

    private static readonly DiagnosticDescriptor Rule = new(
        "HPDENV001",
        "A harness goes past its environment",
        "'{0}' works on the computer of the application, and not where the agent works. Use {1}.",
        "HPD.Agent.Environment",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The agent may work in a container, in a virtual machine or in a sandbox. context.Environment is where it works, with the rights it has. " +
                     "When the harness means the computer of the application, such as for a file of its own, suppress the warning there and say why.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName(Attribute) is not { } attribute)
                return;
            start.RegisterOperationAction(
                operation => Analyze(operation, attribute),
                OperationKind.Invocation, OperationKind.MethodReference, OperationKind.ObjectCreation);
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol attribute)
    {
        var method = context.Operation switch
        {
            IInvocationOperation call => call.TargetMethod,
            IMethodReferenceOperation reference => reference.Method,
            IObjectCreationOperation creation => creation.Constructor,
            _ => null
        };
        if (method is null || Instead(method) is not { } instead || !IsInHarness(context.ContainingSymbol, attribute))
            return;

        var type = method.ContainingType.Name;
        var name = method.MethodKind == MethodKind.Constructor ? $"new {type}" : $"{type}.{method.Name}";
        context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), name, instead));
    }

    /// <summary>What does the same in the environment, or null when the method does not reach a file or a program by itself.</summary>
    private static string? Instead(IMethodSymbol method) => method.ContainingType?.ToDisplayString() switch
    {
        "System.Diagnostics.Process" when method.Name == "Start" => "context.Environment.RunAsync or StartAsync",
        "System.IO.File" => method.Name switch
        {
            "ReadAllText" or "ReadAllTextAsync" or "ReadAllLines" or "ReadAllLinesAsync" or "ReadLines" or "ReadLinesAsync" or "OpenText"
                => "context.Environment.ReadTextAsync",
            "WriteAllText" or "WriteAllTextAsync" or "WriteAllLines" or "WriteAllLinesAsync" or "CreateText"
                => "context.Environment.WriteTextAsync",
            "AppendAllText" or "AppendAllTextAsync" or "AppendAllLines" or "AppendAllLinesAsync" or "AppendText"
                => Appending,
            _ => AnythingElse
        },
        "System.IO.Directory" => method.Name switch
        {
            "GetFiles" or "GetDirectories" or "GetFileSystemEntries" or "EnumerateFiles" or "EnumerateDirectories" or "EnumerateFileSystemEntries"
                => "context.Environment.ListAsync",
            _ => AnythingElse
        },
        "System.IO.FileInfo" or "System.IO.DirectoryInfo" when method.MethodKind == MethodKind.Constructor => AnythingElse,
        "System.IO.FileStream" when OpensAPath(method) => AnythingElse,
        "System.IO.StreamReader" when OpensAPath(method) => "context.Environment.ReadTextAsync",
        "System.IO.StreamWriter" when OpensAPath(method) => method.Parameters.Length == 1 ? "context.Environment.WriteTextAsync" : AnythingElse,
        _ => null
    };

    private static bool OpensAPath(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Constructor && method.Parameters.FirstOrDefault()?.Type.SpecialType == SpecialType.System_String;

    private static bool IsInHarness(ISymbol symbol, INamedTypeSymbol attribute)
    {
        for (var outer = symbol as INamedTypeSymbol ?? symbol.ContainingType; outer is not null; outer = outer.ContainingType)
            for (var type = outer; type is not null; type = type.BaseType)
                if (type.GetAttributes().Any(data => SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute)))
                    return true;
        return false;
    }
}
