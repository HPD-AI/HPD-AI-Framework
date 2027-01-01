namespace HPD.ML.NeuralNetworks.Mlx;

using HPD.ML.NeuralNetworks.Mlx.Native;
using static HPD.ML.NeuralNetworks.Mlx.Native.MlxMethods;

/// <summary>
/// The operations of HPD ML written with those of MLX, on the arrays of one trace. What an operation means is said by
/// <see cref="PlainKernel"/>, and each one here follows it. What it cannot translate, it refuses. It is used on the thread
/// of MLX only, and frees every array it made when it is disposed.
/// </summary>
/// <remarks>
/// MLX does not look whether a number is inside its table, and reads and writes outside it. So every such number is
/// brought inside before it is used, and a flag says that it was not: the code of the check that failed, which the engine
/// reads before anything is kept.
/// </remarks>
internal sealed unsafe class MlxOps(MlxLibrary library) : IDisposable
{
    private readonly List<mlx_array_> _made = [];
    private const int Group = 64;

    private readonly mlx_stream_ _s = library.Stream;

    public void Dispose()
    {
        foreach (var array in _made)
            mlx_array_free(array);
        _made.Clear();
    }

    // By reference: the array is only filled in by the call whose status comes after it.
    private mlx_array_ Made(in mlx_array_ array, int status, string what = "add an operation")
    {
        MlxLibrary.Check(status, what);
        _made.Add(array);
        return array;
    }

    private mlx_array_ One(delegate* managed<mlx_array_*, mlx_array_, mlx_stream_, int> operation, mlx_array_ x)
    {
        var r = mlx_array_new();
        return Made(r, operation(&r, x, _s));
    }

    private mlx_array_ Two(delegate* managed<mlx_array_*, mlx_array_, mlx_array_, mlx_stream_, int> operation, mlx_array_ a, mlx_array_ b)
    {
        var r = mlx_array_new();
        return Made(r, operation(&r, a, b, _s));
    }

    private mlx_array_ Reduce(
        delegate* managed<mlx_array_*, mlx_array_, int*, nuint, bool, mlx_stream_, int> operation, mlx_array_ x, params ReadOnlySpan<int> axes)
    {
        var r = mlx_array_new();
        fixed (int* a = axes)
            return Made(r, operation(&r, x, a, (nuint)axes.Length, false, _s));
    }

    private mlx_array_ Where(mlx_array_ condition, mlx_array_ yes, mlx_array_ no)
    {
        var r = mlx_array_new();
        return Made(r, mlx_where(&r, condition, yes, no, _s));
    }

    private mlx_array_ Number(float number) => Made(mlx_array_new_float32(number), 0);

    private mlx_array_ Full(int[] sizes, float number)
    {
        var r = mlx_array_new();
        fixed (int* shape = sizes)
            return Made(r, mlx_full(&r, shape, (nuint)sizes.Length, Number(number), mlx_dtype_.MLX_FLOAT32, _s));
    }

    public mlx_array_ Reshape(mlx_array_ x, params ReadOnlySpan<int> to)
    {
        var r = mlx_array_new();
        fixed (int* shape = to)
            return Made(r, mlx_reshape(&r, x, shape, (nuint)to.Length, _s));
    }

    private mlx_array_ Spread(mlx_array_ x, params ReadOnlySpan<int> to)
    {
        var r = mlx_array_new();
        fixed (int* shape = to)
            return Made(r, mlx_broadcast_to(&r, x, shape, (nuint)to.Length, _s));
    }

    private mlx_array_ Turn(mlx_array_ x, params ReadOnlySpan<int> axes)
    {
        var r = mlx_array_new();
        fixed (int* a = axes)
            return Made(r, mlx_transpose_axes(&r, x, a, (nuint)axes.Length, _s));
    }

    private mlx_array_ Part(mlx_array_ x, ReadOnlySpan<int> starts, ReadOnlySpan<int> lengths)
    {
        int n = starts.Length;
        int* stops = stackalloc int[n], strides = stackalloc int[n];
        for (int d = 0; d < n; d++)
            (stops[d], strides[d]) = (starts[d] + lengths[d], 1);
        var r = mlx_array_new();
        fixed (int* start = starts)
            return Made(r, mlx_slice(&r, x, start, (nuint)n, stops, (nuint)n, strides, (nuint)n, _s));
    }

    private mlx_array_ Padded(mlx_array_ x, int[] low, int[] high)
    {
        int n = low.Length;
        int* axes = stackalloc int[n];
        for (int d = 0; d < n; d++)
            axes[d] = d;
        var r = mlx_array_new();
        fixed (int* l = low, h = high)
        fixed (byte* mode = "constant\0"u8)
            return Made(r, mlx_pad(&r, x, axes, (nuint)n, l, (nuint)n, h, (nuint)n, Number(0), (sbyte*)mode, _s));
    }

