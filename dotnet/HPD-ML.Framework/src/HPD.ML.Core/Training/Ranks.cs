namespace HPD.ML.Core;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;

/// <summary>
/// The values at some places of columns of numbers, as if each column were sorted: exact quantiles. Where the values fit
/// the memory budget, the columns are sorted. Where they do not, they are counted by the leading bits of each value, and
/// the data is read again to count the next bits within the groups that hold the places. Both give the same values,
/// whatever the batches: the order is that of <see cref="float.CompareTo(float)"/>, where NaN comes first, and -0 comes
/// before 0.
/// </summary>
/// <remarks>
/// Counting takes 8 bytes for each of 65,536 groups, 512 KB, for each column in the first pass, and as much for each
/// different group that holds a place of a column in the second. Where that does not fit, fewer bits are counted at a
/// time, in more passes.
/// </remarks>
internal sealed class Ranks : IDisposable
{
    private const int KeyBits = 32, MostBits = 16;

    private readonly string _learner;
    private readonly BatchPool _pool;
    private readonly bool _keep;
    private readonly int _bytesPerValue;
    private readonly MemoryReservation _held, _counting;

    private List<float>[]? _values;                     // while they fit
    private long[] _counts = [];                        // the values of each column, as the first pass found them
    private long[][]? _histograms;                      // per column, one histogram after another, one for each prefix
    private uint[][] _prefixes = [];                    // per column, the leading bits found so far, ascending
    private long[] _seen = [];
    private int _resolved, _bits;                       // the bits found before this pass, and those counted in it

    private Ranks(string learner, BatchPool pool, bool keep, int bytesPerValue)
        => (_learner, _pool, _keep, _bytesPerValue, _held, _counting)
            = (learner, pool, keep, bytesPerValue, pool.Reserve(), pool.Reserve());

    private float[][] _found = [];

    /// <summary>The values at the places that were asked for, in the order asked.</summary>
    public float[] Of(int column) => _found[column];

    /// <summary>Whether the values read so far are all held.</summary>
    public bool IsHolding => _values is not null;

    /// <summary>How many values the column has.</summary>
    public long Count(int column) => _counts[column];

    /// <summary>How many times the data was read.</summary>
    public int Passes { get; private set; }

    /// <summary>
    /// The values of a column in the order in which they came, or null if they were not held. Only with
    /// <c>keep</c>.
    /// </summary>
    public List<float>? Held(int column) => _keep ? _values?[column] : null;

    /// <param name="learner">Names the learner in errors.</param>
    /// <param name="pass">
    /// Reads all values once: it calls <see cref="Begin"/> and then <see cref="Add"/>. It is called once if the values
    /// fit, and must give the same values each time.
    /// </param>
    /// <param name="places">The places wanted of a column, from 0 to one less than its count.</param>
    /// <param name="keep">Whether <see cref="Held"/> is wanted.</param>
    /// <param name="bytesPerValue">What holding a value takes, with what the caller makes of it.</param>
    public static Ranks Find(
        string learner, Action<Ranks> pass, Func<int, long, long[]> places, bool keep = false, int bytesPerValue = 8,
        BatchPool? pool = null, CancellationToken ct = default)
    {
        var ranks = new Ranks(learner, pool ?? BatchPool.Shared, keep, bytesPerValue);
        try
        {
            ranks.Run(pass, places, ct);
            return ranks;
        }
        catch
        {
            ranks.Dispose();
            throw;
        }
    }

    /// <summary>Says how many columns there are; every call must say the same.</summary>
    public void Begin(int columns)
    {
        if (_values is not null || _histograms is not null)
        {
            if (columns != _counts.Length)
                throw Changed();
            return;
        }
        _counts = new long[columns];
        _seen = new long[columns];
        _values = new List<float>[columns];
        for (int c = 0; c < columns; c++)
            _values[c] = [];
        _prefixes = new uint[columns][];
        Array.Fill(_prefixes, [0u]);
    }

    /// <summary>Further values of a column.</summary>
    public void Add(int column, ReadOnlySpan<float> values)
    {
        _seen[column] += values.Length;
        if (_values is not null)
        {
            long more = values.Length * (long)_bytesPerValue;
            if (_held.Bytes + more <= AllRows.Most(_pool) && _values[column].Count + (long)values.Length <= Array.MaxLength / 2
                && _held.TryGrow(more))
            {
                _values[column].AddRange(values);
                return;
            }
            CountInstead();
        }
        Count(column, values);
    }

    private void Count(int column, ReadOnlySpan<float> values)
    {
        var histograms = _histograms![column];
        var prefixes = _prefixes[column];
        int shift = KeyBits - _resolved - _bits, mask = (1 << _bits) - 1;
        if (_resolved == 0)
        {
            foreach (float value in values)
                histograms[Key(value) >> shift]++;
            return;
        }
        foreach (float value in values)
        {
            uint key = Key(value);
            int group = prefixes.AsSpan().BinarySearch(key >> (KeyBits - _resolved));
            if (group >= 0)
                histograms[((long)group << _bits) + ((key >> shift) & mask)]++;
        }
    }

    private void CountInstead()
    {
        var held = _values!;
        _values = null;
        _held.Dispose();
        Allocate();
        for (int c = 0; c < held.Length; c++)
        {
            Count(c, CollectionsMarshal.AsSpan(held[c]));
            held[c] = null!;
        }
    }

