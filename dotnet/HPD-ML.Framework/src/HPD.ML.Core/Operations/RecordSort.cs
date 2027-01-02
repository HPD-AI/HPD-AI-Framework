namespace HPD.ML.Core;

using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;

// A stable sort of records of a few words: by a radix of one byte, most significant first, in parallel. Where the words
// run out and the keys are longer than they, the records are compared. Stable, and so with one answer, however the work
// is cut.

internal interface ISortRecord
{
    static abstract int Words { get; }
}

// The words of the key, then where the row is.
internal struct Record1 : ISortRecord { public ulong A, Place; public static int Words => 1; }
internal struct Record2 : ISortRecord { public ulong A, B, Place; public static int Words => 2; }
internal struct Record3 : ISortRecord { public ulong A, B, C, Place; public static int Words => 3; }
internal struct Record4 : ISortRecord { public ulong A, B, C, D, Place; public static int Words => 4; }

/// <summary>Settles the order of records whose words are equal, by where their rows are.</summary>
internal delegate int TieBreak(ulong left, ulong right);

internal sealed class RecordSort<T> where T : unmanaged, ISortRecord
{
    private const int Few = 48;                 // sorted by insertion
    private const int Many = 1 << 16;           // cut by several threads at once

    private readonly T[] _data, _other;
    private readonly TieBreak? _tie;
    private readonly long _limit;
    private readonly CancellationToken _ct;
    private readonly List<(int Low, int High, int Depth, bool Flipped)> _jobs = [];

    private RecordSort(T[] data, T[] other, TieBreak? tie, long limit, CancellationToken ct)
        => (_data, _other, _tie, _limit, _ct) = (data, other, tie, limit, ct);