    private mlx_array_ As(mlx_array_ x, mlx_dtype_ type)
    {
        var r = mlx_array_new();
        return Made(r, mlx_astype(&r, x, type, _s));
    }

    private mlx_array_ Take(mlx_array_ x, mlx_array_ indices)
    {
        var r = mlx_array_new();
        return Made(r, mlx_take_axis(&r, x, indices, 0, _s));
    }

    private mlx_array_ Range(int count, mlx_dtype_ type)
    {
        var r = mlx_array_new();
        return Made(r, mlx_arange(&r, 0, count, 1, type, _s));
    }

    /// <summary>The largest over some axes, which go away, or NaN if there is one among them.</summary>
    private mlx_array_ Largest(mlx_array_ x, params ReadOnlySpan<int> axes)
    {
        var nan = mlx_array_new();
        mlx_array_ isNan = Made(nan, mlx_isnan(&nan, x, _s));
        return Where(Reduce(&mlx_any_axes, isNan, axes), Number(float.NaN), Reduce(&mlx_max_axes, x, axes));
    }

    /// <summary>
    /// The sum over some axes, which go away. MLX adds one number after another, which loses much of a long sum, so more
    /// than a few are added in groups, and those sums in groups again, until few are left.
    /// </summary>
    private mlx_array_ Sum(mlx_array_ x, int[] sizes, int[] axes)
    {
        int count = axes.Aggregate(1, (all, axis) => all * sizes[axis]);
        if (count <= Group)
            return Reduce(&mlx_sum_axes, x, axes);
        int[] kept = [.. Enumerable.Range(0, sizes.Length).Where(d => !axes.Contains(d))];
        int rows = kept.Aggregate(1, (all, axis) => all * sizes[axis]);
        // Those to be added up last, in one axis.
        var lines = Reshape(Turn(x, [.. kept, .. axes]), [rows, count]);
        while (count > Group)
        {
            int groups = (count + Group - 1) / Group;
            if (groups * Group > count)
                lines = Padded(lines, [0, 0], [0, groups * Group - count]);
            lines = Reduce(&mlx_sum_axes, Reshape(lines, [rows, groups, Group]), [2]);
            count = groups;
        }
        return Reduce(&mlx_sum_axes, lines, [1]);
    }

    /// <summary>
    /// A CumSum. MLX adds one number after another in float, so as with a long sum, it is done in groups: within each
    /// group, and then each group is added what the groups before it came to, which are added up the same way.
    /// </summary>
    private mlx_array_ CumSum(mlx_array_ x, int[] sizes, int axis, bool backwards)
    {
        int length = sizes[axis];
        if (length <= Group)
            return Running(x, axis, backwards);
        // The lines to add up, each in one axis.
        int[] order = [.. Enumerable.Range(0, sizes.Length).Where(d => d != axis), axis];
        int rows = sizes.Aggregate(1, (all, size) => all * size) / length, groups = (length + Group - 1) / Group;
        var lines = Reshape(Turn(x, order), [rows, length]);
        if (backwards)
        {
            var r = mlx_array_new();
            lines = Made(r, mlx_flip_axis(&r, lines, 1, _s));
        }
        if (groups * Group > length)
            lines = Padded(lines, [0, 0], [0, groups * Group - length]);
        var within = Running(Reshape(lines, [rows, groups, Group]), 2, false);
        var totals = Reshape(Part(within, [0, 0, Group - 1], [rows, groups, 1]), [rows, groups]);
        var before = Padded(Part(CumSum(totals, [rows, groups], 1, false), [0, 0], [rows, groups - 1]), [0, 1], [0, 0]);
        // The first group has nothing before it, and adding 0 would turn -0 into 0.
        var first = Reshape(Two(&mlx_equal, Range(groups, mlx_dtype_.MLX_INT32), Number(0)), [1, groups, 1]);
        var sums = Where(first, within, Two(&mlx_add, within, Reshape(before, [rows, groups, 1])));
        sums = Part(Reshape(sums, [rows, groups * Group]), [0, 0], [rows, length]);
        if (backwards)
        {
            var r = mlx_array_new();
            sums = Made(r, mlx_flip_axis(&r, sums, 1, _s));
        }
        int[] turned = [.. order.Select(d => sizes[d])], back = [.. Enumerable.Range(0, order.Length).OrderBy(d => order[d])];
        return Turn(Reshape(sums, turned), back);
    }

