namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Numerics.Tensors;

/// <summary>
/// The largest number in every square of the images, and the way back: each square's gradient goes to its largest number.
/// If several numbers are the largest, they share it.
/// </summary>
internal sealed class PoolKernel : IKernel
{
    public string Name => "pooling";

    public bool Accepts(Tensor node, Processor processor) => node.Op is Op.MaxPool or Op.MaxPoolBack && Kernels.IsFloat(node);

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new PoolPlan(node, mostTiles);
}

internal sealed class PoolPlan : IKernelPlan
{
    private const long LeastWork = 50_000;

    private readonly bool _isBack;
    private readonly int _size, _width;         // of a square, and of a line of an image
    private readonly int _squares, _lines;      // how many squares are side by side, and how many lines of squares all images have
    private readonly int _parts;

    public PoolPlan(Tensor tensor, int most)
    {
        _isBack = tensor.Op == Op.MaxPoolBack;
        int[] images = tensor.Inputs[0].Sizes;
        (_size, _width) = (tensor.Args[0], images[3]);
        _squares = _width / _size;
        _lines = images[0] * images[1] * (images[2] / _size);
        _parts = (int)Math.Clamp(tensor.Inputs[0].Length / LeastWork, 1, Math.Min(_lines, most));
    }

    public KernelSizes Sizes => new(0, Own * _parts * sizeof(float), _parts);

    // With some room between those of two cores, which would otherwise wait for each other's memory.
    private long Own => 2L * _width + Cores.Apart;

    public void Run(in KernelCall call, int part)
    {
        int first = (int)((long)_lines * part / _parts), end = (int)((long)_lines * (part + 1) / _parts), all = _size * _width;
        Span<float> own = call.Scratch.AsSpan((int)Own * part, 2 * _width), one = own[.._width], two = own[_width..];
        for (int line = first; line < end; line++)
        {
            var image = call.A.Floats.AsSpan(line * all, all);
            if (_isBack)
                Share(image, call.B.Floats.AsSpan(line * _squares, _squares), call.C.Floats.AsSpan(line * _squares, _squares),
                    call.Output.Floats.AsSpan(line * all, all), one, two);
            else
                FindLargest(image, call.Output.Floats.AsSpan(line * _squares, _squares), one);
        }
    }

    private void FindLargest(ReadOnlySpan<float> image, Span<float> largest, Span<float> top)
    {
        // First downwards, which is many numbers at once.
        image[..top.Length].CopyTo(top);
        for (int y = 1; y < _size; y++)
            TensorPrimitives.Max(top, image.Slice(y * top.Length, top.Length), top);
        for (int s = 0, x = 0; s < largest.Length; s++)
        {
            float most = top[x++];
            for (int i = 1; i < _size; i++)
                most = MathF.Max(most, top[x++]);
            largest[s] = most;
        }
    }

    private void Share(ReadOnlySpan<float> image, ReadOnlySpan<float> largest, ReadOnlySpan<float> gradient, Span<float> result, Span<float> top, Span<float> given)
    {
        for (int s = 0; s < largest.Length; s++)
            top.Slice(s * _size, _size).Fill(largest[s]);
        given.Clear();
        for (int y = 0; y < _size; y++)
            Choose(image.Slice(y * top.Length, top.Length), top, [], given, given);
        for (int s = 0; s < gradient.Length; s++)
        {
            var square = given.Slice(s * _size, _size);
            float count = 0;
            foreach (float c in square)
                count += c;
            square.Fill(1 / count * gradient[s]);
        }
        for (int y = 0; y < _size; y++)
            Choose(image.Slice(y * top.Length, top.Length), top, given, [], result.Slice(y * top.Length, top.Length));
    }

    /// <summary>
    /// Where a number is the largest, 'yes' or else 1, and 0 elsewhere. That is added to 'to', if there is one. It asks
    /// for "not below", so that a square with NaN gives its gradient to all.
    /// </summary>
    private static void Choose(ReadOnlySpan<float> image, ReadOnlySpan<float> top, ReadOnlySpan<float> yes, ReadOnlySpan<float> to, Span<float> o)
    {
        int i = 0;
        for (; i <= o.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var chosen = Vector.ConditionalSelect(
                Vector.LessThan(new Vector<float>(image[i..]), new Vector<float>(top[i..])),
                Vector<float>.Zero,
                yes.IsEmpty ? Vector<float>.One : new Vector<float>(yes[i..]));
            (to.IsEmpty ? chosen : chosen + new Vector<float>(to[i..])).CopyTo(o[i..]);
        }
        for (; i < o.Length; i++)
        {
            // Added only if there is something to add: a 0 would turn -0 into 0.
            float chosen = image[i] < top[i] ? 0 : yes.IsEmpty ? 1 : yes[i];
            o[i] = to.IsEmpty ? chosen : chosen + to[i];
        }
    }
}
