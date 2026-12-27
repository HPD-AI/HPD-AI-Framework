namespace HPD.ML.NeuralNetworks.Mkl;

using HPD.ML.NeuralNetworks.Mkl.Native;

/// <summary>
/// The float matrix product by Intel oneMKL, into memory the engine planned. MKL adds up in another order than the
/// built-in kernels, and may do so differently on another processor or number of cores, so its results are close to
/// theirs but not the same bits. So it is not used inside a loop.
/// </summary>
/// <param name="least">Below this many multiplications for each matrix the built-in kernel is taken.</param>
internal sealed class MklKernel(long least = MklKernel.LeastWork) : IKernel
{
    /// <summary>Chosen from measurements: below it, calling MKL gains nothing over the built-in loops.</summary>
    public const long LeastWork = 4000;

    public string Name => "mkl";

    public bool SameBits => false;

    public bool Accepts(Tensor node, Processor processor)
    {
        // A product that is asked for in 8 bits is left to the built-in kernel that does it.
        if (node.Op != Op.MatMul || !Kernels.IsFloat(node) || Int8Kernel.Takes(node))
            return false;
        // Before the size is looked at, so that a missing library is told at the first step, whatever its sizes.
        MklLibrary.Load();
        return (long)node.Sizes[^2] * node.Inputs[0].Sizes[^1] * node.Sizes[^1] >= least;
    }

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new MklPlan(node, mostTiles);
}

/// <summary>
/// The engine has threads and so has MKL, and both at once get in each other's way. So MKL's are not used: each call
/// runs on the thread that makes it, and a product that is worth several cores is divided among those of this engine,
/// by matrices, or by rows or columns of each. MKL's own division waits for all of its threads, which takes many times
/// as long as the product when other work holds a core.
/// </summary>
internal sealed class MklPlan : IKernelPlan
{
    // Below this many multiplications for each part, telling another core costs more than it saves.
    private const long LeastWork = 250_000;

    // Columns are divided in multiples of this many, which also keeps two cores apart in what they write.
    private const int Block = Cores.Apart;

    private readonly int _matrices, _rows, _inner, _columns;
    private readonly int _slices, _parts; // of each matrix, and of all the work
    private readonly bool _byColumns;

    public MklPlan(Tensor tensor, int mostTiles)
    {
        int[] sizes = tensor.Sizes;
        (_rows, _inner, _columns) = (sizes[^2], tensor.Inputs[0].Sizes[^1], sizes[^1]);
        _matrices = tensor.Length / (_rows * _columns);
        long work = (long)_matrices * _rows * _inner * _columns;
        int wanted = (int)Math.Clamp(work / LeastWork, 1, mostTiles);
        // Enough whole matrices are the best parts. Otherwise each is cut across its longer side.
        _byColumns = _columns / Block > _rows;
        _slices = _matrices >= wanted ? 1 : Math.Min((wanted + _matrices - 1) / _matrices, _byColumns ? _columns / Block : _rows);
        _parts = (int)Math.Min(wanted, (long)_matrices * _slices);
        Sizes = new(0, 0, _parts);
    }

    public KernelSizes Sizes { get; }

    public bool Adds => true;

    public unsafe void Run(in KernelCall call, int part)
    {
        long items = (long)_matrices * _slices;
        long first = items * part / _parts, end = items * (part + 1) / _parts;
        fixed (float* a = call.A.Floats.AsSpan())
        fixed (float* b = call.B.Floats.AsSpan())
        fixed (float* c = call.Output.Floats.AsSpan())
        {
            // For this thread only, and put back, so that other users of MKL in the program keep their setting.
            int before = MklMethods.MKL_Set_Num_Threads_Local(1);
            for (long item = first; item < end; item++)
            {
                long m = item / _slices;
                int slice = (int)(item % _slices);
                float* left = a + m * _rows * _inner, right = b + m * _inner * _columns, result = c + m * _rows * _columns;
                int rows = _rows, columns = _columns;
                if (_byColumns)
                {
                    int blocks = _columns / Block;
                    int from = (int)((long)blocks * slice / _slices) * Block;
                    // The last slice has the rest too.
                    int to = slice == _slices - 1 ? _columns : (int)((long)blocks * (slice + 1) / _slices) * Block;
                    columns = to - from;
                    right += from;
                    result += from;
                }
                else
                {
                    int from = (int)((long)_rows * slice / _slices);
                    rows = (int)((long)_rows * (slice + 1) / _slices) - from;
                    left += (long)from * _inner;
                    result += (long)from * _columns;
                }
                MklMethods.cblas_sgemm(
                    CBLAS_LAYOUT.CblasRowMajor, CBLAS_TRANSPOSE.CblasNoTrans, CBLAS_TRANSPOSE.CblasNoTrans,
                    rows, columns, _inner, 1, left, _inner, right, _columns, call.Add ? 1 : 0, result, _columns);
            }
            MklMethods.MKL_Set_Num_Threads_Local(before);
        }
    }
}