    private mlx_array_ Running(mlx_array_ x, int axis, bool backwards)
    {
        var r = mlx_array_new();
        return Made(r, mlx_cumsum_axis(&r, x, axis, backwards, true, new mlx_optional_dtype_ { value = mlx_dtype_.MLX_FLOAT32, has_value = true }, _s));
    }

    // Numbers that name a line or a position.

    /// <summary>Whether all of these are whole numbers from 0 to below the limit.</summary>
    private mlx_array_ Whole(mlx_array_ numbers, int limit)
    {
        var good = Two(&mlx_logical_and,
            Two(&mlx_equal, One(&mlx_floor, numbers), numbers),
            Two(&mlx_logical_and, Two(&mlx_greater_equal, numbers, Number(0)), Two(&mlx_less, numbers, Number(limit))));
        var r = mlx_array_new();
        return Made(r, mlx_all(&r, good, false, _s));
    }

    /// <summary>The flag of one check: 0, or its code.</summary>
    public mlx_array_ Flag(mlx_array_ numbers, int limit, int code)
        => Where(Whole(numbers, limit), Made(mlx_array_new_int(0), 0), Made(mlx_array_new_int(code), 0));

    /// <summary>The flag of class numbers: each is one of so many, or -1.</summary>
    public mlx_array_ ClassFlag(mlx_array_ numbers, int classes, int code)
    {
        var good = Two(&mlx_logical_and,
            Two(&mlx_equal, One(&mlx_floor, numbers), numbers),
            Two(&mlx_logical_and, Two(&mlx_greater_equal, numbers, Number(-1)), Two(&mlx_less, numbers, Number(classes))));
        var r = mlx_array_new();
        return Where(Made(r, mlx_all(&r, good, false, _s)), Made(mlx_array_new_int(0), 0), Made(mlx_array_new_int(code), 0));
    }

    public mlx_array_ Worse(mlx_array_ flag, mlx_array_ other) => Two(&mlx_maximum, flag, other);

    /// <summary>Numbers as indices that are inside, whatever they were.</summary>
    private mlx_array_ Inside(mlx_array_ numbers, int limit)
    {
        var nan = mlx_array_new();
        var r = mlx_array_new();
        mlx_array_ known = Where(Made(nan, mlx_isnan(&nan, numbers, _s)), Number(0), numbers);
        return As(Made(r, mlx_clip(&r, known, Number(0), Number(limit - 1), _s)), mlx_dtype_.MLX_INT32);
    }

    /// <summary>Puts lines into a table by their numbers, adding them to what is there or in their place.</summary>
    private mlx_array_ Scatter(mlx_array_ table, mlx_array_ indices, mlx_array_ lines, int count, int[] sizes, bool add)
    {
        // An update is one slice of the table: its axis of lines has length 1.
        var updates = Reshape(lines, [count, 1, .. sizes[1..]]);
        var vector = mlx_vector_array_new_value(indices);
        int axis = 0;
        var r = mlx_array_new();
        try
        {
            // Adding is done on the CPU, one line after another, so that the same numbers always give the same bits.
            return Made(r, add
                ? mlx_scatter_add(&r, table, vector, updates, &axis, 1, library.Cpu)
                : mlx_scatter(&r, table, vector, updates, &axis, 1, _s));
        }
        finally
        {
            mlx_vector_array_free(vector);
        }
    }

    /// <summary>Writes rows into a table: the table, the row numbers and the new numbers of those rows, all flat.</summary>
    public mlx_array_ WriteRows(int[] table, int rows, mlx_array_ now, mlx_array_ numbers, mlx_array_ values)
    {
        var written = Scatter(Reshape(now, table), Inside(numbers, table[0]), values, rows, table, add: false);
        return Reshape(written, [Tensor.Count(table)]);
    }

    private mlx_array_ Convolve(
        mlx_array_ images, mlx_array_ filters, int[] result, int stride, (int Low, int High) down, (int Low, int High) across,
        int apart, int spread, int groups)
    {
        // MLX has the channels last: images are rows, height, width, channels, and filters out, height, width, in.
        var x = Turn(images, 0, 2, 3, 1);
        var f = Turn(filters, 0, 2, 3, 1);
        int* strides = stackalloc int[] { stride, stride };
        int* low = stackalloc int[] { Math.Max(down.Low, 0), Math.Max(across.Low, 0) };
        int* high = stackalloc int[] { Math.Max(down.High, 0), Math.Max(across.High, 0) };
        int* spreads = stackalloc int[] { spread, spread };
        int* aparts = stackalloc int[] { apart, apart };
        var r = mlx_array_new();
        var sums = Turn(
            Made(r, mlx_conv_general(&r, x, f, strides, 2, low, 2, high, 2, spreads, 2, aparts, 2, groups, false, _s)), 0, 3, 1, 2);
        // Padding below 0 takes places away. Before the images that only happens with a stride of 1, and after them any
        // stride gives at least as many places as wanted. So either way it is a part of the result.
        if (down.Low >= 0 && down.High >= 0 && across.Low >= 0 && across.High >= 0)
            return sums;
        return Part(sums, [0, 0, Math.Max(-down.Low, 0), Math.Max(-across.Low, 0)], result);
    }

