namespace HPD.ML.NeuralNetworks;

using System.Numerics.Tensors;

/// <summary>
/// ConvWeight: for every weight of every filter, the pixels it met times the numbers of the result it brought them to.
/// As a matrix product, the weights are the rows, the filters the columns, and the places of the result are summed away.
/// So the pixels can stay where they are: the ones that a weight meets are in line in the image. Each group of a
/// convolution is such a product of its own, with its filters and its channels of the image.
/// </summary>
/// <remarks>
/// Many images are divided into groups. Each group is added up in order, and then the groups are. That way every core
/// reads only its own images. The groups depend on the sizes alone, so the bits do not depend on the number of cores.
/// Next to an image there are zeros, so a result that is infinite gives NaN there.
/// </remarks>
internal sealed class FilterGradientKernel : IKernel
{
    public string Name => "float filter gradient";

    public bool Accepts(Tensor node, Processor processor) => node.Op == Op.ConvWeight && Kernels.IsFloat(node);

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new FilterGradientPlan(node, mostTiles);
}

internal sealed class FilterGradientPlan : IKernelPlan
{
    private const long LeastWork = 250_000;

    // More groups can use more cores, but each needs room for all sums.
    private const int MostGroups = 16;
    private const long MostSums = 1 << 22;

    private readonly int _images, _channels, _height, _width, _padding;
    private readonly int _filters, _weights, _lines, _across; // the result is lines x across
    private readonly int _convs, _taken;                      // groups of the convolution, and the channels of each
    private readonly int _made;                               // and its filters
    private readonly int _groups;                             // of images
    private readonly int _panels, _bundles;                   // of the filters, and of the weights
    private readonly int _wideHeight, _wideWidth;             // of an image with the zeros next to it
    private readonly int _step, _down;                        // the stride, from place to place and from line to line
    private readonly long _scratch;
    private readonly int[] _starts;                           // the first pixel that each weight meets, for whole bundles
    private readonly int _parts, _sums, _own, _image;         // how much scratch the sums of a group take, a part, and an image in it
    private readonly int _bundle = Panels.Rows * Panels.Width + Cores.Apart; // and a bundle in the sums

    public FilterGradientPlan(Tensor tensor, int mostTiles)
    {
        int[] images = tensor.Inputs[0].Sizes, result = tensor.Inputs[1].Sizes, filters = tensor.Sizes;
        (_images, _channels, _height, _width) = (images[0], images[1], images[2], images[3]);
        (_filters, _lines, _across) = (filters[0], result[2], result[3]);
        (int filterHeight, int filterWidth, int stride) = (filters[2], filters[3], tensor.Args[0]);
        _padding = tensor.Args[1];
        int dilation = tensor.Args[2];
        _convs = tensor.Args[3];
        (_taken, _made) = (_channels / _convs, _filters / _convs);
        _weights = _taken * filterHeight * filterWidth;
        _panels = Panels.CountFor(_made);
        _bundles = (_weights + Panels.Rows - 1) / Panels.Rows;
        (_step, _down) = (_across > 1 ? stride : 1, _lines > 1 ? stride : 1);

        // In long, because it may be too much. The memory plan then says so.
        long wideHeight = _height + 2L * _padding, wideWidth = _width + 2L * _padding;
        long image = _padding > 0 ? _channels * wideHeight * wideWidth : 0;
        long own = image + (long)Panels.Width * _across + Cores.Apart, sums = (long)_convs * _panels * _bundles * _bundle;
        // By the numbers of the filters, because how large the sums are depends on the processor.
        _groups = Groups(_images, tensor.Length);
        long work = (long)_images * _lines * _across * tensor.Length;
        _parts = (int)Math.Clamp(work / LeastWork, 1, Math.Min(_groups > 1 ? _groups : _convs * _panels * _bundles, mostTiles));
        _scratch = _groups * sums + _parts * own;
        (_sums, _own, _image, _wideHeight, _wideWidth) = ((int)sums, (int)own, (int)image, (int)wideHeight, (int)wideWidth);

        // A bundle that is not full does its first weight again, and nobody reads what comes of it.
        _starts = [.. Enumerable.Range(0, _bundles * Panels.Rows).Select(w => w < _weights ? w : w / Panels.Rows * Panels.Rows)
            .Select(w => (w / filterWidth / filterHeight * _wideHeight + w / filterWidth % filterHeight * dilation) * _wideWidth + w % filterWidth * dilation)];
    }

