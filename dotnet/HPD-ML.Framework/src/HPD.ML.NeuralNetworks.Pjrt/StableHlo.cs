namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

/// <summary>
/// Writes a recorded step as a StableHLO module, in the text form. Every value that comes from outside is a parameter:
/// the program does not depend on what numbers the weights have, frozen or held. What an operation means is said by
/// <see cref="PlainKernel"/>, and each one here follows it. What it cannot translate, it refuses.
/// </summary>
/// <remarks>
/// A compiled program cannot throw, so a number that names no line of a table, or a position without room, sets a flag:
/// the code of the check that failed, which is the last result, and which the engine reads before anything is kept.
/// </remarks>
internal sealed partial class StableHlo
{
    /// <summary>One parameter of the program.</summary>
    /// <param name="Alias">The result that may take its memory, or -1.</param>
    /// <param name="Keep">That result is the parameter as it was, if a check of the program fails.</param>
    /// <remarks>
    /// Every parameter is given with one axis, as held and frozen values are, which belong to no shape. So a program is
    /// the same whether a number comes from a run or from a weight, and so are the bits it gives.
    /// </remarks>
    internal sealed record Parameter(Tensor Tensor, int Alias = -1, bool Keep = false);

    /// <param name="Checks">What each code in the flag means, from 1 on. With none, there is no flag among the results.</param>
    /// <param name="Calls">The users' operations that it calls.</param>
    internal sealed record Module(string Text, IReadOnlyList<string> Checks, IReadOnlyList<UserOperation> Calls);

    /// <summary>The names of the values in one region, and where they come from.</summary>
    private sealed class Scope(Scope? outer)
    {
        private readonly Dictionary<Tensor, string> _names = [];

        public string? Flag;

        public string this[Tensor tensor]
        {
            get => _names.TryGetValue(tensor, out var name) ? name : outer?[tensor]
                ?? throw new InvalidOperationException($"{tensor} has no value here.");
            set => _names[tensor] = value;
        }
    }

    private readonly StringBuilder _code = new();
    private readonly List<string> _checks = [];
    private readonly HashSet<UserOperation> _calls = [];
    private int _last;
    private readonly IReadOnlyDictionary<Tensor, Tensor> _scales;

    private readonly Mesh _mesh; // the devices that run the program together

    // For a step that waits for others (Tensor.After), those it waits for here, where not all are in the program.
    private IReadOnlyDictionary<Tensor, Tensor[]>? _waits;

    private StableHlo(Mesh mesh, IReadOnlyDictionary<Tensor, Tensor>? scales = null)
        => (_mesh, _scales) = (mesh, scales ?? new Dictionary<Tensor, Tensor>());

    /// <summary>The main program of a step.</summary>
    /// <param name="results">What it gives, each flat or in its shape.</param>
    /// <param name="rows">Row numbers that are to be checked against the lines of their table.</param>
    /// <param name="scales">For each ternary weight, the parameter that is its scale.</param>
    /// <param name="mesh">The devices that run it at once: the steps may then be those between devices too. Null: one.</param>
    public static Module Write(
        IReadOnlyList<Parameter> parameters, IReadOnlyList<(Tensor Tensor, bool Flat)> results, Tensor[] steps,
        IReadOnlyList<(Tensor Rows, int Lines)> rows, IReadOnlyDictionary<Tensor, Tensor> scales, Mesh? mesh = null,
        IReadOnlyDictionary<Tensor, Tensor[]>? waits = null)
    {
        var writer = new StableHlo(mesh ?? new Mesh(1), scales) { _waits = waits };
        var scope = new Scope(null);
        var head = new StringBuilder();
        foreach (var (parameter, i) in parameters.Select((p, i) => (p, i)))
        {
            var tensor = parameter.Tensor;
            Refuse(tensor);
            head.Append(i > 0 ? ", " : "").Append($"%arg{i}: {Type([tensor.Length])}");
            if (parameter.Alias >= 0)
                head.Append($" {{tf.aliasing_output = {parameter.Alias} : i32}}");
            // A ternary weight is given as its numbers, and keeps its type here, which only ByteMatMul takes.
            scope[tensor] = writer.Reshape($"%arg{i}", [tensor.Length], tensor.Sizes);
        }

        var given = parameters.Select(p => p.Tensor).ToHashSet();
        foreach (var step in steps)
            if (!given.Contains(step))
                scope[step] = writer.Step(step, scope);
        foreach (var (numbers, lines) in rows)
            writer.CheckLines(scope, scope[numbers], numbers.Sizes, lines);

        string? flag = null;
        if (writer._checks.Count > 0)
        {
            flag = scope.Flag ?? writer.Let("stablehlo.constant dense<0> : tensor<i32>");
            // A device checks its share of the rows, so all have to hear what any of them found.
            var all = writer._mesh;
            if (all.Devices > 1)
                flag = writer.AmongDevices(flag, [], "maximum", all.Groups([.. Enumerable.Range(0, all.Rank)]), "i32");
        }

        var names = new List<string>();
        var types = new List<string>();
        foreach (var (tensor, flat) in results)
        {
            int[] sizes = flat ? [tensor.Length] : tensor.Sizes;
            names.Add(writer.Reshape(scope[tensor], tensor.Sizes, sizes));
            types.Add(Type(sizes));
        }
        if (flag is not null)
        {
            // What takes the memory of a weight holds the weight as it was if a check failed, on every device alike.
            if (parameters.Any(p => p.Keep))
            {
                string good = writer.Compare("EQ", flag, writer.Int(0), [], "i32");
                foreach (var (parameter, i) in parameters.Index().Where(p => p.Item.Keep).Select(p => (p.Item, p.Index)))
                {
                    // One flag for all of it.
                    string type = Type([parameter.Tensor.Length]);
                    names[parameter.Alias] = writer.Let($"stablehlo.select {good}, {names[parameter.Alias]}, %arg{i} : tensor<i1>, {type}");
                }
            }
            names.Add(flag);
            types.Add("tensor<i32>");
        }
        return writer.Finish(head.ToString(), names, types);
    }