    // As many bits as there is room for, in every histogram that this pass needs.
    private void Allocate()
    {
        long histograms = _prefixes.Sum(p => (long)p.Length);
        long room = PassLimits.Current.WorkBytes ?? _pool.Budget / 4;
        _counting.Dispose();
        for (_bits = Math.Min(MostBits, KeyBits - _resolved); _bits > 0; _bits--)
        {
            long bytes = histograms * sizeof(long) << _bits;
            if (bytes <= room && _counting.TryGrow(bytes))
                break;
        }
        if (_bits == 0)
            throw new MemoryBudgetException(
                $"{_learner} counts {_prefixes.Length:N0} columns, which does not fit the memory budget of {_pool.Budget:N0} " +
                "bytes. Raise BatchPool.Shared.Budget.");
        _histograms = [.. _prefixes.Select(p => new long[(long)p.Length << _bits])];
    }

    private void Run(Action<Ranks> pass, Func<int, long, long[]> places, CancellationToken ct)
    {
        pass(this);
        Passes = 1;
        _seen.CopyTo(_counts, 0);
        var wanted = new long[_counts.Length][];
        _found = new float[_counts.Length][];
        for (int c = 0; c < wanted.Length; c++)
        {
            wanted[c] = places(c, _counts[c]);
            _found[c] = new float[wanted[c].Length];
        }

        if (_values is not null)
        {
            for (int c = 0; c < wanted.Length; c++)
            {
                ct.ThrowIfCancellationRequested();
                var values = _keep ? _values[c].ToArray().AsSpan() : CollectionsMarshal.AsSpan(_values[c]);
                if (wanted[c].Length == 0)
                    continue;
                values.Sort();
                for (int i = 0; i < wanted[c].Length; i++)
                    _found[c][i] = At(values, checked((int)wanted[c][i]));
            }
            if (!_keep)
            {
                _values = null;
                _held.Dispose();
            }
            return;
        }

        // The places become places within a group: first all values of a column are one group.
        var within = wanted.Select(w => (long[])w.Clone()).ToArray();
        var prefix = wanted.Select(w => new uint[w.Length]).ToArray();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            for (int c = 0; c < wanted.Length; c++)
            {
                for (int i = 0; i < wanted[c].Length; i++)
                {
                    long at = (long)_prefixes[c].AsSpan().BinarySearch(prefix[c][i]) << _bits;
                    long rank = within[c][i];
                    uint group = 0;
                    for (; group < 1u << _bits && rank >= _histograms![c][at + group]; group++)
                        rank -= _histograms[c][at + group];
                    if (group == 1u << _bits)
                        throw Changed();
                    within[c][i] = rank;
                    prefix[c][i] = (prefix[c][i] << _bits) | group;
                }
            }
            _resolved += _bits;
            if (_resolved == KeyBits)
                break;

            for (int c = 0; c < wanted.Length; c++)
                _prefixes[c] = [.. prefix[c].Distinct().Order()];
            Allocate();
            Array.Clear(_seen);
            pass(this);
            Passes++;
            if (!_seen.AsSpan().SequenceEqual(_counts))
                throw Changed();
        }
        for (int c = 0; c < wanted.Length; c++)
            for (int i = 0; i < wanted[c].Length; i++)
                _found[c][i] = Value(prefix[c][i]);
        _histograms = null;
        _counting.Dispose();
    }

    private InvalidOperationException Changed()
        => new($"{_learner} reads the data more than once, and it was not the same the second time.");

    // Sorting does not order -0 and 0, so they are put in order here.
    private static float At(ReadOnlySpan<float> sorted, int place)
    {
        float value = sorted[place];
        if (value != 0)
            return float.IsNaN(value) ? float.NaN : value;
        int first = place;
        while (first > 0 && sorted[first - 1] == 0)
            first--;
        int negative = 0;
        for (int i = first; i < sorted.Length && sorted[i] == 0; i++)
            if (float.IsNegative(sorted[i]))
                negative++;
        return place - first < negative ? -0f : 0f;
    }

    // A number whose order as an unsigned whole number is the order of the values.
    private static uint Key(float value)
    {
        if (float.IsNaN(value))
            return 0;
        uint bits = BitConverter.SingleToUInt32Bits(value);
        return (bits & 0x8000_0000) != 0 ? ~bits : bits | 0x8000_0000;
    }

    private static float Value(uint key)
        => key == 0 ? float.NaN : BitConverter.UInt32BitsToSingle((key & 0x8000_0000) != 0 ? key & 0x7FFF_FFFF : ~key);

    public void Dispose()
    {
        _values = null;
        _held.Dispose();
        _counting.Dispose();
    }
}

/// <summary>
/// Data that a learner reads more than once, each time in its rows' own order, through <see cref="TrainingPasses"/>: a
/// stream that cannot be read again is kept on the first pass.
/// </summary>
internal sealed class Reread(IDataHandle data, IReadOnlyList<string> columns, CancellationToken ct) : IDisposable
{
    private TrainingPasses? _passes;

    public void Each(Action<ColumnBatch> work)
    {
        if (_passes is null)
            _passes = TrainingPasses.Read(data, columns, batch =>
            {
                ct.ThrowIfCancellationRequested();
                work(batch);
            }, ct: ct);
        else
            _passes.Each(work, ct);
    }

    public void Dispose() => _passes?.Dispose();
}
