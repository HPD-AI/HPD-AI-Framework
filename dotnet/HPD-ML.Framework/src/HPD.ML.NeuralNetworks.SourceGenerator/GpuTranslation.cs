using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// The processor code of an operation, written again in CUDA and in Metal. It takes one shape of code, a loop whose turns
/// are independent: each turn becomes a thread, and may write only the number of the output that has its own place. What is
/// not in its list it refuses, on the line that has it, so that it never writes code that means something else.
/// </summary>
internal sealed class GpuTranslation
{
    internal sealed record Translated(string Cuda, string Metal, string MetalHeader, string Threads);

    private sealed class Refusal(SyntaxNode place, string why) : Exception(why)
    {
        public SyntaxNode Place => place;
    }

    private readonly SemanticModel _model;
    private readonly bool _metal;
    private readonly IParameterSymbol[] _inputs;
    private readonly IParameterSymbol _result;
    private readonly string[] _inputAxes;
    private readonly string _resultAxes;
    // The locals before the loop, which no thread may change, and those inside it, which are each thread's own.
    private readonly Dictionary<ISymbol, ExpressionSyntax> _before = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> _own = new(SymbolEqualityComparer.Default);
    private readonly SortedDictionary<string, string> _helpers = new(StringComparer.Ordinal);
    private readonly StringBuilder _code = new();
    private ISymbol? _index;
    private int _depth = 1, _loops;

    private GpuTranslation(SemanticModel model, bool metal, IMethodSymbol cpu, string[] inputAxes, string resultAxes)
    {
        (_model, _metal, _inputAxes, _resultAxes) = (model, metal, inputAxes, resultAxes);
        _inputs = cpu.Parameters.Take(inputAxes.Length).ToArray();
        _result = cpu.Parameters[inputAxes.Length];
    }

    public static Translated? Of(
        MethodDeclarationSyntax syntax, SemanticModel model, IMethodSymbol cpu, string[] inputAxes, string resultAxes,
        string method, List<Problem> problems)
    {
        try
        {
            var cuda = new GpuTranslation(model, false, cpu, inputAxes, resultAxes);
            var metal = new GpuTranslation(model, true, cpu, inputAxes, resultAxes);
            var (inCuda, threads) = cuda.Write(syntax);
            var (inMetal, _) = metal.Write(syntax);
            return new(inCuda, inMetal, string.Concat(metal._helpers.Values), threads);
        }
        catch (Refusal refused)
        {
            problems.Add(Problem.At(refused.Place.GetLocation(), Errors.CannotTranslate, method, refused.Message));
            return null;
        }
    }

    private (string Code, string Threads) Write(MethodDeclarationSyntax syntax)
    {
        const string shapeOfCode = "its body is local values and then one 'for (int i = 0; i < ...; i++)' over the output";
        if (syntax.Body is not { Statements: var statements } || statements.Count == 0 || statements.Last() is not ForStatementSyntax loop)
            throw new Refusal(syntax.Identifier.Parent!, shapeOfCode);
        foreach (var statement in statements.Take(statements.Count - 1))
        {
            if (statement is not LocalDeclarationStatementSyntax local)
                throw new Refusal(statement, shapeOfCode);
            foreach (var one in local.Declaration.Variables)
                _before[_model.GetDeclaredSymbol(one)!] = one.Initializer?.Value ?? throw new Refusal(one, "give the value where it is declared");
            Declaration(local.Declaration);
        }

        if (loop.Declaration is not { Variables: { Count: 1 } variables } || loop.Initializers.Count > 0
            || variables[0].Initializer?.Value is not { } start || _model.GetConstantValue(start).Value is not 0
            || _model.GetDeclaredSymbol(variables[0]) is not ILocalSymbol { Type.SpecialType: SpecialType.System_Int32 } index
            || loop.Condition is not BinaryExpressionSyntax condition || !condition.IsKind(SyntaxKind.LessThanExpression)
            || !Is(condition.Left, index) || loop.Incrementors.Count != 1 || !IsStep(loop.Incrementors[0], index))
            throw new Refusal(loop, "the loop over the output is 'for (int i = 0; i < ...; i++)'");
        string threads = Axes(condition.Right) ?? throw new Refusal(condition.Right,
            "the loop goes up to the length of the output or of an input, a size, or a product of sizes");
        _index = index;
        string bound = Value(condition.Right);
        string name = "u_" + index.Name;
        var first = new StringBuilder();
        first.Append(_metal
            ? $"    int {name} = int(thread_position_in_grid.x);\n"
            : $"    int {name} = blockIdx.x * blockDim.x + threadIdx.x;\n");
        // Metal starts the threads that are asked for; CUDA starts whole groups.
        if (!_metal)
            first.Append($"    if ({name} >= {bound}) return;\n");

        string before = _code.ToString();
        _code.Clear();
        if (loop.Statement is BlockSyntax block)
            foreach (var statement in block.Statements)
                Statement(statement);
        else
            Statement(loop.Statement);

        var text = new StringBuilder();
        string axes = new(string.Concat(_inputAxes).Distinct().ToArray());
        if (_metal)
        {
            // 'auto' keeps the address space, which MLX chooses by the size of an input.
            for (int i = 0; i < _inputs.Length; i++)
                text.Append($"    auto u_{_inputs[i].Name} = input{i};\n");
            text.Append($"    auto u_{_result.Name} = output;\n");
            foreach (char axis in axes)
                text.Append($"    const int n_{axis} = {axis};\n");
        }
        else
        {
            foreach (var helper in _helpers.Values)
                text.Append(helper);
            var parameters = _inputs.Select(p => $"const float* u_{p.Name}").Concat(new[] { $"float* u_{_result.Name}" })
                .Concat(axes.Select(a => $"int n_{a}"));
            text.Append($"extern \"C\" __global__ void kernel({string.Join(", ", parameters)})\n{{\n");
        }
        // The sizes that the method asks for by the names of their axes.
        foreach (var size in Sizes(syntax))
            text.Append($"    const int u_{size} = n_{size};\n");
        text.Append(before).Append(first).Append(_code);
        if (!_metal)
            text.Append("}\n");
        return (text.ToString(), threads);
    }