    /// <summary>
    /// Writes rows into a table: the table, the row numbers and the new numbers of those rows, all flat. The table's
    /// memory is taken for the result, so only the rows are written.
    /// </summary>
    public static Module WriteRows(int[] table, int rows, int devices = 1)
    {
        var writer = new StableHlo(new Mesh(devices));
        int length = Tensor.Count(table), width = length / table[0];
        string flat = Type([length]), head = $"%arg0: {flat} {{tf.aliasing_output = 0 : i32}}, %arg1: {Type([rows])}, %arg2: {Type([rows * width])}";
        string now = writer.Reshape("%arg0", [length], [table[0], width]);
        string at = writer.Indices("%arg1", [rows]);
        string values = writer.Reshape("%arg2", [rows * width], [rows, width]);
        string written = writer.Scatter(now, at, values, [table[0], width], rows, "%y");
        return writer.Finish(head, [writer.Reshape(written, [table[0], width], [length])], [flat]);
    }

    private Module Finish(string head, List<string> names, List<string> types)
    {
        var text = new StringBuilder();
        text.Append($"module @hpd attributes {{mhlo.num_partitions = 1 : i32, mhlo.num_replicas = {_mesh.Devices} : i32}} {{\n");
        text.Append($"func.func public @main({head}) -> ({string.Join(", ", types)}) {{\n");
        text.Append(_code);
        text.Append(names.Count > 0 ? $"return {string.Join(", ", names)} : {string.Join(", ", types)}\n" : "return\n");
        text.Append("}\n}\n");
        return new(text.ToString(), _checks, [.. _calls]);
    }

    /// <summary>Only floats go through a program. Stored ternary, 8 and 4-bit forms are unpacked before they get here.</summary>
    private static void Refuse(Tensor tensor)
    {
        if (tensor.Type is not (ElementType.Float32 or ElementType.Ternary) && !SmallWeights.Is(tensor.Type))
            throw new NotSupportedException($"The PJRT engine does not take {tensor.Type} numbers yet.");
    }

    // Names, types and numbers.

    private static string Type(IReadOnlyList<int> sizes, string element = "f32")
        => sizes.Count == 0 ? $"tensor<{element}>" : $"tensor<{string.Join('x', sizes)}x{element}>";

    private string Let(string operation)
    {
        string name = $"%{_last++}";
        _code.Append(name).Append(" = ").Append(operation).Append('\n');
        return name;
    }

    private static string List<T>(IEnumerable<T> numbers) => string.Join(", ", numbers);

    /// <summary>The first of the inputs, once all of them are there: see <c>Tensor.After</c>.</summary>
    private string Waiting(Tensor t, Scope scope, int[] from, int[] to)
    {
        var inputs = _waits?.GetValueOrDefault(t) ?? t.Inputs;
        string name = $"%{_last++}";
        string values = List(inputs.Select(x => scope[x]));
        string types = List(inputs.Select(x => Type(x.Sizes)));
        _code.Append($"{name}:{inputs.Length} = \"stablehlo.optimization_barrier\"({values}) : ({types}) -> ({types})\n");
        return Reshape($"{name}#0", from, to);
    }

    /// <summary>The very bits of a float, which is how one is written without rounding.</summary>
    private static string Bits(float number) => $"0x{BitConverter.SingleToUInt32Bits(number):X8}";

    private string Number(float number, IReadOnlyList<int>? sizes = null)
        => Let($"stablehlo.constant dense<{Bits(number)}> : {Type(sizes ?? [])}");

    private string Int(int number, IReadOnlyList<int>? sizes = null)
        => Let($"stablehlo.constant dense<{number.ToString(CultureInfo.InvariantCulture)}> : {Type(sizes ?? [], "i32")}");

    private string Unary(string operation, string x, IReadOnlyList<int> sizes) => Let($"stablehlo.{operation} {x} : {Type(sizes)}");

    private string Two(string operation, string a, string b, IReadOnlyList<int> sizes, string element = "f32")
        => Let($"stablehlo.{operation} {a}, {b} : {Type(sizes, element)}");

    // Whole numbers are said to be signed: where all of them are constants, XLA otherwise folds the comparison as one of
    // unsigned numbers, and -1 is then not below 0.
    private string Compare(string how, string a, string b, IReadOnlyList<int> sizes, string element = "f32")
        => Let($"stablehlo.compare {how}, {a}, {b}{(element == "i32" ? ", SIGNED" : "")} : " +
               $"({Type(sizes, element)}, {Type(sizes, element)}) -> {Type(sizes, "i1")}");

    private string Select(string condition, string yes, string no, IReadOnlyList<int> sizes, string element = "f32")
        => Let($"stablehlo.select {condition}, {yes}, {no} : {Type(sizes, "i1")}, {Type(sizes, element)}");

    private string Convert(string x, IReadOnlyList<int> sizes, string from, string to)
        => Let($"stablehlo.convert {x} : ({Type(sizes, from)}) -> {Type(sizes, to)}");

    private string Reshape(string x, IReadOnlyList<int> from, IReadOnlyList<int> to, string element = "f32")
        => from.SequenceEqual(to) ? x : Let($"stablehlo.reshape {x} : ({Type(from, element)}) -> {Type(to, element)}");

    private string Spread(string x, IReadOnlyList<int> from, IReadOnlyList<int> to, IEnumerable<int> dims, string element = "f32")
        => Let($"stablehlo.broadcast_in_dim {x}, dims = [{List(dims)}] : ({Type(from, element)}) -> {Type(to, element)}");

    private string Turn(string x, int[] sizes, params int[] axes)
        => Let($"stablehlo.transpose {x}, dims = [{List(axes)}] : ({Type(sizes)}) -> {Type([.. axes.Select(a => sizes[a])])}");

    private string Part(string x, int[] sizes, int[] starts, int[] lengths, string element = "f32")
        => sizes.SequenceEqual(lengths) ? x : Let(
            $"stablehlo.slice {x} [{List(starts.Zip(lengths, (s, l) => $"{s}:{s + l}"))}] : ({Type(sizes, element)}) -> {Type(lengths, element)}");

    private string Padded(string x, int[] sizes, int[] low, int[] high)
        => Let($"stablehlo.pad {x}, {Number(0)}, low = [{List(low)}], high = [{List(high)}], interior = [{List(low.Select(_ => 0))}] : " +
               $"({Type(sizes)}, tensor<f32>) -> {Type([.. sizes.Select((s, d) => s + low[d] + high[d])])}");