    /// <summary>The same numbers, which are there only after the others have been computed.</summary>
    private mlx_array_ After(mlx_array_ value, ReadOnlySpan<mlx_array_> earlier)
    {
        var given = mlx_vector_array_new_value(value);
        var waited = mlx_vector_array_new();
        var made = mlx_vector_array_new();
        try
        {
            foreach (var other in earlier)
                MlxLibrary.Check(mlx_vector_array_append_value(waited, other), "wait for a value");
            MlxLibrary.Check(mlx_depends(&made, given, waited), "add a wait");
            var r = mlx_array_new();
            return Made(r, mlx_vector_array_get(&r, made, 0));
        }
        finally
        {
            mlx_vector_array_free(given);
            mlx_vector_array_free(waited);
            mlx_vector_array_free(made);
        }
    }

    /// <summary>
    /// The class loss and its gradient, as <see cref="PlainKernel"/> computes them. The score of the right class is taken,
    /// and written over, by its place in each line, so that no 1s and 0s are made.
    /// </summary>
    private mlx_array_ ClassLines(Tensor t, ReadOnlySpan<mlx_array_> inputs)
    {
        int width = t.Inputs[0].Sizes[^1], places = t.Inputs[1].Length;
        int[] lines = [places, width], column = [places, 1];
        var scores = Reshape(inputs[0], lines);
        var classes = Reshape(inputs[1], column);
        var answered = Two(&mlx_greater_equal, classes, Number(0));
        // Inside the line whatever it was: the flag says if it was not a class.
        var right = Inside(classes, width);

        var largest = Reshape(Largest(scores, [1]), column);
        var shifted = Two(&mlx_subtract, scores, largest);
        var powers = One(&mlx_exp, shifted);
        var sum = Reshape(Sum(powers, lines, [1]), column);
        if (t.Op == Op.ClassLoss)
        {
            var picked = mlx_array_new();
            picked = Made(picked, mlx_take_along_axis(&picked, shifted, right, 1, _s));
            var lost = Two(&mlx_subtract, One(&mlx_log, sum), picked);
            return Reshape(Where(answered, lost, Number(0)), t.Sizes);
        }
        var share = Two(&mlx_divide, powers, sum);
        var own = mlx_array_new();
        own = Made(own, mlx_take_along_axis(&own, share, right, 1, _s));
        var off = mlx_array_new();
        off = Made(off, mlx_put_along_axis(&off, share, right, Two(&mlx_subtract, own, Number(1)), 1, _s));
        var weighted = Two(&mlx_multiply, off, Reshape(inputs[2], column));
        return Reshape(Where(answered, weighted, Number(0)), t.Sizes);
    }

