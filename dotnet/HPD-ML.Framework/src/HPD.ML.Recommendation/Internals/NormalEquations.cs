namespace HPD.ML.Recommendation;

using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// The least squares problem of one user or one item: collects its rows, and solves it.
/// </summary>
/// <remarks>
/// <para>It is a symmetric matrix, of which only the part from the diagonal to the right is kept. The last column holds
/// the right side, and the last number of all the sum of the squared targets. So the elimination that Cholesky does also
/// solves half of the system, and leaves the loss in the last place, without another pass over the rows.</para>
/// <para>No step adds up along a vector, so the result does not depend on how wide the vectors of the machine are.</para>
/// </remarks>
internal sealed class NormalEquations
{
    /// <summary>Rows that are added at once, so that the matrix is loaded and stored less often.</summary>
    private const int Together = 4;

    private const double Rounding = 1e-13;

    private readonly int _unknowns, _width, _stride;
    private readonly double[] _matrix, _rows, _weighted, _diagonal;
    private int _waiting;

    /// <param name="unknowns">The numbers to find.</param>
    public NormalEquations(int unknowns)
    {
        (_unknowns, _width) = (unknowns, unknowns + 1);
        // Whole vectors are read and written from any place in a row, so there must be room for one more after its end.
        _stride = _width + Vector<double>.Count;
        // The rows after the matrix stay 0. They are read if fewer than four are left.
        _matrix = new double[(_width + Together) * _stride];
        _rows = new double[Together * _stride];
        _weighted = new double[Together * _stride];
        _diagonal = new double[unknowns];
    }

    /// <summary>Starts again with nothing, or with what another one collected.</summary>
    public void Clear(NormalEquations? from = null)
    {
        _waiting = 0;
        if (from is null)
            Array.Clear(_matrix);
        else
            from._matrix.CopyTo(_matrix, 0);
    }

    /// <summary>
    /// The place for the next row: the unknowns, and then the target. The caller fills it and
    /// <see cref="NextWeighted"/>, and then calls <see cref="Add()"/>.
    /// </summary>
    public Span<double> NextRow => _rows.AsSpan(_waiting * _stride, _width);

    /// <summary>
    /// The place for the same row times its weight. Only the products of the two are used, so the target can have a
    /// weight of its own.
    /// </summary>
    public Span<double> NextWeighted => _weighted.AsSpan(_waiting * _stride, _width);

    public void Add()
    {
        if (++_waiting == Together)
            AddWaiting();
    }

    private void AddWaiting()
    {
        for (int i = _waiting; i < Together; i++)
        {
            _rows.AsSpan(i * _stride, _width).Clear();
            _weighted.AsSpan(i * _stride, _width).Clear();
        }
        _waiting = 0;

        ref double rows = ref MemoryMarshal.GetArrayDataReference(_rows);
        for (int i = 0; i < _width; i++)
            AddProducts(ref _matrix[i * _stride], ref rows, i,
                _weighted[i], _weighted[i + _stride], _weighted[i + 2 * _stride], _weighted[i + 3 * _stride]);
    }

    /// <summary>Adds four rows, each times a factor, to a row of the matrix from its diagonal on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddProducts(ref double to, ref double rows, int from, double factor0, double factor1, double factor2, double factor3)
    {
        ref double row1 = ref Unsafe.Add(ref rows, _stride);
        ref double row2 = ref Unsafe.Add(ref row1, _stride);
        ref double row3 = ref Unsafe.Add(ref row2, _stride);
        Vector<double> all0 = new(factor0), all1 = new(factor1), all2 = new(factor2), all3 = new(factor3);
        for (int j = from; j < _width; j += Vector<double>.Count)
        {
            var sum = Vector.LoadUnsafe(ref to, (nuint)j);
            sum = Vector.FusedMultiplyAdd(all0, Vector.LoadUnsafe(ref rows, (nuint)j), sum);
            sum = Vector.FusedMultiplyAdd(all1, Vector.LoadUnsafe(ref row1, (nuint)j), sum);
            sum = Vector.FusedMultiplyAdd(all2, Vector.LoadUnsafe(ref row2, (nuint)j), sum);
            sum = Vector.FusedMultiplyAdd(all3, Vector.LoadUnsafe(ref row3, (nuint)j), sum);
            sum.StoreUnsafe(ref to, (nuint)j);
        }
    }

