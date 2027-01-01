using Microsoft.CodeAnalysis;

namespace HPD.ML.DataSources.SourceGenerator;

/// <summary>Every message the build can give about [Columns]. The README lists them too.</summary>
internal static class Errors
{
    public static readonly DiagnosticDescriptor NotPartial = Make("HPDDS001", DiagnosticSeverity.Error,
        "Write 'partial class {0}', so that the build can add the columns to it. A 'file' class cannot have them.");
    public static readonly DiagnosticDescriptor NoFile = Make("HPDDS002", DiagnosticSeverity.Error,
        "There is no file '{0}'. The path starts at the folder of the project. If the file does not belong with the code, because it is large or private, add a copy that has only its first line, and name that one here.");
    public static readonly DiagnosticDescriptor CannotRead = Make("HPDDS003", DiagnosticSeverity.Error,
        "The names of the columns cannot be read from '{0}': {1}");
    public static readonly DiagnosticDescriptor LikeTheClass = Make("HPDDS004", DiagnosticSeverity.Error,
        "The file has a column '{0}', and in C# nothing in a class can be called like the class. Give the class another name.");
    public static readonly DiagnosticDescriptor SameName = Make("HPDDS005", DiagnosticSeverity.Warning,
        "The columns {0} would all be called '{1}' in C#, so none of them is here. Write them in the class yourself, as in 'public static ColumnName {1} {{ get; }} = new(\"...\");'.");
    public static readonly DiagnosticDescriptor OtherSeparator = Make("HPDDS006", DiagnosticSeverity.Warning,
        "'{0}' has only one column, '{1}'. If these are several, say what is between them, as in [Columns(\"{0}\", Separator = '{2}')].");

    public static readonly DiagnosticDescriptor NoColumn = Make("HPDDS007", DiagnosticSeverity.Error,
        "There is no column for the property '{0}' in '{1}'. A property is called as its column is in C#; the columns are: {2}.");

    private static DiagnosticDescriptor Make(string id, DiagnosticSeverity severity, string text)
        => new(id, "The columns of a CSV file", text, "HPD.ML", severity, true);
}
