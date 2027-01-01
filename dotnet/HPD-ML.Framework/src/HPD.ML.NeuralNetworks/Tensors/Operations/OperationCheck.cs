namespace HPD.ML.NeuralNetworks;

/// <summary>What <see cref="TensorOperation.Check"/> does.</summary>
internal static class OperationCheck
{
    // Sizes that can be cut in two, and differ from axis to axis so that one is not taken for another.
    private static readonly int[] AxisSizes = [4, 6, 8, 10];

    public static void Run(TensorOperation declared, Func<Random, float> numbers, int seed)
    {
        var operation = declared.Operation;
        var shape = operation.Shape;
        var random = new Random(seed);
        var sizes = shape.Names.Select((c, i) => (c, AxisSizes[i % AxisSizes.Length])).ToDictionary();
        float[][] inputs = [.. shape.Inputs.Select(x => Enumerable.Range(0, x.Aggregate(1, (n, c) => n * sizes[c])).Select(_ => numbers(random)).ToArray())];
        List<string> wrong = [];

        var whole = Call(operation, sizes, inputs, wrong);
        if (wrong.Count == 0)
        {
            Cuts(operation, sizes, inputs, whole, wrong);
            Installed(declared, sizes, inputs, whole, wrong);
            if (operation.HasGradient)
                Slopes(declared, sizes, inputs, random, wrong);
        }
        if (wrong.Count > 0)
            throw new OperationCheckException($"{operation.Name} is not as it is declared:\n  " + string.Join("\n  ", wrong));
    }

    /// <summary>
    /// The operation in a step of the installed engine, such as XLA on a GPU, against the processor code. An engine that
    /// has no way to run it says that it does not, and then there is nothing to compare.
    /// </summary>
    private static void Installed(TensorOperation declared, Dictionary<char, int> sizes, float[][] inputs, float[] whole, List<string> wrong)
    {
        if (Engine.Current is CpuEngine)
            return;
        var shape = declared.Operation.Shape;
        var step = new Step(x => [declared.Apply(x)], placement: Placement.OneDevice);
        float[] given;
        try
        {
            given = step.Run([.. inputs.Select((x, i) => new Values(x, [.. shape.Inputs[i].Select(c => sizes[c])]))])[0].Data;
        }
        catch (NotSupportedException)
        {
            return;
        }
        for (int i = 0; i < whole.Length; i++)
            if (!Near(given[i], whole[i], 1e-4f))
            {
                wrong.Add($"The installed engine gives {given[i]} where the processor code gives {whole[i]}, at number {i} of the output.");
                break;
            }
    }

    private static int Count(string axes, Dictionary<char, int> sizes) => axes.Aggregate(1, (n, c) => n * sizes[c]);

    /// <summary>Runs the processor code twice, into memory that holds other numbers each time and has more around it.</summary>
    private static float[] Call(UserOperation operation, Dictionary<char, int> sizes, float[][] inputs, List<string> wrong)
    {
        var shape = operation.Shape;
        const int margin = 16;
        int length = Count(shape.Result, sizes);
        int[] each = [.. shape.Names.Select(c => sizes[c])];
        float[] Once(float before)
        {
            var room = new float[length + 2 * margin];
            room.AsSpan().Fill(before);
            float[] A(int i) => i < inputs.Length ? [.. inputs[i]] : [];
            operation.Cpu(new OperationCall(A(0), A(1), A(2), A(3), room.AsSpan(margin, length), shape.Names, each));
            return room;
        }
        float[] first = Once(1234.5f), second = Once(-987.25f);
        var result = first[margin..(margin + length)];
        for (int i = 0; i < length; i++)
            if (BitConverter.SingleToInt32Bits(first[margin + i]) != BitConverter.SingleToInt32Bits(second[margin + i]))
            {
                wrong.Add($"Number {i} of the output is not written, or is not the same each time.");
                break;
            }
        return result;
    }

