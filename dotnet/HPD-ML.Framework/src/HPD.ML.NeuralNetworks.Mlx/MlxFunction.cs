namespace HPD.ML.NeuralNetworks.Mlx;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HPD.ML.NeuralNetworks.Mlx.Native;
using static HPD.ML.NeuralNetworks.Mlx.Native.MlxMethods;

/// <summary>
/// The steps of one graph, ready to run on the thread of MLX. MLX has no loop in a compiled function, so the steps are
/// cut at each loop: what lies between is a compiled function each, and a loop runs its condition and its body, which are
/// such graphs again, until the condition is not above 0.
/// </summary>
internal sealed unsafe class MlxFunction
{
    private readonly record struct Piece(MlxSegment? Segment, Tensor? Loop, MlxFunction? Going, MlxFunction? Body, int[] In, int[] Out);

    private readonly Piece[] _pieces;
    private readonly int[] _parameters, _results;
    private readonly mlx_array_[] _values; // while it runs
    private readonly mlx_array_[][] _given, _taken; // for each piece
    private readonly MlxLibrary _library;
    private readonly List<string> _checks;

    public Tensor[] Results { get; }

    /// <param name="rows">Row numbers that are to be checked against the lines of their table.</param>
    /// <param name="scales">For each ternary weight, the parameter that is its scale.</param>
    /// <param name="checks">What each code of a flag means, from 1 on. This adds to it.</param>
    public MlxFunction(
        MlxEngine engine, Tensor[] parameters, Tensor[] steps, Tensor[] results, IReadOnlyList<(Tensor Rows, int Lines)> rows,
        IReadOnlyDictionary<Tensor, Tensor> scales, List<string> checks)
    {
        (_library, _checks) = (engine.Library, checks);
        Results = results;
        foreach (var tensor in parameters.Concat(steps))
            if (tensor.Type is not (ElementType.Float32 or ElementType.Ternary) && !SmallWeights.Is(tensor.Type))
                throw new NotSupportedException($"The MLX engine does not take {tensor.Type} numbers yet.");

        var slots = new Dictionary<Tensor, int>();
        int Slot(Tensor t) => slots.TryGetValue(t, out var slot) ? slot : slots[t] = slots.Count;
        _parameters = [.. parameters.Select(Slot)];

        // The runs of steps between the loops, and the loops.
        var given = parameters.ToHashSet();
        var runs = new List<List<Tensor>> { new() };
        foreach (var step in steps.Where(s => !given.Contains(s)))
            if (step.Op == Op.While)
                runs.AddRange([[step], []]);
            else
                runs[^1].Add(step);

        // What is used after each run: by a later one, a check of rows, or as a result.
        var usedLater = new HashSet<Tensor>[runs.Count];
        var later = results.Concat(rows.Select(r => r.Rows)).ToHashSet();
        for (int i = runs.Count - 1; i >= 0; i--)
        {
            usedLater[i] = [.. later];
            later.UnionWith(runs[i].SelectMany(s => s.Inputs));
        }

        var pieces = new List<Piece>();
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (run is [{ Op: Op.While } loop])
            {
                var (going, body, _) = loop.Loop!;
                MlxFunction Inner(Graph graph) => new(engine, graph.Inputs, graph.Steps, graph.Outputs, [], scales, checks);
                pieces.Add(new(null, loop, Inner(going), Inner(body), [.. loop.Inputs.Select(Slot)], [Slot(loop)]));
                continue;
            }
            bool last = i == runs.Count - 1;
            if (run.Count == 0 && !(last && rows.Count > 0))
                continue;
            var inside = run.ToHashSet();
            Tensor[] taken =
            [
                .. run.SelectMany(s => s.Inputs.Concat(s.Op == Op.ByteMatMul && scales.TryGetValue(s.Inputs[1], out var scale) ? [scale] : []))
                    .Concat(last ? rows.Select(r => r.Rows) : [])
                    .Where(t => !inside.Contains(t)).Distinct()
            ];
            Tensor[] made = [.. run.Where(usedLater[i].Contains)];
            var segment = new MlxSegment(engine, taken, [.. run], made, last ? rows : [], scales, checks);
            pieces.Add(new(segment, null, null, null, [.. taken.Select(Slot)], [.. made.Select(Slot)]));
        }