    /// <summary>One operation. Gives its result, in its shape.</summary>
    /// <param name="inputs">The values of its inputs, each in its shape.</param>
    /// <param name="scale">For a product with a ternary weight, its scale.</param>
    /// <summary>A user's operation: its Metal code, as a kernel of MLX.</summary>
    private mlx_array_ User(UserOperation operation, Tensor t, ReadOnlySpan<mlx_array_> inputs)
    {
        if (operation.Metal is not { } code)
            throw new NotSupportedException($"{operation.Name} has no Metal code, which it needs to run on a Mac's graphics processor.");
        if (!library.Gpu)
            throw new NotSupportedException(
                $"{operation.Name} cannot run here: MLX has no graphics processor, and runs no code of yours without one.");

        var shape = operation.Shape;
        var sizes = new int[shape.Names.Length];
        for (int i = 0; i < shape.Inputs.Length; i++)
            for (int d = 0; d < shape.Inputs[i].Length; d++)
                sizes[shape.Names.IndexOf(shape.Inputs[i][d])] = t.Inputs[i].Sizes[d];
        int threads = 1;
        foreach (char axis in code.Threads)
            threads = checked(threads * sizes[shape.Names.IndexOf(axis)]);

        var names = mlx_vector_string_new();
        var made = mlx_vector_string_new();
        var given = mlx_vector_array_new();
        var taken = mlx_vector_array_new();
        var config = mlx_fast_metal_kernel_config_new();
        mlx_fast_metal_kernel_ kernel = default;
        try
        {
            for (int i = 0; i < shape.Inputs.Length; i++)
            {
                fixed (byte* name = Utf8($"input{i}"))
                    MlxLibrary.Check(mlx_vector_string_append_value(names, (sbyte*)name), "name an input");
                MlxLibrary.Check(mlx_vector_array_append_value(given, inputs[i]), "give an argument");
            }
            fixed (byte* output = "output\0"u8, header = Utf8(code.Header), name = Utf8(operation.Name), source = Utf8(code.Source))
            {
                MlxLibrary.Check(mlx_vector_string_append_value(made, (sbyte*)output), "name the output");
                kernel = mlx_fast_metal_kernel_new((sbyte*)name, names, made, (sbyte*)source, (sbyte*)header, true, false);
            }
            for (int i = 0; i < sizes.Length; i++)
                fixed (byte* name = Utf8(shape.Names[i].ToString()))
                    MlxLibrary.Check(mlx_fast_metal_kernel_config_add_template_arg_int(config, (sbyte*)name, sizes[i]), "give a size");
            fixed (int* result = t.Sizes)
                MlxLibrary.Check(mlx_fast_metal_kernel_config_add_output_arg(config, result, (nuint)t.Sizes.Length, mlx_dtype_.MLX_FLOAT32), "shape the output");
            MlxLibrary.Check(mlx_fast_metal_kernel_config_set_grid(config, threads, 1, 1), "set the threads");
            MlxLibrary.Check(mlx_fast_metal_kernel_config_set_thread_group(config, Math.Min(code.Group, threads), 1, 1), "set the threads");
            MlxLibrary.Check(mlx_fast_metal_kernel_apply(&taken, kernel, given, config, _s), $"run the Metal code of {operation.Name}");

            var one = mlx_array_new();
            return Made(one, mlx_vector_array_get(&one, taken, 0), "take a result");
        }
        finally
        {
            if (kernel.ctx != null)
                mlx_fast_metal_kernel_free(kernel);
            mlx_fast_metal_kernel_config_free(config);
            mlx_vector_array_free(given);
            mlx_vector_array_free(taken);
            mlx_vector_string_free(names);
            mlx_vector_string_free(made);
        }

        static byte[] Utf8(string text) => System.Text.Encoding.UTF8.GetBytes(text + "\0");
    }

