namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;

/// <summary>
/// MatMul and MatMulTransposed in 8 bits (<see cref="Precision.Int8"/>), where the right side is a weight. Each column of
/// the result is the products of the rows of the left with one line of the weight: a column of it in MatMul, and a line of
/// the table in MatMulTransposed. <see cref="Int8Products"/> says how the numbers are rounded and laid out.
/// </summary>
internal sealed class Int8Kernel : IKernel
{
    public string Name => "8-bit";

    /// <summary>Whether a product is asked for in 8 bits and has a weight to do it with.</summary>
    public static bool Takes(Tensor node)
        => node.Op is Op.MatMul or Op.MatMulTransposed && node.Args is [(int)Precision.Int8] && node.Inputs[1].Op == Op.Weight;

    public bool Accepts(Tensor node, Processor processor) => Takes(node) && Kernels.IsFloat(node);

    public int Prepares(Tensor node) => 1;

    // Rounding the weight again in every run would cost more than the product.
    public bool LaysOutAtOnce => true;

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new Int8Plan(node, mostTiles, prepared);
}

internal sealed class Int8Plan : IKernelPlan
{
    // Below this many multiplications, telling another core costs more than it saves.
    private const long LeastWork = 200_000;

    private readonly Int8Path _path;
    private readonly bool _turned, _prepared, _byRows;
    private readonly int _matrices, _rows, _inner, _lines;
    private readonly int _blocks, _panels, _parts;
    private readonly int _row;  // bytes of one rounded row
    private readonly long _laid; // bytes of the rounded weight

    public Int8Plan(Tensor node, int mostTiles, bool prepared, Int8Path? path = null)
    {
        _path = path ?? Int8Products.Best;
        _turned = node.Op == Op.MatMulTransposed;
        _prepared = prepared;
        int[] sizes = node.Sizes, left = node.Inputs[0].Sizes, right = node.Inputs[1].Sizes;
        _inner = left[^1];
        _lines = sizes[^1];
        _rows = _turned ? node.Length / _lines : sizes[^2];
        _matrices = node.Length / (_rows * _lines);
        _blocks = (_inner + Int8Products.Block - 1) / Int8Products.Block;
        _panels = (_lines + Int8Products.Lines - 1) / Int8Products.Lines;
        _row = Int8Products.RowBytes(_blocks);
        _laid = (long)_matrices * _panels * _blocks * Int8Products.BlockBytes;

        // Many rows are shared by rows, and few by the lines of the weight.
        long work = (long)_matrices * _rows * _inner * _lines;
        int wanted = (int)Math.Clamp(work / LeastWork, 1, mostTiles);
        int groups = _matrices * ((_rows + Int8Products.Rows - 1) / Int8Products.Rows);
        _byRows = groups >= wanted;
        _parts = _byRows ? wanted : Math.Min(wanted, (_panels + Int8Products.Abreast - 1) / Int8Products.Abreast);

        Layout = (_turned, _matrices, _inner, _lines);
        Sizes = new(_laid, (long)_matrices * _rows * _row + (prepared ? 0 : _laid), _parts);
    }

    public KernelSizes Sizes { get; }

    public object Layout { get; }

    public bool Reads(int input) => input == 0 || !_prepared;

    public void Prepare(StoredWeight weight, Span<byte> prepared)
    {
        var numbers = weight.Floats();
        var bytes = MemoryMarshal.AsMemory<byte>(Weights.Aligned(prepared.Length));
        if (Cores.ForEach(_matrices * _panels, p => Lay(numbers, bytes.Span, p)) is { } failed)
            throw failed.Error;
        bytes.Span.CopyTo(prepared);
    }

    /// <summary>One panel of the weight, rounded.</summary>
    private void Lay(ReadOnlySpan<float> weight, Span<byte> laid, int panel)
    {
        int matrix = panel / _panels, first = panel % _panels * Int8Products.Lines;
        weight = weight.Slice(matrix * _inner * _lines, _inner * _lines);
        // How far apart the numbers of a line are, and the lines.
        var (apart, next) = _turned ? (1, _inner) : (_lines, 1);
        Span<float> numbers = stackalloc float[Int8Products.Block];
        Span<sbyte> rounded = stackalloc sbyte[Int8Products.Block];
        for (int b = 0; b < _blocks; b++)
        {
            var block = laid.Slice((panel * _blocks + b) * Int8Products.BlockBytes, Int8Products.BlockBytes);
            var scales = MemoryMarshal.Cast<byte, float>(block[..Int8Products.ScaleBytes]);
            var values = block[Int8Products.ScaleBytes..];
            int from = b * Int8Products.Block, count = Math.Min(Int8Products.Block, _inner - from);
            for (int j = 0; j < Int8Products.Lines; j++)
            {
                numbers.Clear();
                if (first + j < _lines)
                    for (int k = 0; k < count; k++)
                        numbers[k] = weight[(from + k) * apart + (first + j) * next];
                scales[j] = Int8Products.Round(numbers, rounded);
                Int8Products.Place(_path, rounded, values, j);
            }
        }
    }

    public void Setup(in KernelCall call)
    {
        if (call.Prepared.IsEmpty)
        {
            var laid = call.Scratch.AsSpan();
            var bytes = MemoryMarshal.AsBytes(laid)[(_matrices * _rows * _row)..];
            for (int p = 0; p < _matrices * _panels; p++)
                Lay(call.B.Floats, bytes, p);
        }
        var rows = MemoryMarshal.AsBytes(call.Scratch.AsSpan());
        for (int r = 0; r < _matrices * _rows; r++)
            Int8Products.RoundRow(call.A.Floats.AsSpan(r * _inner, _inner), rows.Slice(r * _row, _row));
    }

    public void Run(in KernelCall call, int part)
    {
        var scratch = MemoryMarshal.AsBytes(call.Scratch.AsSpan());
        var laid = call.Prepared.IsEmpty ? scratch[(_matrices * _rows * _row)..] : call.Prepared.Span;
        int groups = (_rows + Int8Products.Rows - 1) / Int8Products.Rows;
        // The part of the rows of all matrices, or of the panels.
        int items = _byRows ? _matrices * groups : (_panels + Int8Products.Abreast - 1) / Int8Products.Abreast;
        int first = (int)((long)items * part / _parts), end = (int)((long)items * (part + 1) / _parts);
        for (int m = 0; m < _matrices; m++)
        {
            int row = 0, rows = _rows, panel = 0, panels = _panels;
            if (_byRows)
            {
                row = Math.Clamp(first - m * groups, 0, groups) * Int8Products.Rows;
                rows = Math.Min(_rows, Math.Clamp(end - m * groups, 0, groups) * Int8Products.Rows) - row;
            }
            else
            {
                panel = first * Int8Products.Abreast;
                panels = Math.Min(_panels, end * Int8Products.Abreast) - panel;
            }
            if (rows <= 0 || panels <= 0)
                continue;
            Int8Products.Multiply(
                _path,
                scratch.Slice((m * _rows + row) * _row, rows * _row),
                laid.Slice((m * _panels + panel) * _blocks * Int8Products.BlockBytes, panels * _blocks * Int8Products.BlockBytes),
                _blocks, rows, panels,
                call.Output.Floats.AsSpan((m * _rows + row) * _lines + panel * Int8Products.Lines),
                _lines, _lines - panel * Int8Products.Lines);
        }
    }
}