    /// <summary>
    /// Sorts <paramref name="count"/> records from <paramref name="low"/> on. Of a limit, only those before that place come out in order; what
    /// follows them is of no use. <paramref name="other"/> is as long as the records, to work in.
    /// </summary>
    public static void Sort(T[] data, T[] other, int low, int count, long limit, CancellationToken ct)
    {
        if (count < 2 || InOrder(data, low, count, null, ct))
            return;
        var sort = new RecordSort<T>(data, other, null, limit, ct);
        sort.Cut(low, low + count, 0, false, Math.Max(Many, count / (4 * Environment.ProcessorCount)));
        if (sort._jobs.Count == 0)
            return;
        // The largest first, and one at a time, so that no thread is left with a long one at the end.
        sort._jobs.Sort(static (x, y) => (y.High - y.Low).CompareTo(x.High - x.Low));
        Parallel.ForEach(Partitioner.Create(sort._jobs, EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { CancellationToken = ct }, job => sort.Radix(job.Low, job.High, job.Depth, job.Flipped));
    }

    /// <summary>Sorts records of equal words by comparing their rows, and leaves equal ones in their order.</summary>
    public static void Settle(T[] data, T[] other, int low, int count, TieBreak tie, CancellationToken ct)
    {
        if (count > 1 && !InOrder(data, low, count, tie, ct))
            new RecordSort<T>(data, other, tie, long.MaxValue, ct).Merge(low, low + count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Word(in T record, int word) => Unsafe.Add(ref Unsafe.As<T, ulong>(ref Unsafe.AsRef(in record)), word);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Place(in T record) => Word(record, T.Words);

    public static int Compare(in T left, in T right, TieBreak? tie)
    {
        for (int w = 0; w < T.Words; w++)
        {
            ulong x = Word(left, w), y = Word(right, w);
            if (x != y)
                return x < y ? -1 : 1;
        }
        return tie is null ? 0 : tie(Place(left), Place(right));
    }

    private static bool InOrder(T[] data, int low, int count, TieBreak? tie, CancellationToken ct)
    {
        if (count <= Many)
        {
            for (int i = low + 1; i < low + count; i++)
                if (Compare(data[i - 1], data[i], tie) > 0)
                    return false;
            return true;
        }
        int parts = Math.Max(count / Many, 1);
        bool ordered = true;
        Parallel.For(0, parts, new ParallelOptions { CancellationToken = ct }, (p, state) =>
        {
            int from = (int)((long)count * p / parts), to = (int)((long)count * (p + 1) / parts);
            for (int i = low + Math.Max(from, 1); i < low + to; i++)
                if (Compare(data[i - 1], data[i], tie) > 0)
                {
                    Volatile.Write(ref ordered, false);
                    state.Stop();
                    return;
                }
        });
        return ordered;
    }

    // The first byte, from depth on, in which the records of a range differ; the number of bytes if they are equal.
    private static int Differs(ReadOnlySpan<T> records, int depth)
    {
        while (depth < T.Words * 8)
        {
            int word = depth >> 3;
            ulong first = Word(records[0], word), differ = 0;
            foreach (ref readonly var record in records)
                differ |= Word(record, word) ^ first;
            differ &= ulong.MaxValue >> (8 * (depth & 7));
            if (differ != 0)
                return word * 8 + BitOperations.LeadingZeroCount(differ) / 8;
            depth = (word + 1) * 8;
        }
        return depth;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Byte(in T record, int depth) => (byte)(Word(record, depth >> 3) >> (56 - 8 * (depth & 7)));

    // A large range: several threads count and move its records, each its own part of them in their order.
    private void Cut(int low, int high, int depth, bool flipped, int large)
    {
        _ct.ThrowIfCancellationRequested();
        int count = high - low;
        if (count <= large)
        {
            _jobs.Add((low, high, depth, flipped));
            return;
        }
        T[] from = flipped ? _other : _data, to = flipped ? _data : _other;
        depth = Differs(from.AsSpan(low, count), depth);
        if (depth == T.Words * 8)
        {
            Finish(low, high, flipped);
            return;
        }
        int parts = Environment.ProcessorCount;
        var places = new int[parts][];
        Parallel.For(0, parts, p =>
        {
            var counts = new int[256];
            foreach (ref readonly var record in from.AsSpan((low + (int)((long)count * p / parts))..(low + (int)((long)count * (p + 1) / parts))))
                counts[Byte(record, depth)]++;
            places[p] = counts;
        });
        var starts = new int[257];
        int at = low;
        for (int b = 0; b < 256; b++)
        {
            starts[b] = at;
            for (int p = 0; p < parts; p++)
                (places[p][b], at) = (at, at + places[p][b]);
        }
        starts[256] = at;
        Parallel.For(0, parts, p =>
        {
            var next = places[p];
            foreach (ref readonly var record in from.AsSpan((low + (int)((long)count * p / parts))..(low + (int)((long)count * (p + 1) / parts))))
                to[next[Byte(record, depth)]++] = record;
        });
        for (int b = 0; b < 256 && starts[b] < _limit; b++)
            if (starts[b + 1] > starts[b])
                Cut(starts[b], starts[b + 1], depth + 1, !flipped, large);
    }

    private void Radix(int low, int high, int depth, bool flipped)
    {
        int count = high - low;
        T[] from = flipped ? _other : _data, to = flipped ? _data : _other;
        if (count <= Few)
        {
            var records = from.AsSpan(low, count);
            for (int i = 1; i < records.Length; i++)
            {
                var record = records[i];
                int at = i;
                for (; at > 0 && Compare(records[at - 1], record, _tie) > 0; at--)
                    records[at] = records[at - 1];
                records[at] = record;
            }
            if (flipped)
                records.CopyTo(_data.AsSpan(low));
            return;
        }
        depth = Differs(from.AsSpan(low, count), depth);
        if (depth == T.Words * 8)
        {
            Finish(low, high, flipped);
            return;
        }
        if (count > 4096)
            _ct.ThrowIfCancellationRequested();
        Span<int> starts = stackalloc int[257];
        Span<int> next = stackalloc int[256];
        starts.Clear();
        foreach (ref readonly var record in from.AsSpan(low, count))
            starts[Byte(record, depth) + 1]++;
        starts[0] = low;
        for (int b = 0; b < 256; b++)
        {
            starts[b + 1] += starts[b];
            next[b] = starts[b];
        }
        foreach (ref readonly var record in from.AsSpan(low, count))
            to[next[Byte(record, depth)]++] = record;
        for (int b = 0; b < 256 && starts[b] < _limit; b++)
            if (starts[b + 1] > starts[b])
                Radix(starts[b], starts[b + 1], depth + 1, !flipped);
    }

    // A range of equal words: they are in their order already, unless the keys are longer.
    private void Finish(int low, int high, bool flipped)
    {
        if (flipped)
            _other.AsSpan(low..high).CopyTo(_data.AsSpan(low));
        if (_tie is not null)
            Merge(low, high);
    }

    private void Merge(int low, int high)
    {
        int count = high - low;
        if (count <= Few)
        {
            var records = _data.AsSpan(low, count);
            for (int i = 1; i < records.Length; i++)
            {
                var record = records[i];
                int at = i;
                for (; at > 0 && _tie!(Place(records[at - 1]), Place(record)) > 0; at--)
                    records[at] = records[at - 1];
                records[at] = record;
            }
            return;
        }
        _ct.ThrowIfCancellationRequested();
        int middle = low + count / 2;
        if (count > Many)
            Parallel.Invoke(() => Merge(low, middle), () => Merge(middle, high));
        else
        {
            Merge(low, middle);
            Merge(middle, high);
        }
        if (_tie!(Place(_data[middle - 1]), Place(_data[middle])) <= 0)
            return;
        // The first half is set aside; each range has its own part of the other array.
        _data.AsSpan(low..middle).CopyTo(_other.AsSpan(low));
        int left = low, right = middle, to = low;
        while (left < middle && right < high)
            _data[to++] = _tie(Place(_other[left]), Place(_data[right])) <= 0 ? _other[left++] : _data[right++];
        _other.AsSpan(left..middle).CopyTo(_data.AsSpan(to));
    }
}
