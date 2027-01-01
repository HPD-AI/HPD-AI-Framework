namespace HPD.ML.NeuralNetworks;

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// What the numbers of a weight or state are before any training. A layer says it where it makes the weight,
/// <c>new Weight(Start.Zeros)</c>, and you can choose another until it has numbers: <c>net.Output.Weights.Start = Start.Zeros</c>.
/// </summary>
/// <remarks>
/// <para>
/// Random numbers come from the seed and from the name the weight is saved under in its network, not from the order in
/// which the weights are made. So adding a layer does not change the numbers of the others, and the fit and a
/// <see cref="Step"/> with the same seed give a network the same numbers.
/// </para>
/// <para>
/// <see cref="Glorot"/>, <see cref="He"/> and <see cref="LeCun"/> look at how many numbers go into and come out of the
/// layer. A matrix is inputs by outputs, as that of <see cref="Dense"/>. With more axes, as the filters of
/// <see cref="Conv2D"/>, the shape is outputs, inputs and then the size of a filter, which multiplies both. A single
/// row of numbers counts as a matrix with one output.
/// </para>
/// </remarks>
public sealed record Start
{
    private enum Kind { Zeros, Ones, Constant, Uniform, Normal, TruncatedNormal, Glorot, He, LeCun, Orthogonal, From }

    // The standard deviation of a normal distribution with standard deviation 1 that is cut at 2.
    private const float SpreadOfCut = 0.87962566103423978f;

    private readonly Kind _kind;
    private readonly float _value;
    private readonly Func<IReadOnlyList<int>, float[]>? _numbers;

    private Start(Kind kind, float value = 0, Func<IReadOnlyList<int>, float[]>? numbers = null)
        => (_kind, _value, _numbers) = (kind, value, numbers);

    /// <summary>All 0.</summary>
    public static Start Zeros { get; } = new(Kind.Zeros);

    /// <summary>All 1.</summary>
    public static Start Ones { get; } = new(Kind.Ones);

    /// <summary>
    /// Random, evenly between -limit and limit, with limit = √(6 / (inputs + outputs)): what goes through a layer then
    /// keeps about the same size, forwards and backwards. It is what a <see cref="Weight"/> starts with unless it says
    /// otherwise.
    /// </summary>
    public static Start Glorot { get; } = new(Kind.Glorot);

    /// <summary>Random, evenly spread, with standard deviation √(2 / inputs), for layers followed by Relu.</summary>
    public static Start He { get; } = new(Kind.He);

    /// <summary>Random, evenly spread, with standard deviation √(1 / inputs).</summary>
    public static Start LeCun { get; } = new(Kind.LeCun);

    /// <summary>All the same number.</summary>
    public static Start Constant(float value) => new(Kind.Constant, Finite(value, nameof(value)));

    /// <summary>Random, evenly between -limit and limit. The standard deviation is limit / √3.</summary>
    public static Start Uniform(float limit) => new(Kind.Uniform, NotNegative(limit, nameof(limit)));

    /// <summary>Random, from a normal distribution with average 0 and this standard deviation.</summary>
    public static Start Normal(float std) => new(Kind.Normal, NotNegative(std, nameof(std)));

    /// <summary>
    /// As <see cref="Normal"/>, but no number is further from 0 than 2 standard deviations of the distribution that is
    /// cut. That one is made wider to make up for the cut, so that the numbers have the standard deviation std.
    /// </summary>
    public static Start TruncatedNormal(float std) => new(Kind.TruncatedNormal, NotNegative(std, nameof(std)));

    /// <summary>
    /// A random matrix whose rows, or whose columns if there are fewer, are at right angles to each other and have the
    /// length gain. Filters are seen as one row per filter. It needs two or more axes.
    /// </summary>
    public static Start Orthogonal(float gain = 1) => new(Kind.Orthogonal, Finite(gain, nameof(gain)));

    /// <summary>
    /// Numbers of your own: the function gets the shape of the weight and gives all its numbers, row after row. It must
    /// give the same numbers each time if fits with one seed shall give the same model.
    /// </summary>
    public static Start From(Func<IReadOnlyList<int>, float[]> numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        return new(Kind.From, numbers: numbers);
    }

    /// <summary>Whether it is not one number repeated: what makes a weight of a layer one that decays.</summary>
    internal bool Varies => _kind is not (Kind.Zeros or Kind.Ones or Kind.Constant);

    public override string ToString() => _kind switch
    {
        Kind.Constant or Kind.Uniform or Kind.Normal or Kind.TruncatedNormal or Kind.Orthogonal
            => FormattableString.Invariant($"{_kind}({_value:R})"),
        _ => _kind.ToString()
    };