        _pieces = [.. pieces];
        _results = [.. results.Select(Slot)];
        _values = new mlx_array_[slots.Count];
        _given = [.. _pieces.Select(p => new mlx_array_[p.In.Length])];
        _taken = [.. _pieces.Select(p => new mlx_array_[p.Out.Length + (p.Segment?.HasFlag == true ? 1 : 0)])];
    }

    /// <summary>
    /// Fills the results, which the caller then owns, and gives the flag of the checks, which it owns too, or nothing if
    /// there are none. Only the loops have run when it returns: the rest runs when the results are evaluated.
    /// </summary>
    public mlx_array_ Run(ReadOnlySpan<mlx_array_> arguments, Span<mlx_array_> results)
    {
        mlx_array_ flag = default;
        try
        {
            for (int i = 0; i < _parameters.Length; i++)
                _values[_parameters[i]] = MlxEngine.Copy(arguments[i]);
            for (int p = 0; p < _pieces.Length; p++)
            {
                var piece = _pieces[p];
                if (piece.Segment is not { } segment)
                {
                    _values[piece.Out[0]] = Loop(piece);
                    continue;
                }
                var given = _given[p];
                var taken = _taken[p];
                for (int i = 0; i < given.Length; i++)
                    given[i] = _values[piece.In[i]];
                segment.Apply(given, taken);
                for (int i = 0; i < piece.Out.Length; i++)
                    _values[piece.Out[i]] = taken[i];
                if (segment.HasFlag)
                    flag = Worst(flag, taken[^1]);
            }
            for (int i = 0; i < _results.Length; i++)
                results[i] = MlxEngine.Copy(_values[_results[i]]);
            return flag;
        }
        catch
        {
            MlxEngine.Free(ref flag);
            throw;
        }
        finally
        {
            for (int i = 0; i < _values.Length; i++)
                MlxEngine.Free(ref _values[i]);
        }
    }

    /// <summary>Both flags are taken.</summary>
    private mlx_array_ Worst(mlx_array_ flag, mlx_array_ other)
    {
        if (flag.ctx == null)
            return other;
        var worst = mlx_array_new();
        int status = mlx_maximum(&worst, flag, other, _library.Stream);
        mlx_array_free(flag);
        mlx_array_free(other);
        MlxLibrary.Check(status, "add an operation");
        return worst;
    }

    private mlx_array_ Loop(Piece piece)
    {
        var (going, body) = (piece.Going!, piece.Body!);
        // The list first, then what else the condition and the body read.
        var arguments = new mlx_array_[piece.In.Length];
        for (int i = 0; i < arguments.Length; i++)
            arguments[i] = _values[piece.In[i]];
        arguments[0] = MlxEngine.Copy(arguments[0]);
        var one = new mlx_array_[1];
        try
        {
            while (true)
            {
                going.Round(arguments, one, 1);
                float go = *mlx_array_data_float32(one[0]);
                MlxEngine.Free(ref one[0]);
                if (!(go > 0))
                    break;
                int length = piece.Loop!.Length;
                body.Round(arguments, one, length);
                MlxEngine.Free(ref arguments[0]);
                (arguments[0], one[0]) = (one[0], default);
            }
            var list = arguments[0];
            arguments[0] = default;
            return list;
        }
        finally
        {
            MlxEngine.Free(ref arguments[0]);
            MlxEngine.Free(ref one[0]);
        }
    }

    /// <summary>Runs a condition or a body to the end, and looks at its checks.</summary>
    private void Round(ReadOnlySpan<mlx_array_> arguments, mlx_array_[] result, int length)
    {
        var flag = Run(arguments, result);
        try
        {
            var flat = MlxEngine.Flat(result[0], length, _library.Stream);
            MlxEngine.Free(ref result[0]);
            result[0] = flat;
            MlxLibrary.Check(mlx_array_eval(flat), "run a round of a loop");
            if (flag.ctx == null)
                return;
            MlxLibrary.Check(mlx_array_eval(flag), "run a round of a loop");
            int code = *mlx_array_data_int32(flag);
            if (code > 0)
                throw new ArgumentOutOfRangeException(null, _checks[code - 1]);
        }
        finally
        {
            MlxEngine.Free(ref flag);
        }
    }

    public void Discard(MlxLibrary library)
    {
        foreach (var piece in _pieces)
        {
            piece.Segment?.Discard(library);
            piece.Going?.Discard(library);
            piece.Body?.Discard(library);
        }
    }
}