    /// <summary>Adds up, or takes the largest, over some axes, which go away.</summary>
    private string Reduce(string how, string x, int[] sizes, int[] axes, float from, string element = "f32")
    {
        int[] left = [.. sizes.Where((_, d) => !axes.Contains(d))];
        string start = element == "f32" ? Number(from) : Let($"stablehlo.constant dense<{(from != 0 ? "true" : "false")}> : {Type([], element)}");
        return Let(
            $"stablehlo.reduce({x} init: {start}) applies stablehlo.{how} across dimensions = [{List(axes)}] : " +
            $"({Type(sizes, element)}, {Type([], element)}) -> {Type(left, element)}");
    }

    // XLA's maximum gives NaN if one of its numbers is NaN, but its reductions on the CPU do not always. So whether there
    // is one is found out beside them.

    private string Largest(string x, int[] sizes, int[] axes)
    {
        int[] left = [.. sizes.Where((_, d) => !axes.Contains(d))];
        string largest = Reduce("maximum", x, sizes, axes, float.NegativeInfinity);
        string none = Reduce("and", Compare("EQ", x, x, sizes), sizes, axes, 1, "i1");
        return Select(none, largest, Number(float.NaN, left), left);
    }

    /// <summary>
    /// A CumSum: each number added to the one before it, then to the sum two before it, four before it and so on, until
    /// all are in. StableHLO has no operation for it. Where there is nothing that far before, the number stays as it is.
    /// </summary>
    private string RunningSums(string x, int[] sizes, int axis, bool backwards)
    {
        for (long apart = 1; apart < sizes[axis]; apart *= 2)
        {
            int[] starts = new int[sizes.Length], most = [.. sizes], few = [.. sizes];
            (most[axis], few[axis]) = (sizes[axis] - (int)apart, (int)apart);
            int[] later = [.. starts];
            later[axis] = (int)apart;
            // Those that get one added, and those that stay.
            string to = Part(x, sizes, backwards ? starts : later, most);
            string from = Part(x, sizes, backwards ? later : starts, most);
            int[] rest = [.. starts];
            rest[axis] = backwards ? most[axis] : 0;
            string kept = Part(x, sizes, rest, few);
            string added = Two("add", to, from, most);
            var (first, second, one, two) = backwards ? (added, kept, most, few) : (kept, added, few, most);
            x = Let($"stablehlo.concatenate {first}, {second}, dim = {axis} : ({Type(one)}, {Type(two)}) -> {Type(sizes)}");
        }
        return x;
    }

    /// <summary>The largest of every square of the last two axes of an image.</summary>
    private string LargestOfSquares(string x, int[] sizes, int size)
    {
        int[] to = [sizes[0], sizes[1], sizes[2] / size, sizes[3] / size];
        string largest = Squares("maximum", x, sizes, size, float.NegativeInfinity);
        // How many numbers of each square are NaN.
        string nans = Select(Compare("EQ", x, x, sizes), Number(0, sizes), Number(1, sizes), sizes);
        string none = Compare("EQ", Squares("add", nans, sizes, size, 0), Number(0, to), to);
        return Select(none, largest, Number(float.NaN, to), to);
    }

    /// <summary>The largest or the sum of every square of the last two axes of an image.</summary>
    private string Squares(string how, string x, int[] sizes, int size, float from)
    {
        int[] to = [sizes[0], sizes[1], sizes[2] / size, sizes[3] / size];
        string start = Number(from);
        return Let(
            $"\"stablehlo.reduce_window\"({x}, {start}) ({{\n^bb0(%x: tensor<f32>, %y: tensor<f32>):\n" +
            $"%z = stablehlo.{how} %x, %y : tensor<f32>\nstablehlo.return %z : tensor<f32>\n}}) " +
            $"{{window_dimensions = array<i64: 1, 1, {size}, {size}>, window_strides = array<i64: 1, 1, {size}, {size}>}} : " +
            $"({Type(sizes)}, tensor<f32>) -> {Type(to)}");
    }

    // Between devices.

    private static string Groups(int[][] groups)
        => $"dense<[{List(groups.Select(group => $"[{List(group)}]"))}]> : tensor<{groups.Length}x{groups[0].Length}xi64>";

    /// <summary>The numbers of each group of devices added up, or the largest of each taken.</summary>
    private string AmongDevices(string x, IReadOnlyList<int> sizes, string how, int[][] groups, string element = "f32")
        => Let(
            $"\"stablehlo.all_reduce\"({x}) ({{\n^bb0(%x: tensor<{element}>, %y: tensor<{element}>):\n" +
            $"%z = stablehlo.{how} %x, %y : tensor<{element}>\nstablehlo.return %z : tensor<{element}>\n}}) " +
            $"{{replica_groups = {Groups(groups)}}} : ({Type(sizes, element)}) -> {Type(sizes, element)}");

    // Checks. The flag of a scope is the largest code of a check that failed in it.

    private void Check(Scope scope, string good, IReadOnlyList<int> sizes, string message)
    {
        _checks.Add(message);
        string one = sizes.Count == 0 ? good : Reduce("and", good, [.. sizes], [.. Enumerable.Range(0, sizes.Count)], 1, "i1");
        string code = Let($"stablehlo.select {one}, {Int(0)}, {Int(_checks.Count)} : tensor<i1>, tensor<i32>");
        scope.Flag = scope.Flag is null ? code : Two("maximum", scope.Flag, code, [], "i32");
    }

    private void CheckLines(Scope scope, string numbers, int[] sizes, int lines)
    {
        string whole = Compare("EQ", Unary("floor", numbers, sizes), numbers, sizes);
        string from = Compare("GE", numbers, Number(0, sizes), sizes);
        string below = Compare("LT", numbers, Number(lines, sizes), sizes);
        string good = Two("and", whole, Two("and", from, below, sizes, "i1"), sizes, "i1");
        Check(scope, good, sizes,
            $"A number is not in a table of {lines} lines, numbered from 0. Make the table larger or check the numbers.");
    }

    // Lines of a table.

    /// <summary>Row numbers as the indices of gather and scatter.</summary>
    private string Indices(string numbers, int[] sizes)
    {
        int count = Tensor.Count(sizes);
        string flat = Reshape(numbers, sizes, [count, 1]);
        return Convert(flat, [count, 1], "f32", "i32");
    }

