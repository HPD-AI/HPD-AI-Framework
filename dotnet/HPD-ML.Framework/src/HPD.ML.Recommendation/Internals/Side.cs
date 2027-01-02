namespace HPD.ML.Recommendation;

/// <summary>All users, or all items: their training rows, and what is learned for each one.</summary>
internal sealed class Side
{
    private readonly bool _hasBias;

    /// <param name="pairs">The rows of each one.</param>
    /// <param name="factorCount">The factors of each one.</param>
    /// <param name="ridge">How strongly the numbers of each one are kept small.</param>
    /// <param name="hasBias">True if each one also has a bias.</param>
    public Side(IPairRows pairs, int factorCount, double[] ridge, bool hasBias)
    {
        (Pairs, FactorCount, Ridge, _hasBias) = (pairs, factorCount, ridge, hasBias);
        Width = factorCount + (hasBias ? 1 : 0);
        if ((long)pairs.Count * Width > Array.MaxLength)
            throw new InvalidOperationException(
                $"{pairs.Count} users or items with {factorCount} factors each are more numbers than fit in one array. Use fewer Factors.");
        Numbers = new double[pairs.Count * Width];
    }

    public IPairRows Pairs { get; }
    public int Count => Pairs.Count;
    public int FactorCount { get; }
    public double[] Ridge { get; }

    /// <summary>The numbers of each one: its factors, and then its bias if it has one.</summary>
    public int Width { get; }

    public double[] Numbers { get; private set; }

    public Span<double> this[int one] => Numbers.AsSpan(one * Width, Width);

    /// <summary>
    /// Small random factors to start with. They only must not be the same for all, because equal factors stay equal.
    /// </summary>
    public void Start(Random random)
    {
        double size = 1 / Math.Sqrt(FactorCount);
        for (int one = 0; one < Count; one++)
            foreach (ref double factor in this[one][..FactorCount])
                factor = (random.NextDouble() - 0.5) * size;
    }

    /// <summary>What it costs that the numbers are not 0.</summary>
    public double Penalty()
    {
        double sum = 0;
        for (int one = 0; one < Count; one++)
        {
            double squares = 0;
            foreach (double number in this[one])
                squares += number * number;
            sum += Ridge[one] * squares;
        }
        return sum;
    }

    public double[] Copy() => [.. Numbers];

    public void Restore(double[] numbers) => Numbers = numbers;

    public float[] Factors(double scale)
    {
        var factors = new float[Count * FactorCount];
        for (int one = 0; one < Count; one++)
            for (int i = 0; i < FactorCount; i++)
                factors[one * FactorCount + i] = (float)(this[one][i] * scale);
        return factors;
    }

    public float[] Biases(double scale)
    {
        var biases = new float[_hasBias ? Count : 0];
        for (int one = 0; one < biases.Length; one++)
            biases[one] = (float)(this[one][FactorCount] * scale);
        return biases;
    }
}