    /// <summary>Adds what another one collected.</summary>
    public void Add(NormalEquations other)
    {
        other.Finish();
        for (int i = 0; i < _matrix.Length; i++)
            _matrix[i] += other._matrix[i];
    }

    /// <summary>Adds the rows that are still waiting.</summary>
    public void Finish()
    {
        if (_waiting > 0)
            AddWaiting();
    }

    /// <summary>
    /// Finds the numbers with the smallest loss: the squared errors, plus <paramref name="ridge"/> times each squared
    /// number. What was collected is gone after it.
    /// </summary>
    /// <returns>That loss, with the part that comes from the ridge.</returns>
    public double Solve(double ridge, Span<double> solution)
    {
        Finish();
        for (int i = 0; i < _unknowns; i++)
            _diagonal[i] = _matrix[i * _stride + i] += ridge;

        for (int first = 0; first < _unknowns; first += Together)
        {
            int end = Math.Min(first + Together, _unknowns);
            for (int pivot = first; pivot < end; pivot++)
                Eliminate(first, pivot);

            // The rows below are changed by all of these pivots at once.
            ref double pivots = ref _matrix[first * _stride];
            for (int i = end; i < _width; i++)
                AddProducts(ref _matrix[i * _stride], ref pivots, i,
                    -_matrix[first * _stride + i],
                    first + 1 < end ? -_matrix[(first + 1) * _stride + i] : 0,
                    first + 2 < end ? -_matrix[(first + 2) * _stride + i] : 0,
                    first + 3 < end ? -_matrix[(first + 3) * _stride + i] : 0);
        }

        for (int i = _unknowns - 1; i >= 0; i--)
        {
            var row = _matrix.AsSpan(i * _stride, _width);
            double rest = row[_unknowns];
            for (int j = i + 1; j < _unknowns; j++)
                rest -= row[j] * solution[j];
            solution[i] = row[i] > 0 ? rest / row[i] : 0;
        }
        return Math.Max(0, _matrix[_unknowns * _stride + _unknowns]);
    }

    /// <summary>Changes a row by the pivots from <paramref name="first"/> on that are above it, and divides it by its own.</summary>
    private void Eliminate(int first, int pivot)
    {
        ref double row = ref _matrix[pivot * _stride];
        for (int above = first; above < pivot; above++)
        {
            ref double other = ref _matrix[above * _stride];
            var factor = new Vector<double>(-Unsafe.Add(ref other, pivot));
            for (int j = pivot; j < _width; j += Vector<double>.Count)
                Vector.FusedMultiplyAdd(factor, Vector.LoadUnsafe(ref other, (nuint)j), Vector.LoadUnsafe(ref row, (nuint)j))
                    .StoreUnsafe(ref row, (nuint)j);
        }

        // Nothing but rounding is left if the ridge is too small to be noticed. This unknown then follows from the
        // others, and may as well be 0.
        double diagonal = Unsafe.Add(ref row, pivot);
        if (!(diagonal > _diagonal[pivot] * Rounding))
        {
            _matrix.AsSpan(pivot * _stride + pivot, _width - pivot).Clear();
            return;
        }
        var root = new Vector<double>(Math.Sqrt(diagonal));
        for (int j = pivot; j < _width; j += Vector<double>.Count)
            (Vector.LoadUnsafe(ref row, (nuint)j) / root).StoreUnsafe(ref row, (nuint)j);
    }
}