    /// <summary>In how many groups the images are added up, for this many weights in all filters.</summary>
    public static int Groups(int images, int weights)
        => images >= MostGroups / 2 && (long)weights * MostGroups <= MostSums ? Math.Min(MostGroups, images) : 1;

    public KernelSizes Sizes => new(0, _scratch * sizeof(float), _parts);

    public void Setup(in KernelCall call) => call.Scratch.AsSpan(0, _groups * _sums).Clear();

    public void Finish(in KernelCall call)
    {
        var sums = call.Scratch.AsSpan(0, _groups * _sums);
        for (int g = 1; g < _groups; g++)
            TensorPrimitives.Add(sums[.._sums], sums.Slice(g * _sums, _sums), sums[.._sums]);

        var result = call.Output.Floats.AsSpan();
        for (int f = 0; f < _filters; f++)
        {
            int own = f % _made;
            int column = (f / _made * _panels + own / Panels.Width) * _bundles * _bundle + own % Panels.Width;
            for (int w = 0; w < _weights; w++)
                result[f * _weights + w] = sums[column + w / Panels.Rows * _bundle + w % Panels.Rows * Panels.Width];
        }
    }

    /// <summary>All sums of some groups, or some sums of the only group.</summary>
    public void Run(in KernelCall call, int part)
    {
        int bundles = _convs * _panels * _bundles, groups = _groups;
        var (first, end) = _groups > 1 ? (0, bundles) : (Share(bundles, part), Share(bundles, part + 1));
        var (group, endGroup) = _groups > 1 ? (Share(groups, part), Share(groups, part + 1)) : (0, 1);
        var own = call.Scratch.AsSpan(_groups * _sums + part * _own, _own - Cores.Apart);
        for (; group < endGroup; group++)
        for (int i = (int)((long)_images * group / _groups); i < (int)((long)_images * (group + 1) / _groups); i++)
        {
            int pixels = _channels * _height * _width, numbers = _filters * _lines * _across;
            ReadOnlySpan<float> image = call.A.Floats.AsSpan(i * pixels, pixels);
            if (_padding > 0)
            {
                Widen(image, own[.._image]);
                image = own[.._image];
            }
            AddImage(image, call.B.Floats.AsSpan(i * numbers, numbers), own[_image..], call.Scratch.AsSpan(group * _sums, _sums), first, end);
        }

        int Share(int all, int p) => (int)((long)all * p / _parts);
    }

    /// <summary>Adds the products of one image to the bundles from first to end, line after line of the result.</summary>
    private void AddImage(ReadOnlySpan<float> image, ReadOnlySpan<float> results, Span<float> panel, Span<float> sums, int first, int end)
    {
        panel = panel[..(_across * Panels.Width)];
        for (int y = 0; y < _lines; y++)
        for (int p = first / _bundles; p * _bundles < end; p++)
        {
            // All filters of a place side by side, from the group that this panel is in.
            int conv = p / _panels, from = p % _panels * Panels.Width;
            int filters = Math.Min(Panels.Width, _made - from);
            if (filters < Panels.Width)
                panel.Clear();
            Turning.Turn(results[(((conv * _made + from) * _lines + y) * _across)..], _lines * _across, filters, _across, panel, Panels.Width);
            int channels = conv * _taken * _wideHeight * _wideWidth;
            for (int b = Math.Max(first, p * _bundles); b < Math.Min(end, (p + 1) * _bundles); b++)
                Panels.AddProduct(
                    image[(channels + y * _down * _wideWidth)..], _starts.AsSpan(b % _bundles * Panels.Rows, Panels.Rows), _step,
                    panel, _across, sums[(b * _bundle)..]);
        }
    }

    /// <summary>Puts zeros around an image.</summary>
    private void Widen(ReadOnlySpan<float> image, Span<float> wide)
    {
        wide.Clear();
        for (int k = 0; k < _channels; k++)
        for (int y = 0; y < _height; y++)
            image.Slice((k * _height + y) * _width, _width).CopyTo(wide[((k * _wideHeight + y + _padding) * _wideWidth + _padding)..]);
    }
}