    private string Gather(string table, int[] sizes, string indices, int count, string element = "f32")
    {
        int[] line = sizes[1..];
        int[] to = [count, .. line];
        return Let(
            $"\"stablehlo.gather\"({table}, {indices}) {{dimension_numbers = #stablehlo.gather<offset_dims = [{List(Enumerable.Range(1, line.Length))}], " +
            $"collapsed_slice_dims = [0], start_index_map = [0], index_vector_dim = 1>, slice_sizes = array<i64: {List(line.Prepend(1))}>}} : " +
            $"({Type(sizes, element)}, {Type([count, 1], "i32")}) -> {Type(to, element)}");
    }

    /// <param name="keep">"%z" to add the new numbers of a line to what is there, "%y" to put them in its place.</param>
    private string Scatter(string target, string indices, string updates, int[] sizes, int count, string keep)
    {
        int[] line = sizes[1..];
        return Let(
            $"\"stablehlo.scatter\"({target}, {indices}, {updates}) ({{\n^bb0(%x: tensor<f32>, %y: tensor<f32>):\n" +
            (keep == "%z" ? "%z = stablehlo.add %x, %y : tensor<f32>\n" : "") +
            $"stablehlo.return {keep} : tensor<f32>\n}}) {{scatter_dimension_numbers = #stablehlo.scatter<update_window_dims = " +
            $"[{List(Enumerable.Range(1, line.Length))}], inserted_window_dims = [0], scatter_dims_to_operand_dims = [0], index_vector_dim = 1>}} : " +
            $"({Type(sizes)}, {Type([count, 1], "i32")}, {Type([count, .. line])}) -> {Type(sizes)}");
    }

    private string Convolve(
        string images, int[] x, string filters, int[] f, int[] result, int stride, (int Low, int High) down, (int Low, int High) across,
        int apart, int spread, int groups)
        => Let(
            $"stablehlo.convolution({images}, {filters})\ndim_numbers = [b, f, 0, 1]x[o, i, 0, 1]->[b, f, 0, 1], \n" +
            $"window = {{stride = [{stride}, {stride}], pad = [[{down.Low}, {down.High}], [{across.Low}, {across.High}]], " +
            $"lhs_dilate = [{apart}, {apart}], rhs_dilate = [{spread}, {spread}]}} " +
            $"{{batch_group_count = 1 : i64, feature_group_count = {groups} : i64}} : ({Type(x)}, {Type(f)}) -> {Type(result)}");