/// <summary>
/// A compiled function of MLX. The first run with arrays of some shapes calls back into <see cref="Trace"/>, which builds
/// the operations; later runs reuse what MLX made of them.
/// </summary>
internal sealed unsafe class MlxSegment
{
    private delegate void Build(MlxOps ops, ReadOnlySpan<mlx_array_> arguments, mlx_vector_array_ results);

    private readonly MlxEngine _engine;
    private readonly Build _build;
    private readonly int _arguments;
    private mlx_closure_ _compiled;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _failed;

    public bool HasFlag { get; }

    private MlxSegment(MlxEngine engine, int arguments, bool hasFlag, Build build)
    {
        (_engine, _arguments, HasFlag, _build) = (engine, arguments, hasFlag, build);
    }

    /// <summary>Some steps of a graph: from these values it makes those, and last the flag of its checks.</summary>
    public MlxSegment(
        MlxEngine engine, Tensor[] taken, Tensor[] steps, Tensor[] made, IReadOnlyList<(Tensor Rows, int Lines)> rows,
        IReadOnlyDictionary<Tensor, Tensor> scales, List<string> checks)
    {
        (_engine, _arguments) = (engine, taken.Length);
        // Each check has its code from here, whenever and however often the function is built.
        var codes = new Dictionary<Tensor, int>();
        foreach (var step in steps.Where(s => s.Op is Op.Take or Op.AddAt or Op.Put or Op.ClassLoss or Op.ClassLossBack))
        {
            checks.Add(step.Op == Op.Put
                ? $"{step.Inputs[1].Sizes[step.Args[0]]} places do not fit into the {step.Sizes[step.Args[0]]} of {step} from there on. " +
                  $"Start at a whole number from 0 to {step.Sizes[step.Args[0]] - step.Inputs[1].Sizes[step.Args[0]]}."
                : step.Op is Op.ClassLoss or Op.ClassLossBack ? Tensor.NotAClass(step.Inputs[0].Sizes[^1])
                : Table(step.Op == Op.Take ? step.Inputs[0].Sizes[0] : step.Sizes[0]));
            codes[step] = checks.Count;
        }
        int[] rowCodes = new int[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            checks.Add(Table(rows[i].Lines));
            rowCodes[i] = checks.Count;
        }
        HasFlag = codes.Count > 0 || rows.Count > 0;

        _build = (ops, arguments, results) =>
        {
            var values = new Dictionary<Tensor, mlx_array_>();
            // Everything comes in as it was made or held, and is given its shape here.
            for (int i = 0; i < taken.Length; i++)
                values[taken[i]] = ops.Reshape(arguments[i], taken[i].Sizes);
            mlx_array_ flag = default;
            void Failed(mlx_array_ one) => flag = flag.ctx == null ? one : ops.Worse(flag, one);
            foreach (var step in steps)
            {
                Span<mlx_array_> inputs = new mlx_array_[step.Inputs.Length];
                for (int i = 0; i < inputs.Length; i++)
                    inputs[i] = values[step.Inputs[i]];
                var scale = step.Op == Op.ByteMatMul && scales.TryGetValue(step.Inputs[1], out var s) ? values[s] : default;
                values[step] = ops.Step(step, inputs, scale);
                if (!codes.TryGetValue(step, out int code))
                    continue;
                Failed(step.Op == Op.Put
                    ? ops.Flag(inputs[2], step.Sizes[step.Args[0]] - step.Inputs[1].Sizes[step.Args[0]] + 1, code)
                    : step.Op is Op.ClassLoss or Op.ClassLossBack ? ops.ClassFlag(inputs[1], step.Inputs[0].Sizes[^1], code)
                    : ops.Flag(inputs[1], step.Op == Op.Take ? step.Inputs[0].Sizes[0] : step.Sizes[0], code));
            }
            for (int i = 0; i < rows.Count; i++)
                Failed(ops.Flag(values[rows[i].Rows], rows[i].Lines, rowCodes[i]));
            foreach (var result in made)
                MlxLibrary.Check(mlx_vector_array_append_value(results, values[result]), "give a result");
            if (flag.ctx != null)
                MlxLibrary.Check(mlx_vector_array_append_value(results, flag), "give a result");
        };

        static string Table(int lines)
            => $"A number is not in a table of {lines} lines, numbered from 0. Make the table larger or check the numbers.";
    }

