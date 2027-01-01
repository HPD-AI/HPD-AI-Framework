namespace HPD.ML.NeuralNetworks;

using System.Collections;
using System.Numerics.Tensors;

/// <summary>
/// The stored form of a ternary weight (<see cref="ElementType.Ternary"/>). Each number is -1, 0 or 1, kept as that
/// plus 1 in 2 bits: number i is in byte i / 4, the first of the four in its lowest bits, in the order of the weight's
/// rows. The one scale of the whole weight is beside them. It is what a saved model holds, and what kernels prepare from.
/// </summary>
internal static class Ternary
{
    public static bool IsProduct(Tensor node) => node.Op == Op.ByteMatMul && node.Inputs[1].Type == ElementType.Ternary;

    /// <summary>
    /// What a row of <see cref="Op.ByteMatMul"/> is divided by before it is rounded, from the largest size in it. The
    /// same as in <see cref="Weight.Multiply"/>.
    /// </summary>
    public static float Step(float largest)
    {
        float step = largest * (1f / 127);
        // Also not below the smallest normal number, so that 1 / step is not infinite.
        return step >= 1.17549435e-38f ? step : 1;
    }

    /// <summary>
    /// The one scale of a weight of two axes, the average size of its numbers, in the steps of training.
    /// <see cref="Scale(ReadOnlySpan{float}, int)"/> gives the same bits for a saved model, because both add in the same
    /// order: rows to rows, each row of the first half to its partner in the second, until one row is left, and then its
    /// numbers in the same way. Every sum is of two numbers, which every engine rounds alike, and none is left to an
    /// engine or to the devices to add up in an order of their own, as <see cref="Tensor.Sum"/> does. Rows go first, so
    /// that a weight split by its columns stays split while it is long.
    /// </summary>
    public static Tensor Scale(Tensor weight)
    {
        var total = Halved(Halved(Tensor.Where(weight > 0f, weight, -weight), 0), 1);
        var scale = total * (1f / weight.Length);
        // A weight of zeros, some of them -0, may add up to -0, which packing does not give.
        return Tensor.Where(Tensor.Equal(scale, 0f), 0f, scale);

        static Tensor Halved(Tensor x, int axis)
        {
            while (x.Sizes[axis] is > 1 and var length)
            {
                int half = (length + 1) / 2;
                var second = Tensor.Slice(x, axis, half, length - half);
                x = Tensor.Slice(x, axis, 0, half) + (length % 2 == 0 ? second : Tensor.Pad(second, axis, 0, 1));
            }
            return x;
        }
    }

    /// <summary>See <see cref="Scale(Tensor)"/>.</summary>
    /// <param name="rows">The first size of the weight.</param>
    private static float Scale(ReadOnlySpan<float> numbers, int rows)
    {
        int columns = numbers.Length / rows, left = (rows + 1) / 2;
        // The first halving is made on the way in, so that this takes half the memory of the weight.
        var sums = new float[left * columns];
        TensorPrimitives.Abs(numbers[..sums.Length], sums);
        for (int i = sums.Length; i < numbers.Length; i++)
            sums[i - sums.Length] += MathF.Abs(numbers[i]);
        for (int length = left; length > 1; length = (length + 1) / 2)
            Halve(sums.AsSpan(0, length * columns), (length + 1) / 2 * columns);
        for (int length = columns; length > 1; length = (length + 1) / 2)
            Halve(sums.AsSpan(0, length), (length + 1) / 2);
        return sums[0] * (1f / numbers.Length);

        // Adds what is from half on to the start.
        static void Halve(Span<float> x, int half)
            => TensorPrimitives.Add(x[..(x.Length - half)], x[half..], x[..(x.Length - half)]);
    }

    public static int Bytes(int length) => (int)(((long)length + 3) / 4);

    /// <summary>
    /// What the float numbers that training kept round to, with the scale that goes with them. The same arithmetic as
    /// the steps of <see cref="Weight.Multiply"/>, so that a model predicts the bits that training saw.
    /// <see cref="Scale(Tensor)"/> says how the scale is added up.
    /// </summary>
    /// <param name="rows">The first size of the weight.</param>
    public static StoredWeight Pack(ReadOnlySpan<float> numbers, int rows)
    {
        float scale = Scale(numbers, rows);
        if (!float.IsFinite(scale))
            throw new InvalidOperationException("A ternary weight holds numbers that are not finite.");
        float divisor = scale > 0 ? scale : 1;

        var bytes = new byte[Bytes(numbers.Length)];
        for (int i = 0; i < numbers.Length; i++)
        {
            int value = (int)MathF.Round(Math.Clamp(numbers[i] / divisor, -1, 1));
            bytes[i / 4] |= (byte)((value + 1) << (i % 4 * 2));
        }
        return new(ElementType.Ternary, bytes, new[] { scale });
    }

    /// <summary>-1, 0 or 1.</summary>
    public static int At(ReadOnlySpan<byte> bytes, int i) => ((bytes[i / 4] >> (i % 4 * 2)) & 3) - 1;

    /// <summary>
    /// Float numbers to go on training from, which round to what is stored: the values times the scale, made so much
    /// larger that their average size is the scale again.
    /// </summary>
    public static float[] Trainable(TernaryNumbers stored)
    {
        int used = 0;
        for (int i = 0; i < stored.Count; i++)
            used += At(stored.Weight.Values.Span, i) != 0 ? 1 : 0;
        float share = used == 0 ? 1 : (float)used / stored.Count;
        var numbers = new float[stored.Count];
        for (int i = 0; i < numbers.Length; i++)
            numbers[i] = stored[i] / share;
        return numbers;
    }
}

/// <summary>A stored ternary weight, read as the numbers it stands for, without making floats of all of them.</summary>
internal sealed class TernaryNumbers(StoredWeight weight, int count) : IReadOnlyList<float>
{
    public StoredWeight Weight => weight;

    public int Count => count;

    public float this[int index]
        => (uint)index < (uint)count
            ? Ternary.At(weight.Values.Span, index) * weight.Scales.Span[0]
            : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<float> GetEnumerator()
    {
        for (int i = 0; i < count; i++)
            yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