    /// <summary>One operation. Gives the name of its result, in its shape.</summary>
    private string Step(Tensor t, Scope scope)
    {
        Refuse(t);
        if (t.Op is not (Op.Move or Op.Clear) && t.Type != ElementType.Float32 || t.Inputs.Where((x, i) => !(t.Op == Op.ByteMatMul && i == 1) && t.Op is not (Op.Widen or Op.Move or Op.Clear)).Any(x => x.Type != ElementType.Float32))
            throw new NotSupportedException($"The PJRT engine does {t.Op} of float numbers only.");
        int[] sizes = t.Sizes;
        string In(int i) => scope[t.Inputs[i]];
        int[] Of(int i) => t.Inputs[i].Sizes;

        switch (t.Op)
        {
            case Op.User:
                return Call(t, scope);
            case Op.Widen: // the engine gave the floats already
                return In(0);
            case Op.Move:
                return Move(In(0), t.Moving!);
            case Op.Clear:
                return Cleared(In(0), sizes, t.Moving!);
            case Op.Fill:
                return Number(t.Value, sizes);
            case Op.Constant:
                return Constant(t.Data!, sizes);
            case Op.Add:
                return Two("add", In(0), In(1), sizes);
            case Op.Subtract:
                return Two("subtract", In(0), In(1), sizes);
            case Op.Multiply:
                return Two("multiply", In(0), In(1), sizes);
            case Op.Divide:
                return Two("divide", In(0), In(1), sizes);
            case Op.Scale:
                return Two("multiply", In(0), Number(t.Value, sizes), sizes);
            case Op.Exp:
                return Unary("exponential", In(0), sizes);
            case Op.Log:
                return Unary("log", In(0), sizes);
            case Op.Sqrt:
                return Unary("sqrt", In(0), sizes);
            case Op.Sigmoid:
                return Unary("logistic", In(0), sizes);
            case Op.Tanh:
                return Unary("tanh", In(0), sizes);
            case Op.Cos:
                return Unary("cosine", In(0), sizes);
            case Op.Sin:
                return Unary("sine", In(0), sizes);
            case Op.Power:
                return Two("power", In(0), In(1), sizes);
            case Op.IsEqual:
                return Select(Compare("EQ", In(0), In(1), sizes), Number(1, sizes), Number(0, sizes), sizes);
            case Op.Round:
                return Unary("round_nearest_even", In(0), sizes);
            case Op.Relu:
                // Not the maximum with 0: -0 stays -0, as in the built-in engine.
                return Select(Compare("LT", In(0), Number(0, sizes), sizes), Number(0, sizes), In(0), sizes);
            case Op.IsPositive:
                return Select(Compare("GT", In(0), Number(0, sizes), sizes), Number(1, sizes), Number(0, sizes), sizes);
            case Op.Select:
                return Select(Compare("GT", In(0), Number(0, sizes), sizes), In(1), In(2), sizes);
            case Op.Sum or Op.Max:
            {
                string over = t.Op == Op.Sum ? Reduce("add", In(0), Of(0), t.Args, 0) : Largest(In(0), Of(0), t.Args);
                return Reshape(over, [.. Of(0).Where((_, d) => !t.Args.Contains(d))], sizes);
            }
            case Op.CumSum:
                return RunningSums(In(0), sizes, t.Args[0], t.Args[1] == 1);
            case Op.Broadcast:
                return Spread(In(0), Of(0), sizes, Enumerable.Range(0, sizes.Length));
            case Op.Reshape when t.Inputs.Length > 1:
                return Waiting(t, scope, Of(0), sizes);
            case Op.Reshape:
                return Reshape(In(0), Of(0), sizes);
            case Op.Permute:
                return Turn(In(0), Of(0), t.Args);
            case Op.Slice:
                return Part(In(0), Of(0), [.. sizes.Select((_, d) => d == t.Args[0] ? t.Args[1] : 0)], sizes);
            case Op.Pad:
            {
                int[] low = [.. sizes.Select((_, d) => d == t.Args[0] ? t.Args[1] : 0)];
                return Padded(In(0), Of(0), low, [.. sizes.Select((s, d) => s - Of(0)[d] - low[d])]);
            }
            case Op.MatMul:
            {
                int n = sizes.Length;
                string batch = n > 2 ? $"batching_dims = [{List(Enumerable.Range(0, n - 2))}]x[{List(Enumerable.Range(0, n - 2))}], " : "";
                string contracting = $"{batch}contracting_dims = [{n - 1}]x[{n - 2}]";
                if (t.Args is [(int)Precision.Float16])
                    return InHalf(In(0), Of(0), In(1), Of(1), sizes, contracting);
                return Let(
                    $"stablehlo.dot_general {In(0)}, {In(1)}, {contracting} : " +
                    $"({Type(Of(0))}, {Type(Of(1))}) -> {Type(sizes)}");
            }
            case Op.Conv:
            {
                int padding = t.Args[1];
                return Convolve(In(0), Of(0), In(1), Of(1), sizes, t.Args[0], (padding, padding), (padding, padding), 1, t.Args[2], t.Args[3]);
            }
            case Op.ConvInput:
            {
                // The gradient of Conv for the images: a convolution of the result spread out, with the filters turned
                // around, and in and out changed over within each group.
                int[] f = Of(1), a = Of(0);
                int stride = t.Args[0], padding = t.Args[1], dilation = t.Args[2], groups = t.Args[3];
                int[] grouped = [groups, f[0] / groups, f[1], f[2], f[3]], changed = [f[1] * groups, f[0] / groups, f[2], f[3]];
                string back = Let($"stablehlo.reverse {In(1)}, dims = [2, 3] : {Type(f)}");
                string turned = Turn(Reshape(back, f, grouped), grouped, 0, 2, 1, 3, 4);
                string filters = Reshape(turned, [groups, f[1], f[0] / groups, f[2], f[3]], changed);
                (int, int) Around(int axis)
                {
                    int reach = dilation * (f[axis] - 1), low = reach - padding;
                    return (low, sizes[axis] - ((a[axis] - 1) * stride + 1) - low + reach);
                }
                return Convolve(In(0), a, filters, changed, sizes, 1, Around(2), Around(3), stride, dilation, groups);
            }
            case Op.ConvWeight:
            {
                // The gradient of Conv for the filters: the images, with channels in the place of rows, convolved with
                // what comes back, spread apart by the stride, at every dilation'th place. Each group of the images is
                // beside the others in the place of channels, so that it meets its own filters.
                int[] x = Of(0), y = Of(1);
                int stride = t.Args[0], padding = t.Args[1], dilation = t.Args[2], groups = t.Args[3];
                int[] grouped = [x[0], groups, x[1] / groups, x[2], x[3]], beside = [x[1] / groups, groups * x[0], x[2], x[3]];
                string turned = Turn(Reshape(In(0), x, grouped), grouped, 2, 1, 0, 3, 4);
                string images = Reshape(turned, [x[1] / groups, groups, x[0], x[2], x[3]], beside);
                string back = Turn(In(1), y, 1, 0, 2, 3);
                (int, int) Around(int axis) => (padding, (sizes[axis] - 1) * dilation + (y[axis] - 1) * stride + 1 - x[axis] - padding);
                int[] result = [sizes[1], sizes[0], sizes[2], sizes[3]];
                string sums = Convolve(
                    images, beside, back, [y[1], y[0], y[2], y[3]], result, dilation, Around(2), Around(3), 1, stride, groups);
                return Turn(sums, result, 1, 0, 2, 3);
            }
            case Op.MaxPool:
                return LargestOfSquares(In(0), Of(0), t.Args[0]);
            case Op.MaxPoolBack:
            {
                int size = t.Args[0];
                int[] small = [sizes[0], sizes[1], sizes[2] / size, sizes[3] / size];
                int[] whole = [sizes[0], sizes[1], small[2] * size, small[3] * size];
                string Up(string v)
                {
                    int[] wide = [small[0], small[1], small[2], size, small[3], size];
                    return Reshape(Spread(v, small, wide, [0, 1, 2, 4]), wide, whole);
                }
                string images = Part(In(0), sizes, [0, 0, 0, 0], whole);
                // "Not below", so that a square with NaN gives its gradient to all.
                string below = Compare("LT", images, Up(In(1)), whole);
                string count = Squares("add", Select(below, Number(0, whole), Number(1, whole), whole), whole, size, 0);
                string share = Two("multiply", Two("divide", Number(1, small), count, small), In(2), small);
                string result = Select(below, Number(0, whole), Up(share), whole);
                return whole.SequenceEqual(sizes)
                    ? result
                    : Padded(result, whole, [0, 0, 0, 0], [0, 0, sizes[2] - whole[2], sizes[3] - whole[3]]);
            }
            case Op.Take:
            {
                int count = t.Inputs[1].Length, lines = Of(0)[0];
                CheckLines(scope, In(1), Of(1), lines);
                string rows = Gather(In(0), Of(0), Indices(In(1), Of(1)), count);
                return Reshape(rows, [count, Of(0)[1]], sizes);
            }
            case Op.AddAt:
            {
                int count = t.Inputs[1].Length;
                CheckLines(scope, In(1), Of(1), sizes[0]);
                string lines = Reshape(In(0), Of(0), [count, sizes[1]]);
                return Scatter(Number(0, sizes), Indices(In(1), Of(1)), lines, sizes, count, "%z");
            }
            case Op.Put:
            {
                int axis = t.Args[0], room = sizes[axis] - Of(1)[axis];
                string at = Reshape(In(2), Of(2), []);
                string good = Two("and",
                    Compare("EQ", Unary("floor", at, []), at, []),
                    Two("and", Compare("GE", at, Number(0), []), Compare("LE", at, Number(room), []), [], "i1"), [], "i1");
                Check(scope, good, [],
                    $"{Of(1)[axis]} places do not fit into the {sizes[axis]} of {t} from there on. Start at a whole number from 0 to {room}.");
                string position = Convert(at, [], "f32", "i32"), zero = Int(0);
                var starts = sizes.Select((_, d) => d == axis ? position : zero);
                return Let(
                    $"stablehlo.dynamic_update_slice {In(0)}, {In(1)}, {List(starts)} : " +
                    $"({Type(sizes)}, {Type(Of(1))}, {List(sizes.Select(_ => "tensor<i32>"))}) -> {Type(sizes)}");
            }
            case Op.FirstAt:
                return FirstAt(In(0), Of(0), sizes);
            case Op.Order:
                return Order(In(0), sizes);
            case Op.Attend:
                return Attend(t, scope);
            case Op.ClassLoss or Op.ClassLossBack:
                return ClassLines(t, scope);
            case Op.MatMulTransposed:
                return AsParts(t, scope, given => Tensor.MatMul(given[0], Tensor.Transpose(given[1])), t.Args is [(int)Precision.Float16]);
            case Op.ByteMatMul:
                return ByteMatMul(t, scope);
            case Op.While:
                return Loop(t, scope);
            default:
                throw new NotSupportedException($"The PJRT engine does not know {t.Op}.");
        }
    }