    /// <summary>The numbers of a weight of this shape.</summary>
    /// <param name="draw">What its random numbers have in common.</param>
    internal float[] Numbers(int[] shape, ulong draw)
    {
        int length = Tensor.Count(shape);
        if (_kind == Kind.From)
        {
            var given = _numbers!([.. shape]);
            return given?.Length == length
                ? [.. given]
                : throw new InvalidOperationException(
                    $"The function of Start.From gave {given?.Length.ToString() ?? "no"} numbers for a weight of " +
                    $"{Tensor.Describe(shape)}, which has {length}.");
        }
        if (_kind == Kind.Orthogonal)
            return Orthogonal(shape, draw);

        // As a matrix of inputs by outputs, or filters of outputs by inputs.
        int around = shape.Length < 2 ? 1 : Tensor.Count(shape[2..]);
        int inputs = (shape.Length < 2 ? length : shape[shape.Length == 2 ? 0 : 1]) * around;
        int outputs = (shape.Length < 2 ? 1 : shape[shape.Length == 2 ? 1 : 0]) * around;

        float limit = _kind switch
        {
            Kind.Glorot => MathF.Sqrt(6f / (inputs + outputs)),
            Kind.He => MathF.Sqrt(6f / inputs),
            Kind.LeCun => MathF.Sqrt(3f / inputs),
            _ => _value
        };
        var data = new float[length];
        for (int i = 0; i < data.Length; i++)
            data[i] = _kind switch
            {
                Kind.Zeros => 0,
                Kind.Ones => 1,
                Kind.Constant => _value,
                Kind.Normal => SeededRandom.Normal(draw, (ulong)i) * _value,
                Kind.TruncatedNormal => Cut(draw, (ulong)i) * (_value / SpreadOfCut),
                _ => (SeededRandom.Uniform(draw, (ulong)i) * 2 - 1) * limit
            };
        return data;
    }

    // A normal number from -2 to 2: drawn again until it is one.
    private static float Cut(ulong draw, ulong position)
    {
        float number = SeededRandom.Normal(draw, position);
        for (ulong again = 0; MathF.Abs(number) > 2; again++)
            number = SeededRandom.Normal(SeededRandom.Bits(draw, again), position);
        return number;
    }

    private float[] Orthogonal(int[] shape, ulong draw)
    {
        if (shape.Length < 2)
            throw new InvalidOperationException(
                $"Start.Orthogonal is for matrices and filters, not for a weight of {Tensor.Describe(shape)}.");
        int rows = shape[0], columns = Tensor.Count(shape[1..]);
        bool byRows = rows <= columns;
        int count = byRows ? rows : columns, size = byRows ? columns : rows;

        var vectors = new double[count][];
        for (int v = 0; v < count; v++)
        {
            var vector = vectors[v] = new double[size];
            for (int i = 0; i < size; i++)
                vector[i] = SeededRandom.Normal(draw, (ulong)((long)v * size + i));

            // Gram-Schmidt, twice, which is as exact as doubles are.
            for (int again = 0; again < 2; again++)
                for (int earlier = 0; earlier < v; earlier++)
                {
                    var other = vectors[earlier];
                    double along = 0;
                    for (int i = 0; i < size; i++)
                        along += vector[i] * other[i];
                    for (int i = 0; i < size; i++)
                        vector[i] -= along * other[i];
                }

            double square = 0;
            for (int i = 0; i < size; i++)
                square += vector[i] * vector[i];
            double length = Math.Sqrt(square);
            for (int i = 0; i < size; i++)
                vector[i] /= length;
        }

        var data = new float[rows * columns];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < columns; c++)
                data[r * columns + c] = (float)(_value * (byRows ? vectors[r][c] : vectors[c][r]));
        return data;
    }

    private static float Finite(float value, string name)
        => float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(name, value, "It must be a finite number.");

    private static float NotNegative(float value, string name)
        => value >= 0 && float.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(name, value, "It cannot be negative, NaN or infinite.");

    /// <summary>
    /// Gives each of these its first numbers. The one way it is done, by a <see cref="Step"/> and by a fit.
    /// </summary>
    /// <param name="stored">What has a shape and no numbers yet.</param>
    /// <param name="seed">The seed of the step or fit.</param>
    /// <param name="networks">
    /// The modules whose names the random numbers come from, the network of a fit first, and in your own step those that
    /// it calls from outside all others. A later one whose weight has a name that an earlier one has, such as two networks
    /// of one class in one step, does not get the same numbers.
    /// </param>
    /// <param name="loose">How many weights outside all of them have had numbers: they are told apart by this order.</param>
    internal static void Give(IEnumerable<Stored> stored, int seed, IEnumerable<Module> networks, ref int loose)
    {
        Stored[] wanted = [.. stored];
        if (wanted.Length == 0)
            return;
        var names = new Dictionary<Stored, string>();
        var taken = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var network in networks)
            foreach (var (name, one) in network.Numbers())
            {
                if (names.ContainsKey(one))
                    continue;
                int before = taken.GetValueOrDefault(name);
                taken[name] = before + 1;
                names[one] = before == 0 ? name : $"{name}\0{before}";
            }

        // All made before any is held, so that a function that fails leaves no weight with numbers.
        var made = new List<(Stored, float[])>();
        int next = loose;
        foreach (var one in wanted)
        {
            // What an optimizer remembers starts at 0, and takes no place in the order.
            string name = one.IsMemory ? "" : names.TryGetValue(one, out var known) ? known : $"\0{next++}";
            ulong path = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
            made.Add((one, one.Start.Numbers(one.Leaf!.Sizes, SeededRandom.Draw(seed, path, 0x5354415254))));
        }
        foreach (var (one, numbers) in made)
            one.Restore(numbers);
        loose = next;
    }
}
