namespace HPD.ML.Text;

using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;

// Merging. Both stages are the same work over one array of tokens, in which a gap stands between the units that a token may
// not cross: the different pieces with their counts in the first stage, the texts in the second. Nothing of that state is
// kept. It is made again from the pieces and the merges so far, which cuts them the same way because every merge makes a
// token that did not exist before.
public sealed partial class TokenizerTrainer
{
    // A token stands where it starts and stays as long as what it was made of. The further places say, with a negative
    // number, how far back it starts. So a merge moves nothing.
    private const int Gap = int.MinValue;

    // A phrase token reaches into at most this many words, as in SuperBPE: longer ones only keep text by heart.
    private const int PhraseWords = 4;

    private void LearnMerges(int wanted, IProgress<TokenizerProgress>? progress, CancellationToken cancellationToken)
    {
        var words = Cut(_merges.Count, cancellationToken);
        var tokens = new Tokens(FirstByte, CollectionsMarshal.AsSpan(_merges));

        long length = 1;
        foreach (var piece in _pieces.Pieces)
            length += piece.Count + 1;
        var corpus = new Corpus(Length(length), tokens);
        var owners = new int[corpus.Cells.Length];
        for (var word = 0; word < _pieces.Pieces.Count; word++)
        {
            var from = corpus.End;
            corpus.Append(words[word]);
            owners.AsSpan(from..corpus.End).Fill(word);
        }

        Learn(corpus, owners, tokens, _merges, wanted, TokenizerStage.Merging, progress, cancellationToken);
    }

    private void LearnPhrases(int wanted, IProgress<TokenizerProgress>? progress, CancellationToken cancellationToken)
    {
        var words = Cut(_phraseBase, cancellationToken);
        var tokens = new Tokens(FirstByte, CollectionsMarshal.AsSpan(_merges)[.._phraseBase]);

        // What a phrase token is made of is counted in the tokens of the first stage.
        tokens.Spans.AsSpan().Fill(1);
        foreach (var (left, right) in _phraseMerges)
            tokens.Add(left, right);

        long length = 1;
        foreach (var sequence in _texts)
            foreach (var word in sequence)
                length += word == EndOfText ? 1 : words.Lengths[word];
        var corpus = new Corpus(Length(length), tokens);
        var pairs = Pairs(CollectionsMarshal.AsSpan(_phraseMerges), FirstMerge + _phraseBase);
        var text = new List<int>();
        foreach (var sequence in _texts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var word in sequence)
            {
                if (word != EndOfText)
                {
                    text.AddRange(words[word]);
                    continue;
                }

                var merged = CollectionsMarshal.AsSpan(text);
                corpus.Append(merged[..BpeModel.Merge(merged, pairs)]);
                text.Clear();
            }
        }