    /// <summary>
    /// The class loss and its gradient, as <see cref="PlainKernel"/> computes them. The place of the right class is found
    /// by comparing places with its number, inside the arithmetic on each number, where XLA holds no 1s and 0s for it.
    /// </summary>
    private string ClassLines(Tensor t, Scope scope)
    {
        int[] x = t.Inputs[0].Sizes;
        int width = x[^1], count = t.Inputs[1].Length;
        int[] lines = [count, width], one = [count], column = [count, 1];
        string scores = Reshape(scope[t.Inputs[0]], x, lines), classes = Reshape(scope[t.Inputs[1]], t.Inputs[1].Sizes, one);
        string whole = Compare("EQ", Unary("floor", classes, one), classes, one);
        string from = Compare("GE", classes, Number(-1, one), one), below = Compare("LT", classes, Number(width, one), one);
        Check(scope, Two("and", whole, Two("and", from, below, one, "i1"), one, "i1"), one, Tensor.NotAClass(width));
        string number = Convert(classes, one, "f32", "i32");
        string answered = Compare("GE", number, Int(0, one), one, "i32");

        // A NaN in a line makes its sum NaN, whatever the largest was taken to be.
        string largest = Reduce("maximum", scores, lines, [1], float.NegativeInfinity);
        string shifted = Two("subtract", scores, Spread(largest, one, lines, [0]), lines);
        string powers = Unary("exponential", shifted, lines);
        string sum = Reduce("add", powers, lines, [1], 0);
        if (t.Op == Op.ClassLoss)
        {
            string at = Let($"stablehlo.iota dim = 0 : {Type(column, "i32")}");
            string pairs = Let(
                $"stablehlo.concatenate {at}, {Reshape(number, one, column, "i32")}, dim = 1 : " +
                $"({Type(column, "i32")}, {Type(column, "i32")}) -> {Type([count, 2], "i32")}");
            string picked = Let(
                $"\"stablehlo.gather\"({shifted}, {pairs}) {{dimension_numbers = #stablehlo.gather<offset_dims = [], " +
                "collapsed_slice_dims = [0, 1], start_index_map = [0, 1], index_vector_dim = 1>, slice_sizes = array<i64: 1, 1>} : " +
                $"({Type(lines)}, {Type([count, 2], "i32")}) -> {Type(one)}");
            string lost = Two("subtract", Unary("log", sum, one), picked, one);
            return Reshape(Select(answered, lost, Number(0, one), one), one, t.Sizes);
        }
        string share = Two("divide", powers, Spread(sum, one, lines, [0]), lines);
        string places = Let($"stablehlo.iota dim = 1 : {Type(lines, "i32")}");
        string right = Compare("EQ", places, Spread(number, one, lines, [0], "i32"), lines, "i32");
        string off = Select(right, Two("subtract", share, Number(1, lines), lines), share, lines);
        string weight = Spread(Reshape(scope[t.Inputs[2]], t.Inputs[2].Sizes, one), one, lines, [0]);
        string weighted = Two("multiply", off, weight, lines);
        return Reshape(Select(Spread(answered, one, lines, [0], "i1"), weighted, Number(0, lines), lines), lines, t.Sizes);
    }

    /// <summary>A call of the C# of a user's operation. See <see cref="UserOperations"/>.</summary>
    private string Call(Tensor t, Scope scope)
    {
        var operation = (UserOperation)t.Operation;
        _calls.Add(operation);
        string values = string.Join(", ", t.Inputs.Select(x => scope[x]));
        string types = string.Join(", ", t.Inputs.Select(x => Type(x.Sizes)));
        return Let($"stablehlo.custom_call @{UserOperations.Handler}({values}) {{api_version = 4 : i32, " +
            // Below 0 says that other devices run it too, and may be waiting for this one.
            $"backend_config = {{operation = {(_mesh.Devices > 1 ? -1 : 1) * UserOperations.Id(operation)} : i64}}}} : ({types}) -> {Type(t.Sizes)}");
    }