    /// <summary>Writes rows into a table, taking its memory if nothing else refers to it.</summary>
    public static MlxSegment Writer(MlxEngine engine, int[] table, int rows)
        => new(engine, 3, false, (ops, arguments, results) => MlxLibrary.Check(
            mlx_vector_array_append_value(results, ops.WriteRows(table, rows, arguments[0], arguments[1], arguments[2])), "give a result"));

    /// <summary>Gives the arrays to the compiled function. What it gives back is not computed yet, and the caller's.</summary>
    public void Apply(ReadOnlySpan<mlx_array_> arguments, Span<mlx_array_> results)
    {
        if (_compiled.ctx == null)
            Compile();
        var given = mlx_vector_array_new();
        var taken = mlx_vector_array_new();
        try
        {
            foreach (var argument in arguments)
                MlxLibrary.Check(mlx_vector_array_append_value(given, argument), "give an argument");
            int status = mlx_closure_apply(&taken, _compiled, given);
            var failed = _failed;
            _failed = null;
            failed?.Throw();
            MlxLibrary.Check(status, "build a step");
            if (mlx_vector_array_size(taken) != (nuint)results.Length)
                throw new InvalidOperationException($"MLX gave {mlx_vector_array_size(taken)} results instead of {results.Length}.");
            for (int i = 0; i < results.Length; i++)
            {
                var one = mlx_array_new();
                MlxLibrary.Check(mlx_vector_array_get(&one, taken, (nuint)i), "take a result");
                results[i] = one;
            }
        }
        finally
        {
            mlx_vector_array_free(given);
            mlx_vector_array_free(taken);
        }
    }

    private void Compile()
    {
        // MLX keeps the handle, and lets go of it when the function is freed.
        var plain = mlx_closure_new_func_payload(&Trace, (void*)GCHandle.ToIntPtr(GCHandle.Alloc(this)), &Forget);
        var compiled = mlx_closure_new();
        int status = mlx_compile(&compiled, plain, false);
        mlx_closure_free(plain);
        MlxLibrary.Check(status, "compile a step");
        _compiled = compiled;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Trace(mlx_vector_array_* results, mlx_vector_array_ arguments, void* payload)
    {
        var segment = (MlxSegment)GCHandle.FromIntPtr((nint)payload).Target!;
        try
        {
            Interlocked.Increment(ref segment._engine.Builds);
            var given = new mlx_array_[segment._arguments];
            try
            {
                for (int i = 0; i < given.Length; i++)
                {
                    given[i] = mlx_array_new();
                    var one = mlx_array_new();
                    MlxLibrary.Check(mlx_vector_array_get(&one, arguments, (nuint)i), "take an argument");
                    given[i] = one;
                }
                using var ops = new MlxOps(segment._engine.Library);
                // MLX gives an empty place for the results.
                if (results->ctx == null)
                    *results = mlx_vector_array_new();
                segment._build(ops, given, *results);
                return 0;
            }
            finally
            {
                for (int i = 0; i < given.Length; i++)
                    MlxEngine.Free(ref given[i]);
            }
        }
        catch (Exception error)
        {
            // An exception must not go through MLX. It is thrown again on the other side.
            segment._failed = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
            return 1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Forget(void* payload) => GCHandle.FromIntPtr((nint)payload).Free();

    public void Discard(MlxLibrary library)
    {
        if (_compiled.ctx != null)
            library.Discard(_compiled);
        _compiled = default;
    }
}
