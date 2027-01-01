namespace HPD.ML.Text;

using System.Runtime.InteropServices;

/// <summary>For training: how often each pair of neighbours occurs, at which places, and which occurs most.</summary>
/// <remarks>
/// A merge makes pairs with the new token and takes occurrences from others. So a pair gets all its places at once, when it
/// first appears, and after that only loses them. That is why the places of a pair are one stretch of a shared block, and
/// why the queue can be corrected late: a count in it is never too low.
/// </remarks>
internal sealed class PairTable
{
    private const int BlockSize = 1 << 16;

    private struct Stat
    {
        public int Left, Right;
        public long Count;
        public int[]? Places;
        public int Start, Length;
    }

    private readonly Dictionary<Pair, int> _numbers = [];
    private readonly List<Stat> _stats = [];
    private readonly List<int> _fresh = [];
    private readonly List<(int Pair, int Place)> _noted = [];

    // The highest count first, and among equals the smaller pair: the left number, then the right.
    private readonly PriorityQueue<int, (long Fewer, Pair Pair)> _queue = new();
    private int[] _block = [];
    private int _used;

    private Span<Stat> Stats => CollectionsMarshal.AsSpan(_stats);

    // While the pairs of the data as it is are counted: Count for each occurrence, then Allocate, then Fill for each again.

    public void Count(int left, int right, long count)
    {
        var number = Number(left, right); // first, as it may move the list
        ref var stat = ref Stats[number];
        stat.Count += count;
        stat.Length++;
    }

    public void Allocate()
    {
        var stats = Stats;
        foreach (var number in _fresh)
            Room(ref stats[number]);
    }

    public void Fill(int left, int right, int place)
    {
        ref var stat = ref Stats[_numbers[new(left, right)]];
        stat.Places![stat.Start + stat.Length++] = place;
    }

    // While a merge is done: Remove and Add for what changes, then Seal.

    public void Remove(int left, int right, long count) => Stats[_numbers[new(left, right)]].Count -= count;

    /// <summary>One more occurrence of a pair that holds the new token.</summary>
    public void Add(int left, int right, long count, int place)
    {
        var number = Number(left, right);
        ref var stat = ref Stats[number];
        stat.Count += count;
        stat.Length++;
        _noted.Add((number, place));
    }

    public void Seal()
    {
        var stats = Stats;
        foreach (var number in _fresh)
            Room(ref stats[number]);
        foreach (var (number, place) in _noted)
        {
            ref var stat = ref stats[number];
            stat.Places![stat.Start + stat.Length++] = place;
        }

        _noted.Clear();
        Queue();
    }

    /// <summary>Puts the pairs that appeared since last time into the queue.</summary>
    public void Queue()
    {
        var stats = Stats;
        foreach (var number in _fresh)
        {
            ref var stat = ref stats[number];
            if (stat.Count > 0)
                _queue.Enqueue(number, (-stat.Count, new(stat.Left, stat.Right)));
            else
                stat.Places = null;
        }

        _fresh.Clear();
    }

    /// <summary>
    /// Takes the pair that occurs most. It is gone from the queue afterwards, so one that may not be merged is left out by
    /// not merging it. The places are in rising order; a pair may no longer be at some of them.
    /// </summary>
    public bool Take(out int left, out int right, out long count, out ReadOnlySpan<int> places)
    {
        while (_queue.TryDequeue(out var number, out var priority))
        {
            ref var stat = ref Stats[number];
            if (stat.Count > 0 && stat.Count != -priority.Fewer)
            {
                _queue.Enqueue(number, (-stat.Count, priority.Pair));
                continue;
            }

            (left, right, count) = (stat.Left, stat.Right, stat.Count);
            places = new(stat.Places, stat.Start, stat.Length);
            stat.Places = null;
            if (count > 0)
                return true;
        }

        (left, right, count) = (0, 0, 0);
        places = default;
        return false;
    }

    private int Number(int left, int right)
    {
        ref var number = ref CollectionsMarshal.GetValueRefOrAddDefault(_numbers, new Pair(left, right), out var known);
        if (!known)
        {
            number = _stats.Count;
            _stats.Add(new() { Left = left, Right = right });
            _fresh.Add(number);
        }

        return number;
    }

    // Gives the pair a stretch for as many places as it has counted, and starts counting them again as they are put in.
    private void Room(ref Stat stat)
    {
        if (stat.Length > BlockSize / 4)
            (stat.Places, stat.Start) = (new int[stat.Length], 0);
        else
        {
            if (stat.Length > _block.Length - _used)
                (_block, _used) = (new int[BlockSize], 0);
            (stat.Places, stat.Start) = (_block, _used);
            _used += stat.Length;
        }

        stat.Length = 0;
    }
}
