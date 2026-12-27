namespace HPD.ML.NeuralNetworks;

using System.Runtime.InteropServices;

/// <summary>
/// MatMul, Conv and ConvInput in float. Each is a matrix product, left x right, whose right side is laid out in
/// <see cref="Panels"/>. For a convolution that layout picks the numbers out of the images, and it does so piece by
/// piece, because all of them together would take many times the memory of the images. A right matrix that is a frozen
/// weight is laid out once, when it is prepared. A convolution in groups is one such product for each group of each image.
/// </summary>
/// <remarks>Next to an image there are zeros, so a weight that is infinite gives NaN there.</remarks>
internal sealed class PanelKernel : IKernel
{
    public string Name => "float panels";

    public bool Accepts(Tensor node, Processor processor) => node.Op is Op.MatMul or Op.Conv or Op.ConvInput && Kernels.IsFloat(node);

    public int Prepares(Tensor node) => node.Op == Op.MatMul && (!PanelPlan.IsSmall(node) || PanelPlan.GainsFromLayout(node)) ? 1 : -1;

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared) => new PanelPlan(node, mostTiles, prepared);
}

internal sealed class PanelPlan : IKernelPlan
{
    // Below this many multiplications, telling another core costs more than it saves.
    private const long LeastWork = 250_000;

    // Few rows mostly wait for the numbers of the weight to come from memory, which several cores fetch faster than one.
    private const long LeastWorkOfFewRows = 50_000;

    // Two cores must not write to one line of memory all the time.
    private const int LeastColumns = 64;

    private readonly Op _op;
    private readonly int _matrices, _rows, _inner, _columns; // the size of the products
    private readonly int _panels, _rowGroups;                // how the parts divide them
    private readonly int _parts;
    private readonly int _shared, _own;                      // how much scratch there is for all parts, and for each
    private readonly bool _isSmall, _isPrepared;
    
    // With few rows, laying it out is as much work as the product itself. And a very long matrix with few columns
    // would take many times its own memory, because a panel always has room for all its columns.
    public static bool IsSmall(Tensor matMul)
        => matMul.Sizes[^2] < Panels.Rows || (matMul.Inputs[0].Sizes[^1] > 100_000 && matMul.Sizes[^1] * 4 < Panels.Width);

    // With few rows it is not worth laying out for one call, but it is for a weight that stays as it is: the numbers are
    // then read in the order they lie in.
    public static bool GainsFromLayout(Tensor matMul) => matMul.Sizes[^1] >= Panels.Width && matMul.Inputs[0].Sizes[^1] <= 100_000;

    public object? Layout { get; }

    // Of a convolution. The result here is that of Conv, also in the operations that go backwards.
    private readonly int _images, _channels, _height, _width, _filters, _filterHeight, _filterWidth, _resultHeight, _resultWidth, _stride, _padding;
    private readonly int _dilation, _groups = 1;