    public mlx_array_ Step(Tensor t, ReadOnlySpan<mlx_array_> inputs, mlx_array_ scale)
    {
        int[] sizes = t.Sizes;
        var a = inputs.Length > 0 ? inputs[0] : default;
        int[] Of(int i) => t.Inputs[i].Sizes;

        switch (t.Op)
        {
            case Op.User:
                return User((UserOperation)t.Operation, t, inputs);
            case Op.Fill:
                return Full(sizes, t.Value);
            case Op.Constant:
                fixed (float* numbers = t.Data!)
                fixed (int* shape = sizes)
                    return Made(mlx_array_new_data(numbers, shape, sizes.Length, mlx_dtype_.MLX_FLOAT32), 0);
            case Op.Add:
                return Two(&mlx_add, a, inputs[1]);
            case Op.Subtract:
                return Two(&mlx_subtract, a, inputs[1]);
            case Op.Multiply:
                return Two(&mlx_multiply, a, inputs[1]);
            case Op.Divide:
                return Two(&mlx_divide, a, inputs[1]);
            case Op.Scale:
                return Two(&mlx_multiply, a, Number(t.Value));
            case Op.Exp:
                return One(&mlx_exp, a);
            case Op.Log:
                return One(&mlx_log, a);
            case Op.Sqrt:
                return One(&mlx_sqrt, a);
            case Op.Sigmoid:
                return One(&mlx_sigmoid, a);
            case Op.Tanh:
                return One(&mlx_tanh, a);
            case Op.Cos:
                return One(&mlx_cos, a);
            case Op.Sin:
                return One(&mlx_sin, a);
            case Op.Power:
                return Two(&mlx_power, a, inputs[1]);
            case Op.IsEqual:
                return Where(Two(&mlx_equal, a, inputs[1]), Number(1), Number(0));
            case Op.Attend:
                return Attend(t, inputs, scale);
            case Op.Order:
            {
                var r = mlx_array_new();
                return As(Made(r, mlx_argsort_axis(&r, a, sizes.Length - 1, _s)), mlx_dtype_.MLX_FLOAT32);
            }
            case Op.Round:
                return Rounded(a);
            case Op.Relu:
                // Not the maximum with 0: -0 stays -0, as in the built-in engine.
                return Where(Two(&mlx_less, a, Number(0)), Number(0), a);
            case Op.IsPositive:
                return Where(Two(&mlx_greater, a, Number(0)), Number(1), Number(0));
            case Op.Select:
                return Where(Two(&mlx_greater, a, Number(0)), inputs[1], inputs[2]);
            case Op.Sum:
                return Reshape(t.Args.Length == 0 ? a : Sum(a, Of(0), t.Args), sizes);
            case Op.Max:
                return Reshape(t.Args.Length == 0 ? a : Largest(a, t.Args), sizes);
            case Op.CumSum:
                return CumSum(a, Of(0), t.Args[0], t.Args[1] == 1);
            case Op.Broadcast:
                return Spread(a, sizes);
            case Op.Reshape:
                // One that waits for others (Tensor.After): without that, mx.compile would take what is computed again
                // for what was computed before, and keep it.
                return Reshape(inputs.Length > 1 ? After(a, inputs[1..]) : a, sizes);
            case Op.Widen: // the engine gave the floats already
                return Reshape(a, sizes);
            case Op.Permute:
                return Turn(a, t.Args);
            case Op.Slice:
                return Part(a, [.. sizes.Select((_, d) => d == t.Args[0] ? t.Args[1] : 0)], sizes);
            case Op.Pad:
            {
                int[] low = [.. sizes.Select((_, d) => d == t.Args[0] ? t.Args[1] : 0)];
                return Padded(a, low, [.. sizes.Select((s, d) => s - Of(0)[d] - low[d])]);
            }
            case Op.MatMul:
                return t.Args is [(int)Precision.Float16] ? InHalf(a, inputs[1]) : Two(&mlx_matmul, a, inputs[1]);
            case Op.ClassLoss or Op.ClassLossBack:
                return ClassLines(t, inputs);
            case Op.MatMulTransposed:
            {
                // Turning over costs nothing here: it is another way to read the same numbers.
                var turned = mlx_array_new();
                Made(turned, mlx_transpose(&turned, inputs[1], _s));
                return t.Args is [(int)Precision.Float16] ? InHalf(a, turned) : Two(&mlx_matmul, a, turned);
            }
            case Op.Conv:
            {
                int padding = t.Args[1];
                return Convolve(a, inputs[1], sizes, t.Args[0], (padding, padding), (padding, padding), 1, t.Args[2], t.Args[3]);
            }
            case Op.ConvInput:
            {
                // The gradient of Conv for the images: a convolution of the result spread out, with the filters turned
                // around, and in and out changed over within each group.
                int[] f = Of(1), x = Of(0);
                int stride = t.Args[0], padding = t.Args[1], dilation = t.Args[2], groups = t.Args[3];
                int* axes = stackalloc int[] { 2, 3 };
                var r = mlx_array_new();
                var back = Made(r, mlx_flip_axes(&r, inputs[1], axes, 2, _s));
                var turned = Turn(Reshape(back, groups, f[0] / groups, f[1], f[2], f[3]), 0, 2, 1, 3, 4);
                var filters = Reshape(turned, f[1] * groups, f[0] / groups, f[2], f[3]);
                (int, int) Around(int axis)
                {
                    int reach = dilation * (f[axis] - 1), low = reach - padding;
                    return (low, sizes[axis] - ((x[axis] - 1) * stride + 1) - low + reach);
                }
                return Convolve(a, filters, sizes, 1, Around(2), Around(3), stride, dilation, groups);
            }
            case Op.ConvWeight:
            {
                // The gradient of Conv for the filters: the images, with channels in the place of rows, convolved with
                // what comes back, spread apart by the stride, at every dilation'th place. Each group of the images is
                // beside the others in the place of channels, so that it meets its own filters.
                int[] x = Of(0), y = Of(1);
                int stride = t.Args[0], padding = t.Args[1], dilation = t.Args[2], groups = t.Args[3];
                var turned = Turn(Reshape(a, x[0], groups, x[1] / groups, x[2], x[3]), 2, 1, 0, 3, 4);
                var images = Reshape(turned, x[1] / groups, groups * x[0], x[2], x[3]);
                (int, int) Around(int axis) => (padding, (sizes[axis] - 1) * dilation + (y[axis] - 1) * stride + 1 - x[axis] - padding);
                var sums = Convolve(
                    images, Turn(inputs[1], 1, 0, 2, 3), [sizes[1], sizes[0], sizes[2], sizes[3]], dilation,
                    Around(2), Around(3), 1, stride, groups);
                return Turn(sums, 1, 0, 2, 3);
            }
            case Op.MaxPool:
            {
                int size = t.Args[0];
                int[] from = Of(0), whole = [sizes[0], sizes[1], sizes[2] * size, sizes[3] * size];
                var images = from.SequenceEqual(whole) ? a : Part(a, [0, 0, 0, 0], whole);
                return Largest(Reshape(images, [sizes[0], sizes[1], sizes[2], size, sizes[3], size]), [3, 5]);
            }
            case Op.MaxPoolBack:
            {
                int size = t.Args[0];
                int[] small = [sizes[0], sizes[1], sizes[2] / size, sizes[3] / size];
                int[] whole = [sizes[0], sizes[1], small[2] * size, small[3] * size];
                int[] apart = [small[0], small[1], small[2], 1, small[3], 1];
                int[] wide = [small[0], small[1], small[2], size, small[3], size];
                mlx_array_ Up(mlx_array_ v) => Reshape(Spread(Reshape(v, apart), wide), whole);
                var images = whole.SequenceEqual(sizes) ? a : Part(a, [0, 0, 0, 0], whole);
                // "Not below", so that a square with NaN gives its gradient to all.
                var below = Two(&mlx_less, images, Up(inputs[1]));
                var chosen = Where(below, Number(0), Number(1));
                var count = Reduce(&mlx_sum_axes, Reshape(chosen, wide), [3, 5]);
                var share = Two(&mlx_multiply, Two(&mlx_divide, Number(1), count), inputs[2]);
                var result = Where(below, Number(0), Up(share));
                return whole.SequenceEqual(sizes)
                    ? result
                    : Padded(result, [0, 0, 0, 0], [0, 0, sizes[2] - whole[2], sizes[3] - whole[3]]);
            }
            case Op.Take:
            {
                int count = t.Inputs[1].Length, lines = Of(0)[0];
                var rows = Take(a, Inside(Reshape(inputs[1], [count]), lines));
                return Reshape(rows, sizes);
            }
            case Op.AddAt:
            {
                int count = t.Inputs[1].Length;
                var zero = mlx_array_new();
                fixed (int* shape = sizes)
                    Made(zero, mlx_zeros(&zero, shape, (nuint)sizes.Length, mlx_dtype_.MLX_FLOAT32, library.Cpu));
                return Scatter(zero, Inside(Reshape(inputs[1], [count]), sizes[0]), a, count, sizes, add: true);
            }
            case Op.Put:
            {
                int axis = t.Args[0], room = sizes[axis] - Of(1)[axis];
                var at = Inside(Reshape(inputs[2], [1]), room + 1);
                var r = mlx_array_new();
                return Made(r, mlx_slice_update_dynamic(&r, a, inputs[1], at, &axis, 1, _s));
            }
            case Op.FirstAt:
                return FirstAt(a, t.Inputs[0].Length, sizes);
            case Op.ByteMatMul:
                return ByteMatMul(t, a, inputs[1], scale);
            default:
                throw new NotSupportedException($"The MLX engine does not know {t.Op}.");
        }
    }

