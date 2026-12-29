namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Steps that do the same to every row, such as those from one layer of an image network to the next. Each core takes a
/// few rows through all of them, while their numbers are still in the memory next to it. All rows of one step after
/// another would each time have to come from the slow memory again. A row gives the same bits alone and among others,
/// so this changes no result.
/// </summary>
internal sealed class Chain : IParts
{
    // About as many numbers as the memory next to a core holds.
    private const long NumbersAtOnce = 1 << 18;

    // Below this many numbers, all of them are there anyway.
    private const long LeastNumbers = 1 << 17;

    // A chain keeps all its values until its end, so in a deep network it must end some time.
    private const long MostNumbers = 1 << 24;

    private readonly Link[] _links;
    private readonly int _rows, _atOnce, _parts;
    private readonly long _own; // how much scratch each part has

    private Chain(IReadOnlyList<Tensor> steps, int[] places, int[][] inputs, IKernel[]? among = null)
    {
        _rows = steps[0].Sizes[0];
        _atOnce = (int)Math.Clamp(NumbersAtOnce / (steps.Sum(s => (long)s.Length) / _rows), 1, _rows);
        int rounds = (_rows + _atOnce - 1) / _atOnce, rest = _rows - (rounds - 1) * _atOnce;
        _parts = Math.Min(rounds, Cores.Count * 2);
        _links = [.. steps.Index().Where(s => s.Item.Op != Op.Reshape).Select(s =>
        {
            var divided = Divides(s.Item)!;
            Tensor most = Few(s.Item, divided, _atOnce);
            var kernel = Kernels.For(most, among);
            return new Link(
                places[s.Index], s.Item.Length / _rows, inputs[s.Index], [.. s.Item.Inputs.Zip(divided, (x, d) => d ? x.Length / _rows : 0)],
                s.Item, kernel.Name, kernel.Plan(most, mostTiles: 1, prepared: false), kernel.Plan(Few(s.Item, divided, rest), mostTiles: 1, prepared: false));
        })];
        _own = _links.Max(l => Math.Max(Floats(l.Most), Floats(l.Rest))) + Cores.Apart;
    }

    /// <summary>How much room it needs to work in, in numbers.</summary>
    public long Scratch => _own * _parts;

    public IEnumerable<(Tensor Node, string Kernel)> Taken => _links.Select(l => (l.Node, l.Kernel));

    private static long Floats(IKernelPlan plan) => (plan.Sizes.Scratch + 3) / sizeof(float);

    /// <param name="Step">Where its numbers are among the values.</param>
    /// <param name="Length">How many numbers a row has.</param>
    /// <param name="Inputs">The steps it reads.</param>
    /// <param name="Lengths">How many numbers a row of each has, or 0 if every row needs all of it.</param>
    private sealed record Link(int Step, int Length, int[] Inputs, int[] Lengths, Tensor Node, string Kernel, IKernelPlan Most, IKernelPlan Rest);

    /// <summary>
    /// Puts the steps in an order with chains, where every step still comes after its inputs. A chain comes out with its
    /// steps, and any other step alone.
    /// </summary>
    public static List<(int[] Steps, Chain? Chain)> Find(IReadOnlyList<int> work, Tensor[] steps, int[][] inputs, IKernel[]? among = null)
    {
        var order = new List<(int[], Chain?)>();
        var waiting = work.ToHashSet(); // for their turn
        var tooShort = new HashSet<int>();
        for (int i = 0; i < work.Count; i++)
        {
            if (!waiting.Contains(work[i]))
                continue;
            // With fewer rows than cores, some cores would have nothing to do.
            if (Divides(steps[work[i]]) is not null && steps[work[i]].Sizes[0] >= Cores.Count && !tooShort.Contains(work[i]))
            {
                var (before, chain) = From(i);
                if (chain.Count(s => steps[s].Op != Op.Reshape) > 1 && chain.Sum(s => (long)steps[s].Length) >= LeastNumbers)
                {
                    foreach (int step in before)
                        order.Add(([step], null));
                    order.Add(([.. chain], new([.. chain.Select(s => steps[s])], [.. chain], [.. chain.Select(s => inputs[s])], among)));
                    waiting.ExceptWith(before);
                    waiting.ExceptWith(chain);
                    continue;
                }
                tooShort.UnionWith(chain);
            }
            order.Add(([work[i]], null));
            waiting.Remove(work[i]);
        }
        return order;

        // The longest chain from here, and the small steps that must come before it.
        (List<int> Before, List<int> Chain) From(int start)
        {
            List<int> before = [], chain = [];
            HashSet<int> early = [], inChain = [];
            int rows = steps[work[start]].Sizes[0];
            long numbers = 0;
            for (int i = start; i < work.Count; i++)
            {
                int step = work[i];
                if (!waiting.Contains(step))
                    continue;
                if (steps[step].Sizes is [var first, ..] && first == rows && Divides(steps[step]) is { } divided
                    && (numbers + steps[step].Length <= MostNumbers || chain.Count == 0)
                    && inputs[step].Zip(divided).All(x => IsReady(x.First) || (x.Second && inChain.Contains(x.First))))
                {
                    chain.Add(step);
                    inChain.Add(step);
                    numbers += steps[step].Length;
                }
                else if (steps[step].Length < LeastNumbers / 16 && steps[step].Loop is null && inputs[step].All(IsReady))
                {
                    before.Add(step);
                    early.Add(step);
                }
            }
            return (before, chain);

            bool IsReady(int step) => !waiting.Contains(step) || early.Contains(step);
        }
    }