        Learn(corpus, null, tokens, _phraseMerges, wanted, TokenizerStage.Phrases, progress, cancellationToken);
    }

    private static int Length(long length)
        => length <= Array.MaxLength
            ? (int)length
            : throw new InvalidOperationException($"Training would work on {length} tokens at once, and at most "
                + $"{Array.MaxLength} fit. Give it less text.");

    /// <summary>
    /// Merges the most frequent pair until there are as many merges as wanted or no pair is left. A pair at a place counts
    /// once, or with <paramref name="owners"/> as often as the piece that owns the place occurs.
    /// </summary>
    private void Learn(
        Corpus corpus, int[]? owners, Tokens tokens, List<(int Left, int Right)> merges, int wanted, TokenizerStage stage,
        IProgress<TokenizerProgress>? progress, CancellationToken cancellationToken)
    {
        var cells = corpus.Cells;
        var counts = _pieces.Counts;
        var pairs = new PairTable();
        for (var pass = 0; pass < 2; pass++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var spans = tokens.Spans;
            for (var place = 1; place < cells.Length; place++)
            {
                var left = cells[place];
                if (left < 0)
                    continue;
                var right = cells[place + spans[left]];
                if (right == Gap)
                    continue;
                if (pass == 0)
                    pairs.Count(left, right, Times(place));
                else
                    pairs.Fill(left, right, place);
            }

            if (pass == 0)
                pairs.Allocate();
        }

        pairs.Queue();

        while (merges.Count < wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pairs.Take(out var left, out var right, out var count, out var places))
                return;
            if (!tokens.CanJoin(left, right)
                || stage == TokenizerStage.Phrases && !tokens.CanBePhrase(left, right, PhraseWords))
                continue;
            var joined = tokens.Add(left, right);
            var spans = tokens.Spans;

            // In rising order, so of overlapping occurrences the leftmost is merged.
            foreach (var place in places)
            {
                if (cells[place] != left)
                    continue;
                var middle = place + spans[left];
                if (cells[middle] != right)
                    continue;

                var times = Times(place);
                if (cells[place - 1] != Gap)
                {
                    var before = cells[place - 1] >= 0 ? place - 1 : place - 1 + cells[place - 1];
                    pairs.Remove(cells[before], left, times);
                    pairs.Add(cells[before], joined, times, before);
                }

                pairs.Remove(left, right, times);
                var after = middle + spans[right];
                if (cells[after] != Gap)
                {
                    pairs.Remove(right, cells[after], times);
                    pairs.Add(joined, cells[after], times, place);
                }

                cells[place] = joined;
                cells[middle] = place - middle;
                cells[after - 1] = place - (after - 1);
            }

            pairs.Seal();
            merges.Add((left, right));
            progress?.Report(new(stage, merges.Count, wanted, count));
        }

        long Times(int place) => owners is null ? 1 : counts[owners[place]];
    }

    /// <summary>The different pieces cut into tokens by the first merges, all in one array.</summary>
    private sealed record Words(int[] Tokens, int[] Starts, int[] Lengths)
    {
        public Span<int> this[int word] => Tokens.AsSpan(Starts[word], Lengths[word]);
    }

    private Words Cut(int merges, CancellationToken cancellationToken)
    {
        var count = _pieces.Pieces.Count;
        var starts = new int[count];
        var lengths = new int[count];
        long total = 0;
        for (var word = 0; word < count; word++)
        {
            starts[word] = (int)total;
            lengths[word] = _pieces.Pieces[word].Count;
            total = Length(total + lengths[word]);
        }

        var words = new Words(new int[total], starts, lengths);
        var pairs = Pairs(CollectionsMarshal.AsSpan(_merges)[..merges], FirstMerge);
        Parallel.For(0, count,
            new ParallelOptions { MaxDegreeOfParallelism = Options.MaxDegreeOfParallelism, CancellationToken = cancellationToken },
            word =>
            {
                var tokens = words[word];
                var bytes = _pieces.Pieces[word].AsSpan();
                for (var i = 0; i < bytes.Length; i++)
                    tokens[i] = FirstByte + bytes[i];
                lengths[word] = BpeModel.Merge(tokens, pairs);
            });
        return words;
    }

    private static Dictionary<Pair, (int Rank, int Result)> Pairs(ReadOnlySpan<(int Left, int Right)> merges, int firstNumber)
    {
        var pairs = new Dictionary<Pair, (int, int)>(merges.Length);
        for (var rank = 0; rank < merges.Length; rank++)
            pairs.Add(new Pair(merges[rank].Left, merges[rank].Right), (rank, firstNumber + rank));
        return pairs;
    }

    /// <summary>The units to merge in, each a run of tokens, with a gap before the first and after each.</summary>
    private sealed class Corpus
    {
        private readonly Tokens _tokens;

        public Corpus(int length, Tokens tokens)
        {
            (Cells, _tokens) = (new int[length], tokens);
            Cells[0] = Gap;
        }

        public int[] Cells { get; }

        /// <summary>Where the next unit starts.</summary>
        public int End { get; private set; } = 1;

        public void Append(ReadOnlySpan<int> tokens)
        {
            var at = End;
            var spans = _tokens.Spans;
            foreach (var token in tokens)
            {
                Cells[at] = token;
                for (var back = 1; back < spans[token]; back++)
                    Cells[at + back] = -back;
                at += spans[token];
            }

            Cells[at] = Gap;
            End = at + 1;
        }
    }

    /// <summary>The bytes of the tokens there are, how much each covers, and what may be merged.</summary>
    private sealed class Tokens
    {
        private readonly List<byte[]?> _bytes = [];
        private readonly HashSet<byte[]> _known = new(new BpeModel.PieceComparer());
        private int[] _spans = new int[512];

        public Tokens(int firstByte, ReadOnlySpan<(int Left, int Right)> merges)
        {
            for (var number = 0; number < firstByte; number++)
                _bytes.Add(null);
            for (var value = 0; value < 256; value++)
                Keep([(byte)value], 1);
            foreach (var (left, right) in merges)
                Add(left, right);
        }

        /// <summary>
        /// How many places of the corpus each token covers, by its number. Its length is that of the list of tokens or
        /// more, and it is a new array after a call of <see cref="Add"/> that needed one.
        /// </summary>
        public int[] Spans => _spans;

        public int Add(int left, int right)
        {
            Keep([.. _bytes[left]!, .. _bytes[right]!], _spans[left] + _spans[right]);
            return _bytes.Count - 1;
        }

        private void Keep(byte[] bytes, int span)
        {
            if (_bytes.Count == _spans.Length)
                Array.Resize(ref _spans, 2 * _spans.Length);
            _spans[_bytes.Count] = span;
            _bytes.Add(bytes);
            _known.Add(bytes);
        }

        /// <summary>
        /// Whether the two give a token that is not there yet. Were it there, a text could be cut differently by
        /// <see cref="Tokenizer.Encode"/> than in training. It happens only across pieces, in the second stage.
        /// </summary>
        public bool CanJoin(int left, int right)
        {
            var (a, b) = (_bytes[left]!, _bytes[right]!);
            var length = a.Length + b.Length;
            if (length > BpeModel.LengthLimit)
                return false;
            var joined = ArrayPool<byte>.Shared.Rent(length);
            a.CopyTo(joined, 0);
            b.CopyTo(joined, a.Length);
            var known = _known.GetAlternateLookup<ReadOnlySpan<byte>>().Contains(joined.AsSpan(0, length));
            ArrayPool<byte>.Shared.Return(joined);
            return !known;
        }

        /// <summary>A phrase token may not undo the grouping of digits, nor reach into too many words.</summary>
        public bool CanBePhrase(int left, int right, int mostWords)
        {
            var (a, b) = (_bytes[left]!, _bytes[right]!);
            if (Rune.DecodeLastFromUtf8(a, out var last, out _) == OperationStatus.Done && Rune.IsNumber(last)
                && Rune.DecodeFromUtf8(b, out var next, out _) == OperationStatus.Done && Rune.IsNumber(next))
                return false;

            var words = 0;
            var inWord = false;
            Count(a);
            Count(b);
            return words <= mostWords;

            void Count(ReadOnlySpan<byte> bytes)
            {
                // Half a character is no white space.
                while (!bytes.IsEmpty)
                {
                    var space = Rune.DecodeFromUtf8(bytes, out var rune, out var length) == OperationStatus.Done
                        && Rune.IsWhiteSpace(rune);
                    if (!space && !inWord)
                        words++;
                    inWord = !space;
                    bytes = bytes[Math.Max(length, 1)..];
                }
            }
        }
    }
}
