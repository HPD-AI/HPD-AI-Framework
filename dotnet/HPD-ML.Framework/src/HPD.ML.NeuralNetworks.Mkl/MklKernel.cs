namespace HPD.ML.NeuralNetworks.Mkl;

using HPD.ML.NeuralNetworks.Mkl.Native;

/// <summary>
/// The float matrix product by Intel oneMKL, into memory the engine planned. MKL adds up in another order than the
/// built-in kernels, and may do so differently on another processor or number of cores, so its results are close to
/// theirs but not the same bits.
/// </summary>
/// <param name="least">Below this many multiplications for each matrix the built-in kernel is taken.</param>
internal sealed class MklKernel(long least = MklKernel.LeastWork) : IKernel
{
    /// <summary>Chosen from measurements: below it, calling MKL gains nothing over the built-in loops.</summary>
    public const long LeastWork = 0;

    public string Name => "mkl";

    public bool Accepts(Tensor node, Processor processor)
    {
        if (node.Op != Op.MatMul || !Kernels.IsFloat(node))
            return false;
        // Before the size is looked at, so that a missing library is told at the first step, whatever its sizes.
        MklLibrary.Load();
        return (long)node.Sizes[^2] * node.Inputs[0].Sizes[^1] * node.Sizes[^1] >= least;
    }

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new MklPlan(node, mostTiles);
}

/// <summary>
/// The engine has threads and so has MKL. One large product is called from one thread and MKL divides it. Where this
/// engine divides the work, over many matrices or because other cores do other rows, each call uses one MKL thread.
/// </summary>
internal sealed class MklPlan : IKernelPlan
{
    private readonly int _matrices, _rows, _inner, _columns;
    private readonly int _parts, _threads;

    public MklPlan(Tensor tensor, int mostTiles)
    {
        int[] sizes = tensor.Sizes;
        (_rows, _inner, _columns) = (sizes[^2], tensor.Inputs[0].Sizes[^1], sizes[^1]);
        _matrices = tensor.Length / (_rows * _columns);
        // With a matrix for every core, or nearly, dividing them among the cores beats dividing each one.
        bool divided = mostTiles > 1 && _matrices >= Cores.Count;
        _parts = divided ? Math.Min(_matrices, mostTiles) : 1;
        _threads = divided || mostTiles == 1 ? 1 : Cores.Count;
        Sizes = new(0, 0, _parts);
    }

    public KernelSizes Sizes { get; }

    public bool Adds => true;

    public unsafe void Run(in KernelCall call, int part)
    {
        int first = (int)((long)_matrices * part / _parts), end = (int)((long)_matrices * (part + 1) / _parts);
        long left = (long)_rows * _inner, right = (long)_inner * _columns, result = (long)_rows * _columns;
        fixed (float* a = call.A.Floats.AsSpan())
        fixed (float* b = call.B.Floats.AsSpan())
        fixed (float* c = call.Output.Floats.AsSpan())
        {
            // For this thread only, and put back, so that other users of MKL in the program keep their setting.
            int before = MklMethods.MKL_Set_Num_Threads_Local(_threads);
            for (int m = first; m < end; m++)
                MklMethods.cblas_sgemm(
                    CBLAS_LAYOUT.CblasRowMajor, CBLAS_TRANSPOSE.CblasNoTrans, CBLAS_TRANSPOSE.CblasNoTrans,
                    _rows, _columns, _inner, 1, a + m * left, _inner, b + m * right, _columns,
                    call.Add ? 1 : 0, c + m * result, _columns);
            MklMethods.MKL_Set_Num_Threads_Local(before);
        }
    }
}