    /// <summary>Each axis that the declaration lets be cut, cut in two halves.</summary>
    private static void Cuts(UserOperation operation, Dictionary<char, int> sizes, float[][] inputs, float[] whole, List<string> wrong)
    {
        var shape = operation.Shape;
        foreach (char axis in shape.Result.Concat(shape.Adds))
        {
            int half = sizes[axis] / 2, inResult = shape.Result.IndexOf(axis);
            var smaller = new Dictionary<char, int>(sizes) { [axis] = half };
            float[] Result(int which) => Call(operation, smaller, [.. inputs.Select((x, i)
                => shape.Inputs[i].IndexOf(axis) is >= 0 and var d ? Half(x, shape.Inputs[i], sizes, d, which) : x)], wrong);
            float[] one = Result(0), two = Result(1);

            var put = new float[whole.Length];
            if (inResult < 0)
                for (int i = 0; i < put.Length; i++)
                    put[i] = one[i] + two[i];
            else
            {
                int outer = shape.Result[..inResult].Aggregate(1, (n, c) => n * sizes[c]);
                int block = shape.Result[(inResult + 1)..].Aggregate(half, (n, c) => n * sizes[c]);
                for (int o = 0; o < outer; o++)
                {
                    one.AsSpan(o * block, block).CopyTo(put.AsSpan(2 * o * block));
                    two.AsSpan(o * block, block).CopyTo(put.AsSpan((2 * o + 1) * block));
                }
            }
            for (int i = 0; i < whole.Length; i++)
                if (!Near(put[i], whole[i], 1e-4f))
                {
                    wrong.Add(inResult < 0
                        ? $"'{axis}' is declared to add up, but the results of its two halves give {put[i]} where the whole gives {whole[i]}."
                        : $"Cut along '{axis}', the halves give {put[i]} where the whole gives {whole[i]}. Each part of the output may " +
                          "need only the same part of the inputs.");
                    break;
                }
        }
    }

    private static float[] Half(float[] all, string axes, Dictionary<char, int> sizes, int axis, int which)
    {
        int outer = axes[..axis].Aggregate(1, (n, c) => n * sizes[c]);
        int block = axes[(axis + 1)..].Aggregate(sizes[axes[axis]] / 2, (n, c) => n * sizes[c]);
        var half = new float[outer * block];
        for (int o = 0; o < outer; o++)
            all.AsSpan((2 * o + which) * block, block).CopyTo(half.AsSpan(o * block));
        return half;
    }

    /// <summary>
    /// The gradient against the measured slope: for each input, how much a weighted sum of the output changes when all its
    /// numbers move a little in made-up directions.
    /// </summary>
    private static void Slopes(TensorOperation declared, Dictionary<char, int> sizes, float[][] inputs, Random random, List<string> wrong)
    {
        var operation = declared.Operation;
        var shape = operation.Shape;
        var weights = Enumerable.Range(0, Count(shape.Result, sizes)).Select(_ => random.NextSingle() * 2 - 1).ToArray();
        int[] Shape(string axes) => [.. axes.Select(c => sizes[c])];

        // The built-in engine, which is the one that runs the processor code as it is.
        using var builtIn = Engine.Use(new CpuEngine());
        var step = new Step(x =>
        {
            var output = declared.Apply(x[..^1]);
            var loss = Tensor.Sum(output * x[^1]);
            var targets = new HashSet<Tensor>(x[..^1]);
            var found = Gradients.Core(loss, targets);
            return [.. x[..^1].Select(input => found.TryGetValue(input, out var g) ? g : Tensor.Fill(0, input.Sizes))];
        });
        var gradients = step.Run([.. inputs.Select((x, i) => new Values(x, Shape(shape.Inputs[i]))), new Values(weights, Shape(shape.Result))]);

        const float move = 1e-2f;
        for (int i = 0; i < inputs.Length; i++)
        {
            var direction = inputs[i].Select(_ => random.NextSingle() * 2 - 1).ToArray();
            double Sum(float by)
            {
                float[][] moved = [.. inputs.Select((x, j) => j == i ? x.Zip(direction, (v, d) => v + by * d).ToArray() : x)];
                var result = Call(operation, sizes, moved, []);
                return result.Zip(weights, (a, b) => (double)a * b).Sum();
            }
            double measured = (Sum(move) - Sum(-move)) / (2 * move);
            double given = gradients[i].Data.Zip(direction, (a, b) => (double)a * b).Sum();
            if (!(Math.Abs(measured - given) <= 0.02 * Math.Max(1, Math.Abs(measured))))
                wrong.Add($"The gradient for input {i} says the sum changes by {given:g4} along a direction, but it changes by {measured:g4}.");
        }
    }

    private static bool Near(float a, float b, float within)
        => a.Equals(b) || Math.Abs(a - b) <= within * Math.Max(1, Math.Abs(b));
}

/// <summary>An operation of your own does not do what its declaration says.</summary>
public sealed class OperationCheckException(string message) : InvalidOperationException(message);
