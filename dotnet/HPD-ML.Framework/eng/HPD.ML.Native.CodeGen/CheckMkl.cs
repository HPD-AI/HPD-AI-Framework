using System.Text;
using ClangSharp.Interop;

namespace HPD.ML.Native.CodeGen;

internal sealed partial class Tool
{
    /// <summary>
    /// Has Clang read our MKL declarations after Intel's: a function declared another way is then an error, a function
    /// Intel does not declare is found by name, each enum value of ours is asserted and each struct compared by field.
    /// </summary>
    public void CheckMkl(string intel)
    {
        Pins.Read(Headers);
        var ours = Path.Combine(Headers, "mkl", "hpd_mkl.h");
        var library = Library.All.Single(l => l.Name == "Mkl");
        var asserts = new StringBuilder();
        var functions = new List<string>();
        Dictionary<string, string> structs;
        using var index = CXIndex.Create();
        using (var unit = Clang.Parse(index, ours, Clang.Arguments(library.Target, Stubs, Path.Combine(Headers, "mkl"))))
        {
            foreach (var cursor in Clang.Declarations(unit).Where(c => c.Location.IsFromMainFile))
            {
                var name = cursor.Spelling.ToString();
                if (cursor.Kind == CXCursorKind.CXCursor_FunctionDecl) functions.Add(name);
                else if (cursor.Kind == CXCursorKind.CXCursor_EnumConstantDecl)
                    asserts.Append($"_Static_assert({name} == {cursor.EnumConstantDeclValue}, \"{name}\");\n");
            }
            structs = Structs(unit);
        }

        var text = $"""
            #include "mkl_cblas.h"
            #include "mkl_service.h"
            #define HPD_MKL_AFTER_INTEL
            #include "{ours.Replace('\\', '/')}"
            {asserts}
            """;
        var arguments = Clang.Arguments(library.Target, Stubs, Path.GetFullPath(intel));
        using var both = Clang.Parse(index, Path.Combine(Path.GetFullPath(intel), "hpd_check.c"), arguments, text);
        var declared = Clang.Declarations(both).Where(c => c.Kind == CXCursorKind.CXCursor_FunctionDecl)
                            .GroupBy(c => c.Spelling.ToString()).ToDictionary(g => g.Key, g => g.Count());
        var alone = functions.Where(f => declared.GetValueOrDefault(f) < 2).ToList();
        if (alone.Count > 0)
            throw new CodeGenException($"Intel's headers do not declare: {string.Join(", ", alone)}.");
        var theirs = Structs(both);
        foreach (var (name, fields) in structs)
            if (theirs.GetValueOrDefault(name) != fields)
                throw new CodeGenException($"Our {name} is not Intel's. Ours: {fields}. Intel's: {theirs.GetValueOrDefault(name)}.");
        Console.WriteLine($"{functions.Count} functions agree with Intel's headers.");
    }

    /// <summary>Every typedef of a struct in the unit: its size and, for each field, type, name and offset.</summary>
    private static Dictionary<string, string> Structs(CXTranslationUnit unit)
    {
        var declarations = Clang.Declarations(unit);
        var structs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cursor in declarations.Where(c => c.Kind == CXCursorKind.CXCursor_TypedefDecl))
        {
            var type = cursor.TypedefDeclUnderlyingType.CanonicalType;
            if (type.kind != CXTypeKind.CXType_Record) continue;
            var fields = declarations.Where(c => c.Kind == CXCursorKind.CXCursor_FieldDecl && c.SemanticParent == type.Declaration)
                                     .Select(f => $"{f.Type.CanonicalType.Spelling} {f.Spelling} at {f.OffsetOfField / 8}").Distinct();
            structs[cursor.Spelling.ToString()] = $"{type.SizeOf} bytes: {string.Join("; ", fields)}";
        }
        return structs;
    }
}