    public PanelPlan(Tensor tensor, int mostTiles, bool prepared)
    {
        _op = tensor.Op;
        _isPrepared = prepared;
        int[] sizes = tensor.Sizes, first = tensor.Inputs[0].Sizes, second = tensor.Inputs[1].Sizes;
        if (_op == Op.MatMul)
        {
            (_rows, _inner, _columns) = (sizes[^2], first[^1], sizes[^1]);
            _matrices = tensor.Length / (_rows * _columns);
            _isSmall = IsSmall(tensor);
        }
        else
        {
            var (images, result) = _op == Op.Conv ? (first, sizes) : (sizes, first);
            (_images, _channels, _height, _width) = (images[0], images[1], images[2], images[3]);
            (_filters, _filterHeight, _filterWidth) = (second[0], second[2], second[3]);
            (_resultHeight, _resultWidth) = (result[2], result[3]);
            (_stride, _padding, _dilation, _groups) = (tensor.Args[0], tensor.Args[1], tensor.Args[2], tensor.Args[3]);
            // From here on, the channels and filters are those of one group.
            (_channels, _filters) = (_channels / _groups, _filters / _groups);

            int filter = _filterHeight * _filterWidth, places = _resultHeight * _resultWidth;
            (_matrices, _rows, _inner, _columns) = _op == Op.Conv
                ? (_images * _groups, _filters, _channels * filter, places)
                : (_images * _groups, _channels, _filters * filter, _height * _width);
        }

        _panels = Panels.CountFor(_columns);
        _rowGroups = (_rows + Panels.Rows - 1) / Panels.Rows;
        long work = (long)_matrices * _rows * _inner * _columns;
        int parts = (int)Math.Clamp(work / (_isSmall ? LeastWorkOfFewRows : LeastWork), 1, mostTiles);
        // Few rows are done in order, and shared by their columns.
        _parts = Math.Min(parts, _isSmall ? Math.Max(1, Math.Min(_columns / LeastColumns, (_panels + Panels.Abreast - 1) / Panels.Abreast)) : Items);

        // In long, because it may be too much. The memory plan then says so.
        var (shared, own) = _op switch
        {
            Op.MatMul => (_isSmall || _isPrepared ? 0 : Laid, 0),
            Op.Conv => (0, (long)_inner * Panels.Width),
            _ => ((long)_groups * _rows * _inner, (long)_inner * Panels.Width)
        };
        // Whether a layout made for one call of it may be kept for the next.
        bool keeps = _op == Op.MatMul && _matrices >= 1 && _columns >= Panels.Width && _inner <= 100_000;
        Layout = keeps ? (_matrices, _inner, _columns) : null;
        Sizes = new(_op == Op.MatMul && (!_isSmall || keeps) ? Laid * sizeof(float) : 0, (shared + own * _parts) * sizeof(float), _parts);
        (_shared, _own) = ((int)shared, (int)own);
    }

    public KernelSizes Sizes { get; }

    /// <summary>How many numbers the right matrices take in panels.</summary>
    private long Laid => (long)_matrices * _panels * Panels.Width * _inner;

    public bool Adds => true;

    private int Items => _matrices * (_op == Op.MatMul ? _rowGroups : _panels);

    public void Prepare(StoredWeight weight, Span<byte> prepared)
        => LayOutRight(MemoryMarshal.Cast<byte, float>(weight.Values.Span), MemoryMarshal.Cast<byte, float>(prepared));

    public void Setup(in KernelCall call)
    {
        if (!call.Add)
            call.Output.Floats.AsSpan().Clear();
        if (_op == Op.MatMul && !_isSmall && call.Prepared.IsEmpty)
            LayOutRight(call.B.Floats, call.Scratch);
        else if (_op == Op.ConvInput)
            TurnFilters(call.B.Floats, call.Scratch);
    }

    /// <summary>One part of the result. The parts share nothing, so it makes no difference how many there are.</summary>
    public void Run(in KernelCall call, int part)
    {
        if (_isSmall && !call.Prepared.IsEmpty)
        {
            MultiplyFewRows(call, part);
            return;
        }
        if (_isSmall)
        {
            int from = (int)((long)_columns * part / _parts), to = part == _parts - 1 ? _columns : (int)((long)_columns * (part + 1) / _parts);
            PlainMatrices.MultiplyInOrder(
                call.A.Floats, call.B.Floats, call.Output.Floats, _matrices, _rows, _inner, _columns, from, to - from);
            return;
        }
        int first = (int)((long)Items * part / _parts), end = (int)((long)Items * (part + 1) / _parts);
        var own = call.Scratch.AsSpan(_shared + part * _own, _own);
        for (int item = first; item < end;)
            if (_op == Op.MatMul)
            {
                // As many rows of one matrix as this part has.
                int groups = Math.Min(end - item, _rowGroups - item % _rowGroups);
                MultiplyRows(call, item / _rowGroups, item % _rowGroups * Panels.Rows, groups * Panels.Rows);
                item += groups;
            }
            else
            {
                ConvolvePanel(call, own, item / _panels, item % _panels);
                item++;
            }
    }