    private IEnumerable<string> Sizes(MethodDeclarationSyntax syntax)
        => ((IMethodSymbol)_model.GetDeclaredSymbol(syntax)!).Parameters.Skip(_inputs.Length + 1).Select(p => p.Name);

    private bool Is(ExpressionSyntax e, ISymbol symbol) => SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(e).Symbol, symbol);

    private bool IsStep(ExpressionSyntax e, ISymbol index) => e switch
    {
        PostfixUnaryExpressionSyntax p => p.IsKind(SyntaxKind.PostIncrementExpression) && Is(p.Operand, index),
        PrefixUnaryExpressionSyntax p => p.IsKind(SyntaxKind.PreIncrementExpression) && Is(p.Operand, index),
        _ => false
    };

    /// <summary>The axes whose sizes multiply to this count, or null if it is not such a product.</summary>
    private string? Axes(ExpressionSyntax e)
    {
        if (e is ParenthesizedExpressionSyntax inner)
            return Axes(inner.Expression);
        if (e is BinaryExpressionSyntax b && b.IsKind(SyntaxKind.MultiplyExpression))
            return Axes(b.Left) is { } left && Axes(b.Right) is { } right ? left + right : null;
        if (e is MemberAccessExpressionSyntax { Name.Identifier.Text: "Length" } length)
            return SpanAxes(_model.GetSymbolInfo(length.Expression).Symbol) is { Length: > 0 } of ? of : null;
        var symbol = _model.GetSymbolInfo(e).Symbol;
        if (symbol is IParameterSymbol { Type.SpecialType: SpecialType.System_Int32 } size)
            return size.Name;
        return symbol is not null && _before.TryGetValue(symbol, out var value) ? Axes(value) : null;
    }

    private string? SpanAxes(ISymbol? symbol)
    {
        for (int i = 0; i < _inputs.Length; i++)
            if (SymbolEqualityComparer.Default.Equals(symbol, _inputs[i]))
                return _inputAxes[i];
        return SymbolEqualityComparer.Default.Equals(symbol, _result) ? _resultAxes : null;
    }

    private void Line(string text) => _code.Append(' ', _depth * 4).Append(text).Append('\n');

    private void Block(StatementSyntax statement)
    {
        Line("{");
        _depth++;
        if (statement is BlockSyntax block)
            foreach (var one in block.Statements)
                Statement(one);
        else
            Statement(statement);
        _depth--;
        Line("}");
    }

    private void Statement(StatementSyntax statement)
    {
        switch (statement)
        {
            case BlockSyntax block:
                Block(block);
                break;
            case EmptyStatementSyntax:
                break;
            case LocalDeclarationStatementSyntax local:
                Declaration(local.Declaration);
                break;
            case ExpressionStatementSyntax expression:
                Line(Change(expression.Expression) + ";");
                break;
            case IfStatementSyntax branch:
                Line($"if ({Value(branch.Condition)})");
                Block(branch.Statement);
                if (branch.Else is { } otherwise)
                {
                    Line("else");
                    Block(otherwise.Statement);
                }
                break;
            case ForStatementSyntax loop:
                Inner(loop);
                break;
            // Leaving a turn of the loop over the output is leaving the thread.
            case ContinueStatementSyntax:
                Line(_loops == 0 ? "return;" : "continue;");
                break;
            case BreakStatementSyntax when _loops > 0:
                Line("break;");
                break;
            case BreakStatementSyntax:
                throw new Refusal(statement, "'break' cannot stop the loop over the output, whose turns are independent");
            default:
                throw new Refusal(statement, "only local values, assignments, 'if', 'for', 'continue' and 'break' are translated");
        }
    }

    private void Inner(ForStatementSyntax loop)
    {
        Line("{");
        _depth++;
        if (loop.Declaration is { } declared)
            Declaration(declared);
        string start = string.Join(", ", loop.Initializers.Select(Change));
        string condition = loop.Condition is { } c ? Value(c) : "";
        string steps = string.Join(", ", loop.Incrementors.Select(Change));
        Line($"for ({start}; {condition}; {steps})");
        _loops++;
        Block(loop.Statement);
        _loops--;
        _depth--;
        Line("}");
    }

    private void Declaration(VariableDeclarationSyntax declaration)
    {
        foreach (var one in declaration.Variables)
        {
            var symbol = (ILocalSymbol)_model.GetDeclaredSymbol(one)!;
            if (symbol.RefKind != RefKind.None)
                throw new Refusal(one, "a reference is not translated");
            string type = Type(symbol.Type, one);
            if (one.Initializer is not { } initial)
                throw new Refusal(one, "give the value where it is declared");
            Line($"{type} u_{symbol.Name} = {Value(initial.Value)};");
            _own.Add(symbol);
        }
    }

    private static string Type(ITypeSymbol? type, SyntaxNode place) => type?.SpecialType switch
    {
        SpecialType.System_Single => "float",
        SpecialType.System_Int32 => "int",
        SpecialType.System_Boolean => "bool",
        _ => throw new Refusal(place, $"a GPU kernel has float, int and bool, not {type?.ToDisplayString() ?? "this"}")
    };

    /// <summary>An assignment or a step, which may change a value of the thread or the thread's own number of the output.</summary>
    private string Change(ExpressionSyntax e)
    {
        switch (e)
        {
            case AssignmentExpressionSyntax a:
                string sign = a.OperatorToken.Text;
                if (sign is not ("=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or "<<=" or ">>="))
                    throw new Refusal(a, $"'{sign}' is not translated");
                if (sign == "%=")
                    Whole(a.Left);
                return $"{Target(a.Left)} {sign} {Value(a.Right)}";
            case PostfixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PostIncrementExpression) || p.IsKind(SyntaxKind.PostDecrementExpression):
                return Target(p.Operand) + p.OperatorToken.Text;
            case PrefixUnaryExpressionSyntax p when p.IsKind(SyntaxKind.PreIncrementExpression) || p.IsKind(SyntaxKind.PreDecrementExpression):
                return p.OperatorToken.Text + Target(p.Operand);
            default:
                throw new Refusal(e, "only assignments and steps may stand alone");
        }
    }

    private string Target(ExpressionSyntax e)
    {
        if (e is ElementAccessExpressionSyntax element)
        {
            if (!Is(element.Expression, _result) || element.ArgumentList.Arguments is not { Count: 1 } a || !Is(a[0].Expression, _index!))
                throw new Refusal(e, $"a turn of the loop may write only {_result.Name}[{_index?.Name ?? "i"}], its own number of the output");
            return $"u_{_result.Name}[u_{_index!.Name}]";
        }
        var symbol = _model.GetSymbolInfo(e).Symbol;
        if (symbol is null || !_own.Contains(symbol) || _before.ContainsKey(symbol))
            throw new Refusal(e, "the turns are independent: only a value declared inside the loop may be changed");
        return "u_" + symbol.Name;
    }

    private void Whole(ExpressionSyntax e)
    {
        if (_model.GetTypeInfo(e).Type?.SpecialType != SpecialType.System_Int32)
            throw new Refusal(e, "'%' is translated for whole numbers only");
    }

    private string Value(ExpressionSyntax e)
    {
        if (_model.GetConstantValue(e) is { HasValue: true, Value: var constant })
            return constant switch
            {
                float f => Number(f),
                int i => i == int.MinValue ? "(-2147483647 - 1)" : i < 0 ? $"({i})" : i.ToString(CultureInfo.InvariantCulture),
                bool b => b ? "true" : "false",
                _ => throw new Refusal(e, "a GPU kernel has float, int and bool; write a number with a point as 0.5f")
            };
        // Refuses a double or a long that would come from mixing types.
        if (e is not (ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax))
            Type(_model.GetTypeInfo(e).Type, e);
        switch (e)
        {
            case ParenthesizedExpressionSyntax p:
                return Value(p.Expression);
            case IdentifierNameSyntax:
                var symbol = _model.GetSymbolInfo(e).Symbol;
                if (symbol is ILocalSymbol && (_own.Contains(symbol) || SymbolEqualityComparer.Default.Equals(symbol, _index))
                    || symbol is IParameterSymbol { Type.SpecialType: SpecialType.System_Int32 })
                    return "u_" + symbol.Name;
                throw new Refusal(e, $"'{e}' is not a value of this method or a constant");
            case ElementAccessExpressionSyntax element:
                var span = _model.GetSymbolInfo(element.Expression).Symbol;
                if (SpanAxes(span) is null || element.ArgumentList.Arguments is not { Count: 1 } a
                    || _model.GetTypeInfo(a[0].Expression).Type?.SpecialType != SpecialType.System_Int32)
                    throw new Refusal(e, "only the inputs and the output are read by place, with one int");
                if (SymbolEqualityComparer.Default.Equals(span, _result))
                    return Target(element);
                return $"u_{span!.Name}[{Value(a[0].Expression)}]";
            case MemberAccessExpressionSyntax { Name.Identifier.Text: "Length" } length
                when SpanAxes(_model.GetSymbolInfo(length.Expression).Symbol) is { } of:
                return "(" + string.Join(" * ", of.Select(axis => $"n_{axis}")) + ")";
            case BinaryExpressionSyntax b:
                string sign = b.OperatorToken.Text;
                if (sign is not ("+" or "-" or "*" or "/" or "%" or "<" or ">" or "<=" or ">=" or "==" or "!=" or "&&" or "||" or "&" or "|" or "^" or "<<" or ">>"))
                    throw new Refusal(e, $"'{sign}' is not translated");
                if (sign == "%")
                    Whole(b);
                return $"({Value(b.Left)} {sign} {Value(b.Right)})";
            case PrefixUnaryExpressionSyntax p when p.OperatorToken.Text is "-" or "+" or "!" or "~":
                return $"({p.OperatorToken.Text}{Value(p.Operand)})";
            case ConditionalExpressionSyntax c:
                return $"({Value(c.Condition)} ? {Value(c.WhenTrue)} : {Value(c.WhenFalse)})";
            case CastExpressionSyntax cast:
                return $"(({Type(_model.GetTypeInfo(cast).Type, cast)})({Value(cast.Expression)}))";
            case InvocationExpressionSyntax call:
                return Call(call);
            default:
                throw new Refusal(e, $"'{e}' is not translated");
        }
    }

    private static string Number(float f)
    {
        if (float.IsNaN(f))
            return "(0.0f / 0.0f)";
        if (float.IsInfinity(f))
            return f > 0 ? "(1.0f / 0.0f)" : "(-1.0f / 0.0f)";
        string text = f.ToString("G9", CultureInfo.InvariantCulture);
        if (text.IndexOfAny(new[] { '.', 'E' }) < 0)
            text += ".0";
        return f < 0 ? $"({text}f)" : text + "f";
    }

    private string Call(InvocationExpressionSyntax call)
    {
        if (_model.GetSymbolInfo(call).Symbol is not IMethodSymbol method
            || method.ContainingType.ToDisplayString() is not ("System.MathF" or "System.Math")
            || method.ReturnType.SpecialType is not (SpecialType.System_Single or SpecialType.System_Int32)
            || method.Parameters.Any(p => p.Type.SpecialType != method.ReturnType.SpecialType)
            || call.ArgumentList.Arguments.Any(a => a.NameColon is not null))
            throw new Refusal(call, "of the methods, only those of MathF and Math on float and int are translated");
        bool whole = method.ReturnType.SpecialType == SpecialType.System_Int32;
        string arguments = string.Join(", ", call.ArgumentList.Arguments.Select(a => Value(a.Expression)));
        int count = method.Parameters.Length;
        string? name = whole
            ? (method.Name, count) switch { ("Min", 2) => "min", ("Max", 2) => "max", ("Abs", 1) => "abs", _ => null }
            : (method.Name, count) switch
            {
                ("Exp", 1) => "exp", ("Log", 1) => "log", ("Sqrt", 1) => "sqrt", ("Tanh", 1) => "tanh", ("Sin", 1) => "sin",
                ("Cos", 1) => "cos", ("Abs", 1) => "fabs", ("Floor", 1) => "floor", ("Ceiling", 1) => "ceil", ("Round", 1) => "rint",
                ("Pow", 2) => "pow", ("Min", 2) => "hpd_min", ("Max", 2) => "hpd_max", _ => null
            };
        if (name is null)
            throw new Refusal(call, $"{method.ContainingType.Name}.{method.Name} is not translated");
        if (name is "hpd_min" or "hpd_max")
        {
            // As in C#, a NaN among the two is the answer.
            string larger = name == "hpd_max" ? ">" : "<";
            _helpers[name] = (_metal ? "inline" : "__device__ inline") +
                $" float {name}(float a, float b) {{ return a != a ? a : b != b ? b : a {larger} b ? a : b; }}\n";
        }
        else if (!whole && !_metal)
            name += "f";
        return $"{name}({arguments})";
    }
}
