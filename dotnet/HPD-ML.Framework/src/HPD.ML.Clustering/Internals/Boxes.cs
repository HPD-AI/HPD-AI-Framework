namespace HPD.ML.Clustering;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Rows that do not fit in memory, split by a k-d tree into boxes of rows that are near each other, in a temporary file.
/// Only a few boxes are loaded at a time, and a box is compared only with the boxes that are near enough. With many
/// columns almost every box is near every other, and the time comes near that of comparing all rows with all.
/// </summary>
internal sealed class Boxes : IDisposable
{
    private const int MostParts = 64, Fewest = 32, Most = 1 << 16, Sample = 8192, RowsAtOnce = 4096;

    /// <summary>One box: where its rows are in the file, and the least and greatest value of each column in it.</summary>
    public readonly record struct Box(long At, int Count, float[] Low, float[] High);

    /// <summary>The rows of a box, in memory.</summary>
    public sealed class Loaded(int[] ids, float[] values, int width)
    {
        private PointTree? _tree;

        /// <summary>The places of the rows among all rows.</summary>
        public int[] Ids => ids;
        public float[] Values => values;
        public ReadOnlySpan<float> this[int row] => values.AsSpan(row * width, width);
        public PointTree Tree(CancellationToken ct) => _tree ??= new PointTree(new FeatureRows(values, width), ct);

        /// <summary>The core points of the box, once they are known.</summary>
        public Loaded? Cores;
    }

    private readonly List<Box> _boxes = [];
    private readonly FileStream _file = Create();
    private readonly CancellationToken _ct;
    private readonly Dictionary<int, LinkedListNode<(int Box, Loaded Rows)>> _cache = [];
    private readonly LinkedList<(int Box, Loaded Rows)> _recent = new();
    private readonly long _cacheBytes;
    private long _cached;

    private Boxes(int width, long perRow, BatchPool pool, CancellationToken ct)
    {
        (Width, _ct) = (width, ct);
        _cacheBytes = AllRows.Most(pool);
        // Two boxes are loaded at least, each with its trees.
        Capacity = (int)Math.Clamp(_cacheBytes / (4 * (8L * width + 24 + perRow)), Fewest, Most);
    }

    public int Width { get; }

    /// <summary>The most rows of a box.</summary>
    public int Capacity { get; }

    public int Count => _boxes.Count;
    public Box this[int box] => _boxes[box];

    /// <summary>How many times the rows were read to make the boxes.</summary>
    public int Passes { get; private set; } = 1;

    /// <param name="perRow">What the caller keeps for each row of a box that it works on.</param>
    public static Boxes Build<TLabel>(TrainingRows<TLabel> rows, BatchPool pool, CancellationToken ct, long perRow = 0)
        where TLabel : unmanaged
    {
        var boxes = new Boxes(rows.Width, perRow, pool, ct);
        try
        {
            IEnumerable<(int[], float[])> All()
            {
                foreach (var block in rows.InOrder())
                    yield return (Enumerable.Range(block.First, block.Count).ToArray(), block.Values.ToArray());
            }
            int sample = Math.Min(rows.Count, Math.Clamp(boxes.Capacity, 1024, Sample));
            var places = new int[sample];
            for (int i = 0; i < sample; i++)
                places[i] = (int)((long)i * rows.Count / sample);
            boxes.Split(All(), rows.Count, () =>
            {
                boxes.Passes++;
                return rows.Gather(places);
            });
            return boxes;
        }
        catch
        {
            boxes.Dispose();
            throw;
        }
    }