    // ---- MatMul ----

    /// <summary>The right matrices, panel after panel.</summary>
    private void LayOutRight(ReadOnlySpan<float> right, Span<float> panels)
    {
        int size = _inner * Panels.Width;
        for (int m = 0; m < _matrices; m++)
        for (int p = 0; p < _panels; p++)
        {
            int columns = ColumnsOf(p);
            for (int k = 0; k < _inner; k++)
            {
                var line = panels.Slice((m * _panels + p) * size + k * Panels.Width, Panels.Width);
                right.Slice((m * _inner + k) * _columns + p * Panels.Width, columns).CopyTo(line);
                line[columns..].Clear();
            }
        }
    }

    private void MultiplyRows(in KernelCall call, int matrix, int row, int rows)
    {
        rows = Math.Min(rows, _rows - row);
        int size = _inner * Panels.Width;
        ReadOnlySpan<float> panels = call.Prepared.IsEmpty ? call.Scratch : MemoryMarshal.Cast<byte, float>(call.Prepared.Span);
        for (int p = 0; p < _panels; p++)
            Panels.AddProduct(
                call.A.Floats.AsSpan((matrix * _rows + row) * _inner), _inner,
                panels.Slice((matrix * _panels + p) * size, size), _inner, rows,
                call.Output.Floats.AsSpan((matrix * _rows + row) * _columns + p * Panels.Width), _columns, ColumnsOf(p));
    }

    /// <summary>A few rows with a right side that is laid out. Each part does some of the panels.</summary>
    private void MultiplyFewRows(in KernelCall call, int part)
    {
        var laid = MemoryMarshal.Cast<byte, float>(call.Prepared.Span);
        int size = _inner * Panels.Width;
        // Parts begin where a group of panels that are taken together does, so that none is taken alone for that.
        int groups = (_panels + Panels.Abreast - 1) / Panels.Abreast;
        int first = (int)((long)groups * part / _parts) * Panels.Abreast;
        int end = Math.Min(_panels, (int)((long)groups * (part + 1) / _parts) * Panels.Abreast);
        for (int matrix = 0; matrix < _matrices; matrix++)
        for (int row = 0; row < _rows; row++)
        {
            var left = call.A.Floats.AsSpan((matrix * _rows + row) * _inner, _inner);
            var result = call.Output.Floats.AsSpan((matrix * _rows + row) * _columns, _columns);
            for (int p = first; p < end;)
            {
                var panel = laid[((matrix * _panels + p) * size)..];
                if (end - p >= Panels.Abreast && (p + Panels.Abreast) * Panels.Width <= _columns)
                {
                    Panels.AddRow(left, panel, _inner, result[(p * Panels.Width)..]);
                    p += Panels.Abreast;
                }
                else
                {
                    Panels.AddProduct(left, _inner, panel, _inner, 1, result[(p * Panels.Width)..], _columns, ColumnsOf(p));
                    p++;
                }
            }
        }
    }

    private int ColumnsOf(int panel) => Math.Min(Panels.Width, _columns - panel * Panels.Width);

    // ---- Convolutions ----

    /// <summary>For Conv, some places of a result, and for ConvInput, some pixels of an image.</summary>
    /// <param name="matrix">Which group of which image: the groups of the first image come first.</param>
    private void ConvolvePanel(in KernelCall call, Span<float> panel, int matrix, int p)
    {
        int image = matrix / _groups, group = matrix % _groups;
        int columns = ColumnsOf(p), first = p * Panels.Width, width = _op == Op.Conv ? _resultWidth : _width;
        panel.Clear();
        for (int column = 0; column < columns;)
        {
            // The part of the panel that is in one line of the image.
            int line = (first + column) / width, from = (first + column) % width, to = Math.Min(width, from + columns - column);
            if (_op == Op.Conv)
                PickPixels(call.A.Floats.AsSpan(matrix * _channels * _height * _width), panel[column..], line, from, to);
            else
                PickResults(call.A.Floats.AsSpan(matrix * _filters * _resultHeight * _resultWidth), panel[column..], line, from, to);
            column += to - from;
        }
        Panels.AddProduct(
            (_op == Op.Conv ? call.B.Floats : call.Scratch).AsSpan(group * _rows * _inner), _inner, panel, _inner, _rows,
            call.Output.Floats.AsSpan(matrix * _rows * _columns + first), _columns, columns);
    }