    /// <summary>
    /// A matrix product of numbers in 16 bits, added up in 32. 16 bits reach from 2^-24 to 65504 only, so each row of the
    /// left and each column of the right is first multiplied by a power of two that brings its largest number to between
    /// 1 and 2, and the result is multiplied back. Without that, small gradients would be lost.
    /// </summary>
    private string InHalf(string a, int[] left, string b, int[] right, int[] sizes, string contracting)
    {
        var (rows, rowPower) = Scaled(a, left, left.Length - 1);
        var (columns, columnPower) = Scaled(b, right, right.Length - 2);
        string product = Let(
            $"stablehlo.dot_general {rows}, {columns}, {contracting} : ({Type(left, "f16")}, {Type(right, "f16")}) -> {Type(sizes)}");
        return Two("multiply", Two("multiply", product, Back(rowPower, left, left.Length - 1), sizes), Back(columnPower, right, right.Length - 2), sizes);

        (string Numbers, string Power) Scaled(string x, int[] shape, int along)
        {
            int[] one = [.. shape.Where((_, d) => d != along)], kept = [.. Enumerable.Range(0, shape.Length).Where(d => d != along)];
            string largest = Reduce("maximum", Unary("abs", x, shape), shape, [along], 0);
            // The exponent of the largest, taken from its bits, so that both powers are exact.
            string bits = Let($"stablehlo.bitcast_convert {largest} : ({Type(one)}) -> {Type(one, "i32")}");
            string exponent = Two("and", bits, Int(0x7F800000, one), one, "i32");
            exponent = Two("minimum", Two("maximum", exponent, Int(0x00800000, one), one, "i32"), Int(0x7E800000, one), one, "i32");
            string power = Let($"stablehlo.bitcast_convert {exponent} : ({Type(one, "i32")}) -> {Type(one)}");
            string inverse = Let(
                $"stablehlo.bitcast_convert {Two("subtract", Int(0x7F000000, one), exponent, one, "i32")} : ({Type(one, "i32")}) -> {Type(one)}");
            string near = Two("multiply", x, Spread(inverse, one, shape, kept), shape);
            return (Convert(near, shape, "f32", "f16"), power);
        }

        // One power for each row of the result, or for each column.
        string Back(string power, int[] shape, int along)
        {
            int n = sizes.Length;
            int[] one = [.. shape.Where((_, d) => d != along)];
            // Its axes are the leading ones, and then the rows of the left, or the columns of the right.
            int last = along == shape.Length - 1 ? n - 2 : n - 1;
            return Spread(power, one, sizes, [.. Enumerable.Range(0, n - 2), last]);
        }
    }

    /// <summary>
    /// XLA has no operation for attention, so it is its parts, as <see cref="Tensor.Shares"/> writes them, with the
    /// products in 16 bits if it may.
    /// </summary>
    private string Attend(Tensor t, Scope scope)
        // A block of queries at a time, so that the shares of all are never held together.
        => AsParts(t, scope, given =>
        {
            var parts = new List<Tensor>();
            foreach (var block in Tensor.QueryBlocks(given[0], given[1]))
                parts.Add(Tensor.MatMul(
                    Tensor.Shares(
                        given[0], given[1], t.Args[0] == 1, given.Length > 3 ? given[3] : null, block,
                        parts.Count == 0 ? [] : [parts[^1]]),
                    given[2]));
            return Tensor.Concat(-2, [.. parts]);
        }, half: t.Args[1] == (int)Precision.Float16);

    // An operation that is written as other operations.
    private string AsParts(Tensor t, Scope scope, Func<Tensor[], Tensor> parts, bool half)
    {
        Tensor[] given = [.. t.Inputs.Select(x => new Tensor(Op.Input, x.Sizes))];
        Tensor whole;
        using (var recording = new Recording(training: false) { Precision = half ? Precision.Float16 : Precision.Float32 })
        {
            whole = parts(given);
            recording.Complete();
        }

        var inner = new Scope(scope);
        for (int i = 0; i < given.Length; i++)
            inner[given[i]] = scope[t.Inputs[i]];
        foreach (var step in new Graph(given, [whole]).Steps)
            if (!given.Contains(step))
                inner[step] = Step(step, inner);
        return inner[whole];
    }

    /// <summary>The numbers of each line are sorted, and their places with them. NaN is after all.</summary>
    private string Order(string x, int[] sizes)
    {
        int length = sizes[^1];
        int[] lines = [Tensor.Count(sizes) / length, length];
        string keys = Reshape(x, sizes, lines), whole = Type(lines), places = Type(lines, "i32");
        string at = Let($"stablehlo.iota dim = 1 : {places}");
        string sorted = $"%{_last++}";
        _code.Append(
            $"{sorted}:2 = \"stablehlo.sort\"({keys}, {at}) ({{\n" +
            "^bb0(%a: tensor<f32>, %b: tensor<f32>, %i: tensor<i32>, %j: tensor<i32>):\n" +
            "%below = stablehlo.compare LT, %a, %b : (tensor<f32>, tensor<f32>) -> tensor<i1>\n" +
            "%number = stablehlo.compare EQ, %a, %a : (tensor<f32>, tensor<f32>) -> tensor<i1>\n" +
            "%none = stablehlo.compare NE, %b, %b : (tensor<f32>, tensor<f32>) -> tensor<i1>\n" +
            "%before = stablehlo.and %number, %none : tensor<i1>\n" +
            "%first = stablehlo.or %below, %before : tensor<i1>\n" +
            "stablehlo.return %first : tensor<i1>\n" +
            $"}}) {{dimension = 1 : i64, is_stable = true}} : ({whole}, {places}) -> ({whole}, {places})\n");
        return Reshape(Convert($"{sorted}#1", lines, "i32", "f32"), lines, sizes);
    }

