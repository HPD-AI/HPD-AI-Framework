using HPD.ML.Native.CodeGen;

const string Usage = """
    Usage: HPD.ML.Native.CodeGen [--root <HPD-ML.Framework folder>] [--verify | --check-mkl <Intel include folder>]
      (no option)   write the generated files from the pinned headers
      --verify      change nothing; fail if a generated file differs from what would be written
      --check-mkl   compare our MKL declarations with Intel's own headers
    """;

string? root = null, intel = null;
var verify = false;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--verify") verify = true;
    else if (args[i] == "--root" && i + 1 < args.Length) root = args[++i];
    else if (args[i] == "--check-mkl" && i + 1 < args.Length) intel = args[++i];
    else { Console.Error.WriteLine(Usage); return 2; }
}

try
{
    var tool = new Tool(root ?? Tool.FindRoot(Environment.CurrentDirectory));
    if (intel is not null) tool.CheckMkl(intel);
    else if (verify) tool.Verify();
    else tool.Write();
    return 0;
}
catch (CodeGenException e)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 1;
}
