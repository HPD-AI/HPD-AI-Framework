namespace HPD.ML.Text;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

/// <summary>Byte pair encoding: the pieces, their numbers, and which two merge into which, in order.</summary>
/// <remarks>
/// The merges are in two stages. Those of the first are done inside each piece of the split. Those after it, of phrase
/// tokens, are then done over all the pieces of a text, so such a token can span words.
/// </remarks>
internal sealed partial class BpeModel
{
    // Far above any published vocabulary. They keep a damaged file from asking for much memory.
    internal const int NumberLimit = 1 << 22;
    internal const int LengthLimit = 1 << 16;
    private const byte Format = 2;

    /// <summary>From this many bytes on a queue finds the next merge, below it a scan (tiktoken's limit).</summary>
    private const int LongPiece = 100;

    private const int CachedLength = 64;
    private const int CacheLimit = 1 << 16;

    private readonly byte[]?[] _pieces;
    private readonly (int Left, int Right, int Result)[] _merges;
    private readonly Dictionary<Pair, (int Rank, int Result)> _pairs;
    private readonly Dictionary<Pair, (int Rank, int Result)> _phrasePairs;
    private readonly int _stage1;
    private readonly int[] _byteNumbers;

    private readonly ConcurrentDictionary<byte[], int[]> _cache = new(new PieceComparer());
    private int _cached;

    /// <param name="pieces">The bytes of each number, with null where a number has none.</param>
    /// <param name="merges">In order, the first being done first.</param>
    /// <param name="phraseMerges">How many at the end of the merges are of phrase tokens.</param>
    internal BpeModel(byte[]?[] pieces, (int Left, int Right, int Result)[] merges, int phraseMerges = 0)
    {
        (_pieces, _merges, _stage1) = (pieces, merges, merges.Length - phraseMerges);
        _byteNumbers = NoBytes();
        var seen = new HashSet<byte[]>(new PieceComparer());
        for (var number = 0; number < pieces.Length; number++)
        {
            if (pieces[number] is not { } piece)
                continue;
            if (piece.Length is 0 or > LengthLimit)
                throw new ArgumentException($"Piece {number} is {piece.Length} bytes long.");
            if (!seen.Add(piece))
                throw new ArgumentException($"Piece {number} has the same bytes as another.");
            if (piece.Length == 1)
                _byteNumbers[piece[0]] = number;
        }

        _pairs = new(_stage1);
        _phrasePairs = new(phraseMerges);
        for (var rank = 0; rank < merges.Length; rank++)
        {
            var (left, right, result) = merges[rank];
            var (a, b, joined) = (Required(left), Required(right), Required(result));
            if (joined.Length != a.Length + b.Length || !joined.AsSpan().StartsWith(a) || !joined.AsSpan().EndsWith(b))
                throw new ArgumentException($"Merge {rank} does not give the two pieces joined.");
            // A pair listed twice keeps its last place, as in Hugging Face.
            (rank < _stage1 ? _pairs : _phrasePairs)[new Pair(left, right)] = (rank, result);
        }

        byte[] Required(int number)
            => (uint)number < (uint)pieces.Length && pieces[number] is { } piece
                ? piece
                : throw new ArgumentException($"A merge names {number}, which has no piece.");
    }

    /// <summary>One above the largest number of a piece.</summary>
    public int Count => _pieces.Length;

    /// <summary>Whether there are phrase tokens, which <see cref="Join"/> makes.</summary>
    public bool HasPhrases => _phrasePairs.Count > 0;

    /// <summary>The merges in order, for tests.</summary>
    internal ReadOnlySpan<(int Left, int Right, int Result)> Merges => _merges;

    /// <summary>
    /// Adds the numbers of one piece, as <see cref="Splitter"/> cuts it, in UTF-8. Safe from any thread. With phrase
    /// tokens, give all the numbers of a text to <see cref="Join"/> afterwards.
    /// </summary>
    /// <exception cref="ArgumentException">A byte of the piece is not in the vocabulary.</exception>
    public void Encode(ReadOnlySpan<byte> piece, List<int> ids)
    {
        if (piece.Length is < 2 or > CachedLength)
        {
            Append(piece, ids);
            return;
        }

        var cache = _cache.GetAlternateLookup<ReadOnlySpan<byte>>();
        if (cache.TryGetValue(piece, out var known))
        {
            ids.AddRange(known);
            return;
        }

        var start = ids.Count;
        Append(piece, ids);
        if (cache.TryAdd(piece, CollectionsMarshal.AsSpan(ids)[start..].ToArray())
            && Interlocked.Increment(ref _cached) >= CacheLimit)
        {
            // Full. Starting again is cheap, and what is frequent is soon back.
            _cache.Clear();
            Interlocked.Exchange(ref _cached, 0);
        }
    }