    private string Constant(float[] numbers, int[] sizes)
    {
        var bytes = new byte[numbers.Length * sizeof(float)];
        for (int i = 0; i < numbers.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), numbers[i]);
        // One number is written as that number; more in the form of their bytes.
        return numbers.Length == 1
            ? Number(numbers[0], sizes)
            : Let($"stablehlo.constant dense<\"0x{System.Convert.ToHexString(bytes)}\"> : {Type(sizes)}");
    }

    /// <summary>
    /// The numbers are sorted, those of the same in the order of their places. Then each one is looked for, by halving
    /// steps, so all take the same few rounds: the first place among those of the same is its answer.
    /// </summary>
    private string FirstAt(string x, int[] from, int[] sizes)
    {
        int count = Tensor.Count(from);
        int[] flat = [count];
        string keys = Convert(Reshape(x, from, flat), flat, "f32", "i32");
        string places = Let($"stablehlo.iota dim = 0 : {Type(flat, "i32")}");
        string integers = Type(flat, "i32");
        string sorted = $"%{_last++}";
        _code.Append(
            $"{sorted}:2 = \"stablehlo.sort\"({keys}, {places}) ({{\n" +
            "^bb0(%a: tensor<i32>, %b: tensor<i32>, %c: tensor<i32>, %d: tensor<i32>):\n" +
            "%z = stablehlo.compare LT, %a, %b : (tensor<i32>, tensor<i32>) -> tensor<i1>\n" +
            $"stablehlo.return %z : tensor<i1>\n}}) {{dimension = 0 : i64, is_stable = true}} : ({integers}, {integers}) -> ({integers}, {integers})\n");

        int[] column = [count, 1];
        string below = Int(0, flat);
        for (int step = 1 << BitOperations.Log2((uint)count); step > 0; step >>= 1)
        {
            // Whether the number at below + step, counted from 1, is still less than the one looked for.
            string next = Two("add", below, Int(step, flat), flat, "i32");
            string there = Two("subtract", next, Int(1, flat), flat, "i32");
            string number = Gather($"{sorted}#0", flat, Reshape(there, flat, column, "i32"), count, "i32");
            string less = Two("and", Compare("LE", next, Int(count, flat), flat, "i32"), Compare("LT", number, keys, flat, "i32"), flat, "i1");
            below = Select(less, next, below, flat, "i32");
        }
        string first = Gather($"{sorted}#1", flat, Reshape(below, flat, column, "i32"), count, "i32");
        return Reshape(Convert(first, flat, "i32", "f32"), flat, sizes);
    }

    private string ByteMatMul(Tensor t, Scope scope)
    {
        int[] x = t.Inputs[0].Sizes, sizes = t.Sizes;
        int rows = x[0];
        int[] one = [rows];
        string a = scope[t.Inputs[0]];
        string largest = Largest(Unary("abs", a, x), x, [1]);
        string finite = Let($"stablehlo.is_finite {largest} : ({Type(one)}) -> {Type(one, "i1")}");
        // As Ternary.Step: not below the smallest normal number.
        string step = Two("multiply", largest, Number(1f / 127, one), one);
        step = Select(Compare("GE", step, Number(1.17549435e-38f, one), one), step, Number(1, one), one);
        string factor = Spread(Two("divide", Number(1, one), step, one), one, x, [0]);
        string bytes = Unary("round_nearest_even", Two("multiply", a, factor, x), x);
        bytes = Two("minimum", Two("maximum", bytes, Number(-127, x), x), Number(127, x), x);
        // Of the bytes of a row, those that go with the rows of the matrix that this device has.
        int[] bytesOf = x;
        var shared = new List<int>(); // the directions along which the rows of the matrix are split
        if (t.Moving is { } cut)
            for (int d = 0; d < cut.To.Rank; d++)
                if (cut.To[d].On(0))
                {
                    bytes = Mine(bytes, bytesOf, d, Entry.Split(1, cut.To[d].Cut!));
                    bytesOf = With(bytesOf, 1, cut.To[d].Cut!.Longest);
                    shared.Add(d);
                }
        string sums = Let(
            $"stablehlo.dot_general {bytes}, {scope[t.Inputs[1]]}, contracting_dims = [1]x[0] : ({Type(bytesOf)}, {Type(t.Inputs[1].Sizes)}) -> {Type(sizes)}");
        // Each device has a part of every sum. Added up here, while they are whole numbers and so exact, the result has
        // the bits of one device: rounded parts would not.
        if (shared.Count > 0)
            sums = AmongDevices(sums, sizes, "add", _mesh.Groups([.. shared]));
        string result = Two("multiply", sums, Spread(step, one, sizes, [0]), sizes);
        // A ternary matrix is given as -1, 0 and 1, so that its scale comes last, as in the built-in engine.
        if (t.Inputs[1].Type == ElementType.Ternary)
        {
            var leaf = t.Inputs[1];
            while (leaf.Op is Op.Move or Op.Clear)
                leaf = leaf.Inputs[0];
            result = Two("multiply", result, Spread(scope[_scales[leaf]], [], sizes, []), sizes);
        }
        // -0, which changes no number, added so that XLA cannot make one operation of the product above and of an addition
        // that follows, as in Weight.Multiply while it trains.
        result = Two("add", result, Spread(Two("multiply", largest, Number(-0f, one), one), one, sizes, [0]), sizes);
        string bad = Spread(finite, one, sizes, [0], "i1");
        return Select(bad, result, Number(float.NaN, sizes), sizes);
    }

    /// <summary>
    /// A loop is a while of StableHLO. Beside its list it carries whether to go on, which is worked out after each
    /// round, and the flag of the checks in it.
    /// </summary>
    private string Loop(Tensor t, Scope scope)
    {
        var (going, body, _) = t.Loop!;
        int[] sizes = t.Sizes;

        Scope Inside(Graph graph, string list)
        {
            var inner = new Scope(scope);
            inner[graph.Inputs[0]] = list;
            for (int i = 1; i < graph.Inputs.Length; i++)
                inner[graph.Inputs[i]] = scope[t.Inputs[i]];
            foreach (var step in graph.Steps)
                if (!graph.Inputs.Contains(step))
                    inner[step] = Step(step, inner);
            return inner;
        }

        (string Go, Scope Scope) Going(string list)
        {
            var inner = Inside(going, list);
            var answer = going.Outputs[0];
            string go = Reshape(inner[answer], answer.Sizes, []);
            return (Compare("GT", go, Number(0), []), inner);
        }

        string start = scope[t.Inputs[0]];
        var (first, atStart) = Going(start);
        string flag = atStart.Flag ?? Int(0);

        string name = $"%{_last++}", now = $"%list{_last}", goOn = $"%go{_last}", failed = $"%flag{_last}";
        _code.Append(
            $"{name}:3 = stablehlo.while({now} = {start}, {goOn} = {first}, {failed} = {flag}) : {Type(sizes)}, tensor<i1>, tensor<i32>\n" +
            $"cond {{\nstablehlo.return {goOn} : tensor<i1>\n}} do {{\n");
        var round = Inside(body, now);
        var result = body.Outputs[0];
        string next = Reshape(round[result], result.Sizes, sizes);
        var (again, after) = Going(next);
        string worst = failed;
        foreach (var one in new[] { round.Flag, after.Flag })
            if (one is not null)
                worst = Two("maximum", worst, one, [], "i32");
        _code.Append($"stablehlo.return {next}, {again}, {worst} : {Type(sizes)}, tensor<i1>, tensor<i32>\n}}\n");

        if (_checks.Count > 0)
            scope.Flag = scope.Flag is null ? $"{name}#2" : Two("maximum", scope.Flag, $"{name}#2", [], "i32");
        return $"{name}#0";
    }
}