    /// <summary>The steps of which some row of the chain needs all numbers.</summary>
    public IEnumerable<int> Whole => _links.SelectMany(l => l.Inputs.Zip(l.Lengths).Where(x => x.Second == 0).Select(x => x.First)).Distinct();

    /// <summary>Whether each row of the result needs only the same row of an input, or all of that input. Null if it is not that simple.</summary>
    private static bool[]? Divides(Tensor t)
    {
        if (t.Sizes.Length == 0 || t.Sizes[0] < 2 || t.Inputs.Length == 0)
            return null;
        bool first = t.Inputs[0].Sizes is [var rows, ..] && rows == t.Sizes[0];
        return t.Op switch
        {
            _ when PlainKernel.IsInPlace(t.Op) => [.. t.Inputs.Select(_ => true)],
            Op.MaxPool or Op.MaxPoolBack => [.. t.Inputs.Select(_ => true)],
            Op.Conv or Op.ConvInput => [true, false],
            Op.Broadcast => [first],
            Op.Reshape when first => [true],
            Op.Sum or Op.Max when !t.Args.Contains(0) => [true],
            Op.CumSum when t.Args[0] != 0 => [true],
            Op.Permute or Op.Slice or Op.Pad when t.Args[0] == 0 == (t.Op == Op.Permute) => [true],
            _ => null
        };
    }

    /// <summary>The same step for fewer rows.</summary>
    private static Tensor Few(Tensor t, bool[] divided, int rows)
    {
        return new(t.Op, Sizes(t), [.. t.Inputs.Zip(divided, (x, d) => PlainKernel.Same(x) is { } value
            ? new Tensor(Op.Fill, d ? Sizes(x) : x.Sizes, value: value)
            : new Tensor(Op.Input, d ? Sizes(x) : x.Sizes))], t.Args, t.Value);

        int[] Sizes(Tensor x) => [rows, .. x.Sizes[1..]];
    }

    /// <param name="values">The numbers of every step of the program.</param>
    public void Compute(ArraySegment<float>[] values, ArraySegment<float> scratch)
        => Cores.Run(this, _parts, new(default, default, default, default, scratch, All: values));

    void IParts.Run(in KernelCall call, int part)
    {
        int rounds = (_rows + _atOnce - 1) / _atOnce;
        var own = call.Scratch.Slice((int)(part * _own), (int)_own);
        for (int round = (int)((long)rounds * part / _parts); round < (int)((long)rounds * (part + 1) / _parts); round++)
        {
            int first = round * _atOnce, count = Math.Min(_atOnce, _rows - first);
            foreach (var link in _links)
            {
                var plan = count == _atOnce ? link.Most : link.Rest;
                Kernels.Call(plan, new(
                    Input(call.All!, link, 0, first, count), Input(call.All!, link, 1, first, count), Input(call.All!, link, 2, first, count),
                    call.All![link.Step].Slice(first * link.Length, count * link.Length), own[..(int)Floats(plan)]));
            }
        }

        static ArraySegment<float> Input(ArraySegment<float>[] all, Link link, int input, int first, int count)
        {
            if (input >= link.Inputs.Length || !link.Most.Reads(input))
                return default;
            var numbers = all[link.Inputs[input]];
            int length = link.Lengths[input];
            return length == 0 ? numbers : numbers.Slice(first * length, count * length);
        }
    }
}