    /// <summary>Does the merges of phrase tokens over the numbers of a whole text.</summary>
    public void Join(List<int> ids)
    {
        if (HasPhrases)
            CollectionsMarshal.SetCount(ids, Merge(CollectionsMarshal.AsSpan(ids), _phrasePairs));
    }

    // The bytes are written straight into the list and merged there.
    private void Append(ReadOnlySpan<byte> piece, List<int> ids)
    {
        var start = ids.Count;
        CollectionsMarshal.SetCount(ids, start + piece.Length);
        var parts = CollectionsMarshal.AsSpan(ids)[start..];
        for (var i = 0; i < piece.Length; i++)
        {
            if ((parts[i] = _byteNumbers[piece[i]]) >= 0)
                continue;
            CollectionsMarshal.SetCount(ids, start);
            ByteNumber(_byteNumbers, piece[i]); // which says what is missing
        }

        CollectionsMarshal.SetCount(ids, start + Merge(parts, _pairs));
    }

    /// <summary>The bytes of a piece, or none for a number that has no piece.</summary>
    public ReadOnlySpan<byte> Bytes(int id) => (uint)id < (uint)_pieces.Length ? _pieces[id] : default;

    /// <summary>Writes the pieces and the merges.</summary>
    public void Save(BinaryWriter writer)
    {
        writer.Write(Format);
        writer.Write7BitEncodedInt(_pieces.Count(piece => piece is not null));
        for (var number = 0; number < _pieces.Length; number++)
            if (_pieces[number] is { } piece)
            {
                writer.Write7BitEncodedInt(number);
                writer.Write7BitEncodedInt(piece.Length);
                writer.Write(piece);
            }

        writer.Write7BitEncodedInt(_merges.Length);
        foreach (var (left, right, result) in _merges)
        {
            writer.Write7BitEncodedInt(left);
            writer.Write7BitEncodedInt(right);
            writer.Write7BitEncodedInt(result);
        }

        writer.Write7BitEncodedInt(_merges.Length - _stage1);
    }

    /// <summary>Reads what <see cref="Save"/> wrote.</summary>
    /// <exception cref="InvalidDataException">The data is damaged or cut short.</exception>
    public static BpeModel Load(BinaryReader reader)
    {
        try
        {
            if (reader.ReadByte() != Format)
                throw new InvalidDataException("This is not a saved tokenizer of a known format.");

            // Lists grow with what is really there: a count in a damaged file is not trusted with memory.
            var pieces = new List<(int Number, byte[] Piece)>();
            var last = -1;
            for (var left = Number(NumberLimit + 1); left > 0; left--)
            {
                var number = Number(NumberLimit);
                if (number <= last)
                    throw new InvalidDataException("The pieces of the saved tokenizer are out of order.");
                var length = Number(LengthLimit + 1);
                var piece = reader.ReadBytes(length);
                if (piece.Length != length)
                    throw new EndOfStreamException();
                pieces.Add((last = number, piece));
            }

            var merges = new List<(int, int, int)>();
            for (var left = Number(NumberLimit + 1); left > 0; left--)
                merges.Add((Number(NumberLimit), Number(NumberLimit), Number(NumberLimit)));

            var phrases = Number(merges.Count + 1);

            var numbered = new byte[]?[last + 1];
            foreach (var (number, piece) in pieces)
                numbered[number] = piece;
            return new BpeModel(numbered, [.. merges], phrases);
        }
        catch (Exception error) when (error is EndOfStreamException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("The saved tokenizer is damaged. " + error.Message, error);
        }

        int Number(int limit)
        {
            var value = reader.Read7BitEncodedInt();
            return (uint)value < (uint)limit
                ? value
                : throw new InvalidDataException($"The saved tokenizer is damaged: {value} is out of range.");
        }
    }

    private static int[] NoBytes()
    {
        var numbers = new int[256];
        Array.Fill(numbers, -1);
        return numbers;
    }

    private static int ByteNumber(int[] byteNumbers, byte value)
        => byteNumbers[value] is var number and >= 0
            ? number
            : throw new ArgumentException($"The tokenizer has no piece for the byte 0x{value:X2}.");