    private mlx_array_ Rounded(mlx_array_ x)
    {
        var r = mlx_array_new();
        return Made(r, mlx_round(&r, x, 0, _s));
    }

    /// <summary>
    /// Each number and its place make one number, so no two are the same. Those are sorted, and the first place among the
    /// ones of the same number is looked up.
    /// </summary>
    /// <summary>
    /// MLX's own attention, which on a Mac is made for the graphics processor. Its causal mask lines the ends of the two up,
    /// so when a causal one has other numbers of queries and keys, or keys kept from earlier, it is made of its parts.
    /// </summary>
    private mlx_array_ Attend(Tensor t, ReadOnlySpan<mlx_array_> inputs, mlx_array_ scale)
    {
        bool causal = t.Args[0] == 1;
        int[] queries = t.Inputs[0].Sizes, keys = t.Inputs[1].Sizes, values = t.Inputs[2].Sizes;
        if (causal && (queries[^2] != keys[^2] || t.Inputs.Length > 3))
        {
            Tensor[] given = [.. t.Inputs.Select(x => new Tensor(Op.Input, x.Sizes))];
            var whole = Tensor.MatMul(Tensor.Shares(given[0], given[1], causal, given.Length > 3 ? given[3] : null), given[2]);
            var made = new Dictionary<Tensor, mlx_array_>();
            for (int i = 0; i < given.Length; i++)
                made[given[i]] = inputs[i];
            foreach (var step in new Graph(given, [whole]).Steps)
                if (!made.ContainsKey(step))
                    made[step] = Step(step, [.. step.Inputs.Select(x => made[x])], scale);
            return made[whole];
        }

        // It takes one axis of batches and one of heads.
        int batch = t.Length / (queries[^2] * values[^1]);
        var r = mlx_array_new();
        fixed (byte* mode = causal ? "causal\0"u8 : "\0"u8)
            Made(r, mlx_fast_scaled_dot_product_attention(
                &r, Reshape(inputs[0], batch, 1, queries[^2], queries[^1]), Reshape(inputs[1], batch, 1, keys[^2], keys[^1]),
                Reshape(inputs[2], batch, 1, values[^2], values[^1]), 1 / MathF.Sqrt(queries[^1]), (sbyte*)mode, default, default, false, _s));
        return Reshape(r, t.Sizes);
    }

