namespace HPD.ML.NeuralNetworks;

/// <summary>Runs the processor code of a <see cref="TensorOperation"/> in the built-in engine.</summary>
internal sealed class UserKernel : IKernel
{
    public string Name => "user";

    public bool Accepts(Tensor node, Processor processor) => node.Op == Op.User;

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new UserPlan(node, mostTiles);
}

/// <summary>
/// The rows of the output are shared among the cores where every input that has that axis has it in front: the declaration
/// says that cut there, the results lie side by side.
/// </summary>
internal sealed class UserPlan : IKernelPlan
{
    // Below this many numbers, telling another core costs more than it saves.
    private const int LeastNumbers = 10_000;

    private readonly UserOperation _operation;
    private readonly string _names;
    private readonly int[][] _sizes; // for each part, how large each named axis is
    private readonly int[] _rows; // for each input, how many numbers one row has, or 0 if it is given whole
    private readonly int[] _first; // the first row of each part, and one more
    private readonly int _width; // how many numbers one row of the output has

    public UserPlan(Tensor node, int mostTiles)
    {
        _operation = (UserOperation)node.Operation;
        var shape = _operation.Shape;
        _names = shape.Names;
        char cut = shape.Result[0];
        int rows = node.Sizes[0];
        bool inFront = shape.Inputs.All(x => x.IndexOf(cut) <= 0) && shape.Inputs.Any(x => x[0] == cut);
        long numbers = node.Inputs.Sum(x => (long)x.Length) + node.Length;
        int parts = inFront ? (int)Math.Clamp(numbers / LeastNumbers, 1, Math.Min(rows, mostTiles)) : 1;

        _width = node.Length / rows;
        _rows = [.. node.Inputs.Select((x, i) => shape.Inputs[i][0] == cut ? x.Length / rows : 0)];
        _first = [.. Enumerable.Range(0, parts + 1).Select(p => (int)((long)rows * p / parts))];
        var whole = new int[_names.Length];
        for (int i = 0; i < node.Inputs.Length; i++)
            for (int d = 0; d < shape.Inputs[i].Length; d++)
                whole[_names.IndexOf(shape.Inputs[i][d])] = node.Inputs[i].Sizes[d];
        _sizes = new int[parts][];
        for (int p = 0; p < parts; p++)
        {
            _sizes[p] = [.. whole];
            _sizes[p][_names.IndexOf(cut)] = _first[p + 1] - _first[p];
        }
    }

    public KernelSizes Sizes => new(0, 0, _sizes.Length);

    public void Run(in KernelCall call, int part)
    {
        int first = _first[part], count = _first[part + 1] - first;
        _operation.Cpu(new OperationCall(
            Input(call.A.Floats, 0, first, count), Input(call.B.Floats, 1, first, count),
            Input(call.C.Floats, 2, first, count), Input(call.D.Floats, 3, first, count),
            call.Output.Floats.AsSpan(first * _width, count * _width), _names, _sizes[part]));
    }

    private ReadOnlySpan<float> Input(ArraySegment<float> all, int index, int first, int count)
        => index >= _rows.Length ? default
            : _rows[index] == 0 ? all
            : all.AsSpan(first * _rows[index], count * _rows[index]);
}
