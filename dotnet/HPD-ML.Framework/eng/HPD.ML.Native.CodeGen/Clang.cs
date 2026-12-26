using ClangSharp.Interop;

namespace HPD.ML.Native.CodeGen;

/// <summary>Reading a header with libclang. Only the headers in Stubs stand in for the system's.</summary>
internal static class Clang
{
    public static string[] Arguments(string target, string stubs, string include) =>
        ["--target=" + target, "--language=c", "--std=c17", "-nostdinc", "-isystem", stubs, "-I", include, "-Wno-pragma-once-outside-header"];

    /// <summary>Parses a file, or the text given for it, and fails on any error in it.</summary>
    public static CXTranslationUnit Parse(CXIndex index, string file, string[] arguments, string? text = null)
    {
        using var unsaved = text is null ? default : CXUnsavedFile.Create(file, text);
        ReadOnlySpan<CXUnsavedFile> files = text is null ? [] : [unsaved];
        var error = CXTranslationUnit.TryParse(index, file, arguments, files,
            CXTranslationUnit_Flags.CXTranslationUnit_DetailedPreprocessingRecord, out var unit);
        if (error != CXErrorCode.CXError_Success) throw new CodeGenException($"Clang could not read {file}: {error}.");

        var errors = new List<string>();
        for (uint i = 0; i < unit.NumDiagnostics; i++)
        {
            using var diagnostic = unit.GetDiagnostic(i);
            if (diagnostic.Severity >= CXDiagnosticSeverity.CXDiagnostic_Error)
                errors.Add(diagnostic.Format(CXDiagnostic.DefaultDisplayOptions).ToString());
        }
        return errors.Count == 0 ? unit : throw new CodeGenException($"Clang found errors:\n{string.Join('\n', errors)}");
    }

    /// <summary>Every declaration in the unit, however deep.</summary>
    public static unsafe List<CXCursor> Declarations(CXTranslationUnit unit)
    {
        var found = new List<CXCursor>();
        unit.Cursor.VisitChildren((cursor, _, _) =>
        {
            found.Add(cursor);
            return CXChildVisitResult.CXChildVisit_Recurse;
        }, default);
        return found;
    }
}