    /// <summary>
    /// A product computed in 16 bits and given in 32. Each row of the left and each column of the right is first divided by
    /// a power of two that brings it near 1, so that small and large numbers keep their digits.
    /// </summary>
    private mlx_array_ InHalf(mlx_array_ a, mlx_array_ b)
    {
        var (rows, rowPower) = Scaled(a, -1);
        var (columns, columnPower) = Scaled(b, -2);
        var product = As(Two(&mlx_matmul, rows, columns), mlx_dtype_.MLX_FLOAT32);
        return Two(&mlx_multiply, Two(&mlx_multiply, product, rowPower), columnPower);

        (mlx_array_ Numbers, mlx_array_ Power) Scaled(mlx_array_ x, int axis)
        {
            var m = mlx_array_new();
            var largest = Made(m, mlx_max_axis(&m, One(&mlx_abs, x), axis, true, _s));
            // The exponent of the largest, taken from its bits, so that both powers are exact.
            var exponent = Two(&mlx_bitwise_and, View(largest, mlx_dtype_.MLX_INT32), Whole(0x7F800000));
            exponent = Two(&mlx_minimum, Two(&mlx_maximum, exponent, Whole(0x00800000)), Whole(0x7E800000));
            var inverse = View(Two(&mlx_subtract, Whole(0x7F000000), exponent), mlx_dtype_.MLX_FLOAT32);
            return (As(Two(&mlx_multiply, x, inverse), mlx_dtype_.MLX_FLOAT16), View(exponent, mlx_dtype_.MLX_FLOAT32));
        }

        mlx_array_ Whole(int number) => Made(mlx_array_new_int(number), 0);

        mlx_array_ View(mlx_array_ x, mlx_dtype_ type)
        {
            var v = mlx_array_new();
            return Made(v, mlx_view(&v, x, type, _s));
        }
    }

    private mlx_array_ FirstAt(mlx_array_ x, int count, int[] sizes)
    {
        var keys = As(Reshape(x, [count]), mlx_dtype_.MLX_INT32);
        var long_ = As(Made(mlx_array_new_int(count), 0), mlx_dtype_.MLX_INT64);
        var start = Two(&mlx_multiply, As(keys, mlx_dtype_.MLX_INT64), long_);
        var all = Two(&mlx_add, start, Range(count, mlx_dtype_.MLX_INT64));
        var s = mlx_array_new();
        var sorted = Made(s, mlx_sort_axis(&s, all, 0, _s));
        var found = mlx_array_new();
        fixed (byte* side = "left\0"u8)
            Made(found, mlx_searchsorted(&found, sorted, start, (sbyte*)side, _s));
        var first = Two(&mlx_subtract, Take(sorted, found), start);
        return Reshape(As(first, mlx_dtype_.MLX_FLOAT32), sizes);
    }

    private mlx_array_ ByteMatMul(Tensor t, mlx_array_ a, mlx_array_ b, mlx_array_ scale)
    {
        int[] x = t.Inputs[0].Sizes;
        int[] column = [x[0], 1];
        var largest = Reshape(Largest(One(&mlx_abs, a), [1]), column);
        var f = mlx_array_new();
        var finite = Made(f, mlx_isfinite(&f, largest, _s));
        // As Ternary.Step: not below the smallest normal number.
        var step = Two(&mlx_multiply, largest, Number(1f / 127));
        step = Where(Two(&mlx_greater_equal, step, Number(1.17549435e-38f)), step, Number(1));
        var bytes = Rounded(Two(&mlx_multiply, a, Two(&mlx_divide, Number(1), step)));
        bytes = Two(&mlx_minimum, Two(&mlx_maximum, bytes, Number(-127)), Number(127));
        var result = Two(&mlx_multiply, Two(&mlx_matmul, bytes, b), step);
        // A ternary matrix is given as -1, 0 and 1, so that its scale comes last, as in the built-in engine.
        if (t.Inputs[1].Type == ElementType.Ternary)
            result = Two(&mlx_multiply, result, scale);
        // -0, which changes no number, added so that a compiled graph cannot make one operation of the product above and
        // of an addition that follows, as in Weight.Multiply while it trains.
        result = Two(&mlx_add, result, Two(&mlx_multiply, largest, Number(-0f)));
        return Where(finite, result, Number(float.NaN));
    }
}