    /// <summary>
    /// Merges the parts where they are, the earliest merge first and among equals the leftmost, and says how many parts
    /// are left at the start of the span.
    /// </summary>
    internal static int Merge(Span<int> parts, Dictionary<Pair, (int Rank, int Result)> pairs)
        => parts.Length >= LongPiece ? MergeByQueue(parts, pairs) : MergeByScan(parts, pairs);

    private static int MergeByScan(Span<int> parts, Dictionary<Pair, (int Rank, int Result)> pairs)
    {
        var count = parts.Length;
        // For the pair that starts at each part.
        Span<(int Rank, int Result)> next = stackalloc (int, int)[LongPiece];
        for (var i = 0; i < count - 1; i++)
            next[i] = Pair(pairs, parts[i], parts[i + 1]);

        while (count > 1)
        {
            var best = 0;
            for (var i = 1; i < count - 1; i++)
                if (next[i].Rank < next[best].Rank)
                    best = i;
            if (next[best].Rank == int.MaxValue)
                break;

            parts[best] = next[best].Result;
            parts[(best + 2)..count].CopyTo(parts[(best + 1)..]);
            if (best + 2 < count)
                next[(best + 2)..(count - 1)].CopyTo(next[(best + 1)..]);
            count--;
            if (best < count - 1)
                next[best] = Pair(pairs, parts[best], parts[best + 1]);
            if (best > 0)
                next[best - 1] = Pair(pairs, parts[best - 1], parts[best]);
        }

        return count;
    }

    private static int MergeByQueue(Span<int> parts, Dictionary<Pair, (int Rank, int Result)> pairs)
    {
        // A part is known by the place it starts at; the parts are a list linked both ways.
        var length = parts.Length;
        var before = ArrayPool<int>.Shared.Rent(length);
        var after = ArrayPool<int>.Shared.Rent(length);
        var next = ArrayPool<(int Rank, int Result)>.Shared.Rent(length);
        for (var i = 0; i < length; i++)
            (before[i], after[i]) = (i - 1, i + 1);

        // Ordered by rank, then by place. An entry whose pair has changed since is passed over.
        var queue = new PriorityQueue<int, long>();
        for (var i = 0; i < length; i++)
            Look(parts, i);

        while (queue.TryDequeue(out var start, out var priority))
        {
            if (next[start].Rank != (int)(priority >> 32))
                continue;

            var gone = after[start];
            parts[start] = next[start].Result;
            next[gone].Rank = int.MaxValue;
            after[start] = after[gone];
            if (after[start] < length)
                before[after[start]] = start;
            Look(parts, start);
            if (before[start] >= 0)
                Look(parts, before[start]);
        }

        var count = 0;
        for (var i = 0; i < length; i = after[i])
            parts[count++] = parts[i];

        ArrayPool<int>.Shared.Return(before);
        ArrayPool<int>.Shared.Return(after);
        ArrayPool<(int, int)>.Shared.Return(next);
        return count;

        void Look(Span<int> parts, int start)
        {
            var right = after[start];
            next[start] = right < length ? Pair(pairs, parts[start], parts[right]) : (int.MaxValue, 0);
            if (next[start].Rank != int.MaxValue)
                queue.Enqueue(start, (long)next[start].Rank << 32 | (uint)start);
        }
    }

    private static (int Rank, int Result) Pair(Dictionary<Pair, (int Rank, int Result)> pairs, int left, int right)
        => pairs.TryGetValue(new Pair(left, right), out var merge) ? merge : (int.MaxValue, 0);

    /// <summary>Compares pieces by their bytes, and looks them up from a span without copying it.</summary>
    internal sealed class PieceComparer : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] piece) => GetHashCode((ReadOnlySpan<byte>)piece);

        public bool Equals(ReadOnlySpan<byte> alternate, byte[] other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode(); // seeded anew in each process, so no text can be made to collide
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public byte[] Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }
}

/// <summary>Two neighbours, by their numbers. Ordered by the left one, then the right.</summary>
internal readonly record struct Pair(int Left, int Right) : IComparable<Pair>
{
    // Not the hash of the two as one long, which is their XOR: that puts thousands of pairs on the same value.
    public override int GetHashCode() => HashCode.Combine(Left, Right);

    public int CompareTo(Pair other) => Left != other.Left ? Left.CompareTo(other.Left) : Right.CompareTo(other.Right);
}
