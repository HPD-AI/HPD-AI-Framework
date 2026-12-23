namespace HPD.ML.NeuralNetworks;

using System.Numerics.Tensors;

/// <summary>
/// MatMul and the three operations of a convolution, prepared to run many times. Each is a matrix product, left x right,
/// whose right side is laid out in <see cref="Panels"/>. For a convolution that layout picks the numbers out of the
/// images, and it does so piece by piece, because all of them together would take many times the memory of the images.
/// </summary>
/// <remarks>Next to an image there are zeros, so a weight that is infinite gives NaN there.</remarks>
internal sealed class Product : IParts
{
    // Below this many multiplications, telling another core costs more than it saves.
    private const long LeastWork = 250_000;

    // So many lines of a panel that they fit in the memory next to the core.
    private const int LinesAtOnce = 128;

    private readonly Op _op;
    private readonly int _matrices, _rows, _inner, _columns; // the size of the products
    private readonly int _panels, _rowGroups;                // how the parts divide them
    private readonly int _parts;
    private readonly int _shared, _own;                      // how much scratch there is for all parts, and for each
    private readonly bool _isSmall;

    // Of a convolution. The result here is that of Conv, also in the operations that go backwards.
    private readonly int _images, _channels, _height, _width, _filters, _filterHeight, _filterWidth, _resultHeight, _resultWidth, _stride, _padding;

    public static bool Does(Op op) => op is Op.MatMul or Op.Conv or Op.ConvInput or Op.ConvWeight;

    public Product(Tensor tensor)
    {
        _op = tensor.Op;
        int[] sizes = tensor.Sizes, first = tensor.Inputs[0].Sizes, second = tensor.Inputs[1].Sizes;
        if (_op == Op.MatMul)
        {
            (_rows, _inner, _columns) = (sizes[^2], first[^1], sizes[^1]);
            _matrices = tensor.Length / (_rows * _columns);
            // With few rows, laying it out is as much work as the product itself. And a very long matrix with few columns
            // would take many times its own memory, because a panel always has room for all its columns.
            _isSmall = _rows < Panels.Rows || (_inner > 100_000 && _columns * 4 < Panels.Width);
        }
        else
        {
            var (images, filters, result) = _op switch
            {
                Op.Conv => (first, second, sizes),
                Op.ConvInput => (sizes, second, first),
                _ => (first, sizes, second)
            };
            (_images, _channels, _height, _width) = (images[0], images[1], images[2], images[3]);
            (_filters, _filterHeight, _filterWidth) = (filters[0], filters[2], filters[3]);
            (_resultHeight, _resultWidth) = (result[2], result[3]);
            (_stride, _padding) = (tensor.Args[0], tensor.Args[1]);

            int filter = _filterHeight * _filterWidth, places = _resultHeight * _resultWidth;
            (_matrices, _rows, _inner, _columns) = _op switch
            {
                Op.Conv => (_images, _filters, _channels * filter, places),
                Op.ConvInput => (_images, _channels, _filters * filter, _height * _width),
                _ => (1, _filters, places, _channels * filter)
            };
        }

        _panels = Panels.CountFor(_columns);
        _rowGroups = (_rows + Panels.Rows - 1) / Panels.Rows;
        long work = (long)_matrices * _rows * _inner * _columns * (_op == Op.ConvWeight ? _images : 1);
        int parts = (int)Math.Clamp(work / LeastWork, 1, Cores.Count * 2);
        if (_op == Op.ConvWeight)
            // All images go into the same numbers, so only the numbers can be divided. Each part lays out its panels again.
            _rowGroups = Math.Clamp((parts + _panels - 1) / _panels, 1, _rowGroups);
        _parts = Math.Min(parts, Items);

        // In long, because it may be too much. The memory plan then says so.
        var (shared, own) = _op switch
        {
            Op.MatMul => (_isSmall ? 0 : (long)_matrices * _panels * Panels.Width * _inner, 0),
            Op.Conv => (0, (long)_inner * Panels.Width),
            Op.ConvInput => ((long)_rows * _inner, (long)_inner * Panels.Width),
            _ => (0, (long)Math.Min(_inner, LinesAtOnce) * Panels.Width)
        };
        Scratch = shared + own * _parts;
        (_shared, _own) = ((int)shared, (int)own);
    }

