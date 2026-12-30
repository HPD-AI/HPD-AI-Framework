namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;

/// <summary>
/// What reads a stored matrix in 8 or 4 bits (<see cref="SmallWeights"/>): the product with rows that it rounds to 8 bits
/// (<see cref="Int8Products"/>), the lines that Take picks, and Widen. The matrix is read as it is stored, so nothing is
/// made of it first.
/// </summary>
internal sealed class SmallKernel : IKernel
{
    public string Name => "small weights";

    public bool Accepts(Tensor node, Processor processor) => node.Op switch
    {
        Op.MatMul => Reads(node, 1, byRows: false),
        Op.MatMulTransposed => Reads(node, 1, byRows: true),
        Op.Take => Reads(node, 0, byRows: true),
        Op.Widen => SmallWeights.Is(node.Inputs[0].Type),
        _ => false
    };

    /// <summary>Whether this input of the node is a stored matrix whose lines are those that the node needs.</summary>
    public static bool Reads(Tensor node, int input, bool byRows)
        => node.Inputs[input] is { Op: Op.Weight } weight && SmallWeights.Is(weight.Type) && SmallWeights.ByRows(weight) == byRows;

    public int Prepares(Tensor node) => node.Op is Op.MatMul or Op.MatMulTransposed ? 1 : 0;

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared)
        => !prepared ? throw new NotSupportedException($"A matrix in {node.Inputs[Prepares(node)].Type} is only read frozen.")
            : node.Op is Op.MatMul or Op.MatMulTransposed ? new SmallProductPlan(node, mostTiles)
            : new SmallReadPlan(node, mostTiles);
}

/// <summary>Each column of the result is the products of the rows of the left with one line of the matrix.</summary>
internal sealed class SmallProductPlan : IKernelPlan
{
    // Below this many multiplications, telling another core costs more than it saves.
    private const long LeastWork = 200_000;

    private readonly Int8Path _path;
    private readonly ElementType _form;
    private readonly bool _byRows;
    private readonly int _rows, _inner, _lines;
    private readonly int _blocks, _panels, _parts;
    private readonly int _row;   // bytes of one rounded row
    private readonly int _panel; // bytes of one panel

    public SmallProductPlan(Tensor node, int mostTiles, Int8Path? path = null)
    {
        _path = path ?? Int8Products.Best;
        _form = node.Inputs[1].Type;
        _inner = node.Inputs[0].Sizes[^1];
        _lines = node.Sizes[^1];
        _rows = node.Length / _lines;
        _blocks = SmallWeights.Blocks(_inner);
        _panels = SmallWeights.Panels(_lines);
        _row = Int8Products.RowBytes(_blocks);
        _panel = _blocks * SmallWeights.BlockBytes(_form);

        // Many rows are shared by rows, and few by the lines of the matrix.
        long work = (long)_rows * _inner * _lines;
        int wanted = (int)Math.Clamp(work / LeastWork, 1, mostTiles);
        int groups = (_rows + Int8Products.Rows - 1) / Int8Products.Rows;
        _byRows = groups >= wanted;
        _parts = _byRows ? wanted : Math.Min(wanted, (_panels + Int8Products.Abreast - 1) / Int8Products.Abreast);

        Sizes = new((long)_panels * _panel, (long)_rows * _row, _parts);
    }

    public KernelSizes Sizes { get; }

    public bool TakesStored => true;

    public bool Reads(int input) => input == 0;

    public void Setup(in KernelCall call)
    {
        var rows = MemoryMarshal.AsBytes(call.Scratch.AsSpan());
        for (int r = 0; r < _rows; r++)
            Int8Products.RoundRow(call.A.Floats.AsSpan(r * _inner, _inner), rows.Slice(r * _row, _row));
    }

    public void Run(in KernelCall call, int part)
    {
        int row = 0, rows = _rows, panel = 0, panels = _panels;
        if (_byRows)
        {
            int groups = (_rows + Int8Products.Rows - 1) / Int8Products.Rows;
            row = (int)((long)groups * part / _parts) * Int8Products.Rows;
            rows = Math.Min(_rows, (int)((long)groups * (part + 1) / _parts) * Int8Products.Rows) - row;
        }
        else
        {
            int fours = (_panels + Int8Products.Abreast - 1) / Int8Products.Abreast;
            panel = (int)((long)fours * part / _parts) * Int8Products.Abreast;
            panels = Math.Min(_panels, (int)((long)fours * (part + 1) / _parts) * Int8Products.Abreast) - panel;
        }
        if (rows <= 0 || panels <= 0)
            return;
        Int8Products.Multiply(
            _path, _form,
            MemoryMarshal.AsBytes(call.Scratch.AsSpan()).Slice(row * _row, rows * _row),
            call.Prepared.Span.Slice(panel * _panel, panels * _panel),
            _blocks, rows, panels,
            call.Output.Floats.AsSpan(row * _lines + panel * Int8Products.Lines),
            _lines, _lines - panel * Int8Products.Lines);
    }
}

/// <summary>Widen, which gives the whole matrix as floats, and Take, which gives the rows that are asked for.</summary>
internal sealed class SmallReadPlan : IKernelPlan
{
    private readonly Tensor _weight;
    private readonly bool _take;
    private readonly int _width, _count, _parts; // of a picked row, how many are picked, and in how many parts

    public SmallReadPlan(Tensor node, int mostTiles)
    {
        _weight = node.Inputs[0];
        _take = node.Op == Op.Take;
        _width = node.Sizes[^1];
        _count = node.Length / _width;
        _parts = _take ? Math.Clamp(node.Length / 100_000, 1, mostTiles) : 1;
        Sizes = new(SmallWeights.Bytes(_weight), 0, _parts);
    }

    public KernelSizes Sizes { get; }

    public bool TakesStored => true;

    public bool Reads(int input) => input != 0;

    public void Run(in KernelCall call, int part)
    {
        var result = call.Output.Floats.AsSpan();
        if (!_take)
        {
            SmallWeights.Expand(_weight, call.Prepared.Span, result);
            return;
        }
        int lines = _weight.Sizes[0];
        for (int r = (int)((long)_count * part / _parts); r < (int)((long)_count * (part + 1) / _parts); r++)
        {
            SmallWeights.Line(_weight, call.Prepared.Span, PlainPlan.LineOf(call.B.Floats[r], lines), result.Slice(r * _width, _width));
        }
    }
}
