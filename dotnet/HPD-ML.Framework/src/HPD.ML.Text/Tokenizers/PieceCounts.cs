namespace HPD.ML.Text;

using System.Runtime.InteropServices;

/// <summary>
/// The different pieces of texts and how often each occurs. Their bytes lie one after another in large blocks, so a piece
/// that has been seen costs nothing, and a new one only its bytes.
/// </summary>
internal sealed class PieceCounts
{
    private const int BlockSize = 1 << 16;

    private readonly Dictionary<ArraySegment<byte>, int> _numbers = new(new Bytes());
    private readonly List<byte[]> _blocks = [];
    private int _block = -1, _used;

    /// <summary>The pieces, in the order they were first seen.</summary>
    public List<ArraySegment<byte>> Pieces { get; } = [];

    /// <summary>How often each piece occurs.</summary>
    public List<long> Counts { get; } = [];

    /// <summary>Counts a piece and returns its place in <see cref="Pieces"/>.</summary>
    public int Add(ReadOnlySpan<byte> piece, long count = 1)
    {
        if (_numbers.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(piece, out var number))
        {
            CollectionsMarshal.AsSpan(Counts)[number] += count;
            return number;
        }

        var kept = Keep(piece);
        _numbers.Add(kept, number = Pieces.Count);
        Pieces.Add(kept);
        Counts.Add(count);
        return number;
    }

    /// <summary>Forgets all, and keeps the memory for what comes next.</summary>
    public void Clear()
    {
        _numbers.Clear();
        Pieces.Clear();
        Counts.Clear();
        (_block, _used) = (-1, 0);
    }

    private ArraySegment<byte> Keep(ReadOnlySpan<byte> piece)
    {
        if (_block < 0 || piece.Length > _blocks[_block].Length - _used)
        {
            (_block, _used) = (_block + 1, 0);
            if (_block == _blocks.Count)
                _blocks.Add(new byte[Math.Max(BlockSize, piece.Length)]);
            else if (_blocks[_block].Length < piece.Length)
                _blocks[_block] = new byte[piece.Length];
        }

        var kept = new ArraySegment<byte>(_blocks[_block], _used, piece.Length);
        piece.CopyTo(kept);
        _used += piece.Length;
        return kept;
    }

    private sealed class Bytes : IEqualityComparer<ArraySegment<byte>>,
        IAlternateEqualityComparer<ReadOnlySpan<byte>, ArraySegment<byte>>
    {
        public bool Equals(ArraySegment<byte> x, ArraySegment<byte> y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(ArraySegment<byte> piece) => GetHashCode((ReadOnlySpan<byte>)piece);

        public bool Equals(ReadOnlySpan<byte> alternate, ArraySegment<byte> other) => alternate.SequenceEqual(other);

        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode(); // seeded anew in each process, so no text can be made to collide
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public ArraySegment<byte> Create(ReadOnlySpan<byte> alternate) => alternate.ToArray();
    }
}