    /// <summary>How much room it needs to work in.</summary>
    public long Scratch { get; }

    private int Items => _op switch
    {
        Op.MatMul => _matrices * _rowGroups,
        Op.ConvWeight => _panels * _rowGroups,
        _ => _matrices * _panels
    };

    public void Compute(in Places places)
    {
        places.Result.AsSpan().Clear();
        if (_op == Op.MatMul)
        {
            if (_isSmall)
            {
                MultiplySmall(places.A, places.B, places.Result);
                return;
            }
            LayOutRight(places.B, places.Scratch);
        }
        else if (_op == Op.ConvInput)
            TurnFilters(places.B, places.Scratch);
        Cores.Run(this, _parts, places);
    }

    /// <summary>One part of the result. The parts share nothing, so it makes no difference how many there are.</summary>
    void IParts.Do(in Places places, int part)
    {
        int first = (int)((long)Items * part / _parts), end = (int)((long)Items * (part + 1) / _parts);
        var own = places.Scratch.AsSpan(_shared + part * _own, _own);
        for (int item = first; item < end;)
            switch (_op)
            {
                case Op.MatMul:
                    // As many rows of one matrix as this part has.
                    int groups = Math.Min(end - item, _rowGroups - item % _rowGroups);
                    MultiplyRows(places, item / _rowGroups, item % _rowGroups * Panels.Rows, groups * Panels.Rows);
                    item += groups;
                    break;
                case Op.Conv or Op.ConvInput:
                    ConvolvePanel(places, own, item / _panels, item % _panels);
                    item++;
                    break;
                default:
                    AddFilterPanel(places, own, item % _panels, item / _panels);
                    item++;
                    break;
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

    private void MultiplyRows(in Places places, int matrix, int row, int rows)
    {
        rows = Math.Min(rows, _rows - row);
        int size = _inner * Panels.Width;
        for (int p = 0; p < _panels; p++)
            Panels.AddProduct(
                places.A.AsSpan((matrix * _rows + row) * _inner), _inner,
                places.Scratch.AsSpan((matrix * _panels + p) * size, size), _inner, rows,
                places.Result.AsSpan((matrix * _rows + row) * _columns + p * Panels.Width), _columns, ColumnsOf(p));
    }

    private void MultiplySmall(ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> result)
    {
        for (int m = 0; m < _matrices; m++)
        for (int r = 0; r < _rows; r++)
        {
            var row = result.Slice((m * _rows + r) * _columns, _columns);
            for (int k = 0; k < _inner; k++)
            {
                float weight = left[(m * _rows + r) * _inner + k];
                var line = right.Slice((m * _inner + k) * _columns, _columns);
                // Short lines are not worth the call.
                if (_columns >= 8)
                    TensorPrimitives.MultiplyAdd(line, weight, row, row);
                else
                    for (int c = 0; c < line.Length; c++) row[c] += weight * line[c];
            }
        }
    }

    private int ColumnsOf(int panel) => Math.Min(Panels.Width, _columns - panel * Panels.Width);

    // ---- Convolutions ----

    /// <summary>For Conv, some places of a result, and for ConvInput, some pixels of an image.</summary>
    private void ConvolvePanel(in Places places, Span<float> panel, int image, int p)
    {
        int columns = ColumnsOf(p), first = p * Panels.Width, width = _op == Op.Conv ? _resultWidth : _width;
        panel.Clear();
        for (int column = 0; column < columns;)
        {
            // The part of the panel that is in one line of the image.
            int line = (first + column) / width, from = (first + column) % width, to = Math.Min(width, from + columns - column);
            if (_op == Op.Conv)
                PickPixels(places.A.AsSpan(image * _channels * _height * _width), panel[column..], line, from, to);
            else
                PickResults(places.A.AsSpan(image * _filters * _resultHeight * _resultWidth), panel[column..], line, from, to);
            column += to - from;
        }
        Panels.AddProduct(
            _op == Op.Conv ? places.B : places.Scratch, _inner, panel, _inner, _rows,
            places.Result.AsSpan(image * _rows * _columns + first), _columns, columns);
    }

    /// <summary>For each weight of a filter a line, with the pixels that it meets at places 'from' to 'to' of this line of the result.</summary>
    private void PickPixels(ReadOnlySpan<float> image, Span<float> panel, int line, int from, int to)
    {
        int at = 0;
        for (int k = 0; k < _channels; k++)
        for (int p = 0; p < _filterHeight; p++)
        {
            int y = line * _stride + p - _padding;
            for (int q = 0; q < _filterWidth; q++, at += Panels.Width)
            {
                var (first, end) = Meets(q, from, to);
                if (y < 0 || y >= _height || first >= end)
                    continue;
                int pixel = (k * _height + y) * _width + first * _stride + q - _padding;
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
            int y = line + _padding - p;
            bool isThere = y >= 0 && y % _stride == 0 && y / _stride < _resultHeight;
            for (int q = 0; q < _filterWidth; q++, at += Panels.Width)
            {
                if (!isThere)
                    continue;
                int shift = q - _padding;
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
        for (int k = 0; k < _channels; k++)
        for (int c = 0; c < _filters; c++)
        for (int p = _filterHeight - 1; p >= 0; p--, at += _filterWidth)
            filters.Slice(((c * _channels + k) * _filterHeight + p) * _filterWidth, _filterWidth).CopyTo(turned[at..]);
    }

    /// <summary>For ConvWeight, some weights of some filters, from all images.</summary>
    private void AddFilterPanel(in Places places, Span<float> panel, int p, int group)
    {
        int filter = First(group), filters = First(group + 1) - filter;
        for (int image = 0; image < _images; image++)
        for (int place = 0; place < _inner; place += LinesAtOnce)
        {
            int lines = Math.Min(LinesAtOnce, _inner - place);
            var part = panel[..(lines * Panels.Width)];
            part.Clear();
            for (int column = 0; column < ColumnsOf(p); column++)
                PickPixelsOf(places.A.AsSpan(image * _channels * _height * _width), part[column..], p * Panels.Width + column, place, lines);
            Panels.AddProduct(
                places.B.AsSpan((image * _filters + filter) * _inner + place), _inner, part, lines, filters,
                places.Result.AsSpan(filter * _columns + p * Panels.Width), _columns, ColumnsOf(p));
        }

        // Whole groups of rows that are done together, except at the end.
        int First(int g) => Math.Min(_filters, (int)((long)((_filters + Panels.Rows - 1) / Panels.Rows) * g / _rowGroups) * Panels.Rows);
    }

    /// <summary>One column of a panel: the pixels that one weight of a filter meets, for some places of the result.</summary>
    private void PickPixelsOf(ReadOnlySpan<float> image, Span<float> column, int weight, int place, int count)
    {
        int q = weight % _filterWidth, p = weight / _filterWidth % _filterHeight, k = weight / _filterWidth / _filterHeight;
        for (int done = 0; done < count;)
        {
            int line = (place + done) / _resultWidth, from = (place + done) % _resultWidth, to = Math.Min(_resultWidth, from + count - done);
            int y = line * _stride + p - _padding;
            if (y >= 0 && y < _height)
            {
                var (first, end) = Meets(q, from, to);
                int pixel = (k * _height + y) * _width + q - _padding;
                for (int j = first; j < end; j++)
                    column[(done + j - from) * Panels.Width] = image[pixel + j * _stride];
            }
            done += to - from;
        }
    }

    /// <summary>Which of the places 'from' to 'to' in a line of the result meet a pixel with weight q of a filter.</summary>
    private (int First, int End) Meets(int q, int from, int to)
    {
        // Place j meets pixel j * stride + shift.
        int shift = q - _padding;
        return (Math.Max(from, Up(-shift)), Math.Min(to, Up(_width - shift)));
    }

    /// <summary>Divided by the stride, and rounded up. What is not positive only has to stay so.</summary>
    private int Up(int distance) => distance <= 0 ? 0 : (distance - 1) / _stride + 1;
}