    /// <summary>For each weight of a filter a line, with the pixels that it meets at places 'from' to 'to' of this line of the result.</summary>
    private void PickPixels(ReadOnlySpan<float> image, Span<float> panel, int line, int from, int to)
    {
        int at = 0;
        for (int k = 0; k < _channels; k++)
        for (int p = 0; p < _filterHeight; p++)
        {
            int y = line * _stride + p * _dilation - _padding;
            for (int q = 0; q < _filterWidth; q++, at += Panels.Width)
            {
                var (first, end) = Meets(q, from, to);
                if (y < 0 || y >= _height || first >= end)
                    continue;
                int pixel = (k * _height + y) * _width + first * _stride + q * _dilation - _padding;
                if (_stride == 1)
                    image.Slice(pixel, end - first).CopyTo(panel[(at + first - from)..]);
                else
                    for (int j = first; j < end; j++, pixel += _stride)
                        panel[at + j - from] = image[pixel];
            }
        }
    }

    /// <summary>
    /// The other way around: for each weight of a filter a line, with the places of the result that it brings to pixels
    /// 'from' to 'to' of this line of the image. The lines are in the order of <see cref="TurnFilters"/>.
    /// </summary>
    private void PickResults(ReadOnlySpan<float> result, Span<float> panel, int line, int from, int to)
    {
        int at = 0;
        for (int c = 0; c < _filters; c++)
        for (int p = _filterHeight - 1; p >= 0; p--)
        {
            int y = line + _padding - p * _dilation;
            bool isThere = y >= 0 && y % _stride == 0 && y / _stride < _resultHeight;
            for (int q = 0; q < _filterWidth; q++, at += Panels.Width)
            {
                if (!isThere)
                    continue;
                int shift = q * _dilation - _padding;
                int first = Math.Max(0, Up(from - shift)), end = Math.Min(_resultWidth, Up(to - shift));
                if (first >= end)
                    continue;
                int place = (c * _resultHeight + y / _stride) * _resultWidth;
                if (_stride == 1)
                    result.Slice(place + first, end - first).CopyTo(panel[(at + first + shift - from)..]);
                else
                    for (int j = first; j < end; j++)
                        panel[at + j * _stride + shift - from] = result[place + j];
            }
        }
    }

    /// <summary>
    /// The filters with the channel of the image first. Their lines go backwards, because then the products of a pixel
    /// are added in the order in which their places are in the result.
    /// </summary>
    private void TurnFilters(ReadOnlySpan<float> filters, Span<float> turned)
    {
        int at = 0;
        for (int g = 0; g < _groups; g++)
        for (int k = 0; k < _channels; k++)
        for (int c = 0; c < _filters; c++)
        for (int p = _filterHeight - 1; p >= 0; p--, at += _filterWidth)
            filters.Slice((((g * _filters + c) * _channels + k) * _filterHeight + p) * _filterWidth, _filterWidth).CopyTo(turned[at..]);
    }

    /// <summary>Which of the places 'from' to 'to' in a line of the result meet a pixel with weight q of a filter.</summary>
    private (int First, int End) Meets(int q, int from, int to)
    {
        // Place j meets pixel j * stride + shift.
        int shift = q * _dilation - _padding;
        return (Math.Max(from, Up(-shift)), Math.Min(to, Up(_width - shift)));
    }

    /// <summary>Divided by the stride, and rounded up. What is not positive only has to stay so. A division takes long, and most strides are 1.</summary>
    private int Up(int distance) => distance <= 0 ? 0 : _stride == 1 ? distance : (distance - 1) / _stride + 1;
}