    private static FileStream Create()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.DeleteOnClose, BufferSize = 4096
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new(Path.Combine(Path.GetTempPath(), $"hpd-ml-boxes-{Guid.NewGuid():N}.bin"), options);
    }

    private int RecordBytes => sizeof(int) + Width * sizeof(float);

    private sealed class Node
    {
        public int Column;
        public float At;
        public Node? Below, Above;
        public int Part;
    }

    // Splits a sample at its medians into parts, then sends every row to its part.
    private void Split(IEnumerable<(int[] Ids, float[] Values)> rows, int count, Func<float[]> sample)
    {
        _ct.ThrowIfCancellationRequested();
        if (count <= Capacity)
        {
            var ids = new List<int>(count);
            var values = new List<float>(count * Width);
            foreach (var (more, numbers) in rows)
            {
                ids.AddRange(more);
                values.AddRange(numbers);
            }
            Append(CollectionsMarshal.AsSpan(ids), CollectionsMarshal.AsSpan(values));
            return;
        }

        var sampled = sample();
        int parts = 0;
        int wanted = (int)Math.Clamp((count * 3L / 2 + Capacity - 1) / Capacity, 2, MostParts);
        var root = Grow([.. Enumerable.Range(0, sampled.Length / Width)], sampled, wanted, ref parts);
        if (parts == 1)
        {
            // The sample is one point over and over: any split is right, if less useful.
            var ids = new List<int>();
            var values = new List<float>();
            foreach (var (more, numbers) in rows)
                for (int i = 0; i < more.Length; i++)
                {
                    ids.Add(more[i]);
                    values.AddRange(numbers.AsSpan(i * Width, Width));
                    if (ids.Count == Capacity)
                        Flush();
                }
            if (ids.Count > 0)
                Flush();
            return;

            void Flush()
            {
                Append(CollectionsMarshal.AsSpan(ids), CollectionsMarshal.AsSpan(values));
                ids.Clear();
                values.Clear();
            }
        }

        var files = new FileStream?[parts];
        var counts = new int[parts];
        try
        {
            var record = new byte[RecordBytes];
            foreach (var (ids, values) in rows)
            {
                _ct.ThrowIfCancellationRequested();
                for (int i = 0; i < ids.Length; i++)
                {
                    var node = root;
                    while (node.Below is not null)
                        node = values[i * Width + node.Column] < node.At ? node.Below : node.Above!;
                    var file = files[node.Part] ??= Create();
                    MemoryMarshal.Write(record, in ids[i]);
                    MemoryMarshal.AsBytes(values.AsSpan(i * Width, Width)).CopyTo(record.AsSpan(sizeof(int)));
                    file.Write(record);
                    counts[node.Part]++;
                }
            }
            for (int p = 0; p < parts; p++)
            {
                if (files[p] is not { } file)
                    continue;
                int n = counts[p];
                Split(Read(file, n), n, () => SampleOf(file, n));
                file.Dispose();
                files[p] = null;
            }
        }
        finally
        {
            foreach (var file in files)
                file?.Dispose();
        }
    }

    // Both halves of a split keep rows of the sample, so each part is smaller than the whole.
    private Node Grow(int[] rows, float[] sample, int parts, ref int made)
    {
        if (parts > 1)
        {
            int widest = -1;
            double width = 0;
            for (int column = 0; column < Width; column++)
            {
                float low = float.PositiveInfinity, high = float.NegativeInfinity;
                foreach (int row in rows)
                {
                    float value = sample[row * Width + column];
                    (low, high) = (Math.Min(low, value), Math.Max(high, value));
                }
                if ((double)high - low > width)
                    (widest, width) = (column, (double)high - low);
            }
            if (widest >= 0)
            {
                var values = Array.ConvertAll(rows, row => sample[row * Width + widest]);
                Array.Sort(values);
                float at = values[values.Length / 2];
                if (at == values[0])
                    at = values.First(v => v > values[0]);
                int[] below = [.. rows.Where(row => sample[row * Width + widest] < at)];
                int[] above = [.. rows.Where(row => !(sample[row * Width + widest] < at))];
                int left = Math.Clamp((int)Math.Round((double)parts * below.Length / rows.Length), 1, parts - 1);
                return new()
                {
                    Column = widest, At = at,
                    Below = Grow(below, sample, left, ref made),
                    Above = Grow(above, sample, parts - left, ref made)
                };
            }
        }
        return new() { Part = made++ };
    }

    private IEnumerable<(int[], float[])> Read(FileStream file, int count)
    {
        var bytes = new byte[RowsAtOnce * RecordBytes];
        file.Flush();
        file.Position = 0;
        for (int from = 0; from < count; from += RowsAtOnce)
        {
            int rows = Math.Min(RowsAtOnce, count - from);
            file.ReadExactly(bytes, 0, rows * RecordBytes);
            var ids = new int[rows];
            var values = new float[rows * Width];
            Unpack(bytes, ids, values);
            yield return (ids, values);
        }
    }

    private float[] SampleOf(FileStream file, int count)
    {
        int sample = Math.Min(count, Math.Clamp(Capacity, 1024, Sample));
        var values = new float[sample * Width];
        var record = new byte[RecordBytes];
        file.Flush();
        for (int i = 0; i < sample; i++)
        {
            file.Position = (long)i * count / sample * RecordBytes;
            file.ReadExactly(record);
            record.AsSpan(sizeof(int)).CopyTo(MemoryMarshal.AsBytes(values.AsSpan(i * Width, Width)));
        }
        return values;
    }

    private void Unpack(ReadOnlySpan<byte> bytes, int[] ids, float[] values)
    {
        for (int i = 0; i < ids.Length; i++)
        {
            var record = bytes.Slice(i * RecordBytes, RecordBytes);
            ids[i] = MemoryMarshal.Read<int>(record);
            record[sizeof(int)..].CopyTo(MemoryMarshal.AsBytes(values.AsSpan(i * Width, Width)));
        }
    }

    private void Append(ReadOnlySpan<int> ids, ReadOnlySpan<float> values)
    {
        var low = values[..Width].ToArray();
        var high = values[..Width].ToArray();
        _file.Position = _file.Length;
        long at = _file.Position;
        var record = new byte[RecordBytes];
        for (int i = 0; i < ids.Length; i++)
        {
            var row = values.Slice(i * Width, Width);
            PointTree.Widen(low, high, row);
            MemoryMarshal.Write(record, in ids[i]);
            MemoryMarshal.AsBytes(row).CopyTo(record.AsSpan(sizeof(int)));
            _file.Write(record);
        }
        _boxes.Add(new(at, ids.Length, low, high));
    }

    /// <summary>The rows of a box, read or still at hand.</summary>
    public Loaded Load(int box)
    {
        if (_cache.TryGetValue(box, out var node))
        {
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Rows;
        }

        var held = _boxes[box];
        var bytes = new byte[held.Count * RecordBytes];
        _file.Position = held.At;
        _file.ReadExactly(bytes);
        var ids = new int[held.Count];
        var values = new float[held.Count * Width];
        Unpack(bytes, ids, values);
        var loaded = new Loaded(ids, values, Width);

        _cached += Size(held);
        while (_cached > _cacheBytes && _recent.Count > 1)
        {
            var oldest = _recent.Last!.Value.Box;
            _recent.RemoveLast();
            _cache.Remove(oldest);
            _cached -= Size(_boxes[oldest]);
        }
        _cache[box] = _recent.AddFirst((box, loaded));
        return loaded;

        long Size(Box b) => b.Count * (16L * Width + 32);
    }

    // The bounds below are summed as a distance between two rows is, from terms that are no greater. Rounding keeps that
    // order, so a bound above the limit means that no row there is within it.

    /// <summary>No squared distance from the point to a row of the box is less.</summary>
    public double ToPoint(int box, ReadOnlySpan<float> point)
    {
        var (low, high) = (_boxes[box].Low, _boxes[box].High);
        double sum = 0;
        for (int f = 0; f < point.Length; f++)
        {
            double away = Math.Max(Math.Max((double)low[f] - point[f], (double)point[f] - high[f]), 0);
            sum += away * away;
        }
        return sum;
    }

    /// <summary>The boxes whose rows may be within a squared distance of rows of this one, itself first, near ones next.</summary>
    public int[] Near(int box, double limit)
    {
        var (low, high) = (_boxes[box].Low, _boxes[box].High);
        var near = new List<(double Distance, int Box)>();
        for (int other = 0; other < _boxes.Count; other++)
        {
            var b = _boxes[other];
            double sum = 0;
            for (int f = 0; f < Width && sum <= limit; f++)
            {
                double away = Math.Max(Math.Max((double)b.Low[f] - high[f], (double)low[f] - b.High[f]), 0);
                sum += away * away;
            }
            if (other != box && sum <= limit)
                near.Add((sum, other));
        }
        near.Sort();
        return [box, .. near.Select(n => n.Box)];
    }

    public void Dispose() => _file.Dispose();
}
