namespace HPD.ML.Text;

using System.Collections.Concurrent;
using System.Text;

/// <summary>
/// Learns a tokenizer of byte pair encoding. It can be stopped, saved, loaded and gone on with, and grown into a larger
/// one. Whichever way it gets there, the tokenizer is the one that the same texts and options give in one run.
/// </summary>
/// <remarks>
/// <para>
/// First <see cref="Add"/> the texts, then <see cref="Train(IProgress{TokenizerProgress}?, CancellationToken)"/>. What it
/// keeps is each different piece of the texts with its count, and the merges; with phrase tokens also the order of the
/// pieces. It does not keep the texts. Use it from one thread at a time.
/// </para>
/// <para>
/// The most frequent pair of neighbours is merged, again and again. Of pairs that occur equally often the one with the
/// smaller left number wins, then the smaller right number. A pair whose bytes are already a token is never merged.
/// </para>
/// </remarks>
public sealed partial class TokenizerTrainer
{
    private const int BatchCharacters = 1 << 18;

    // The ends of texts in the sequences.
    private const int EndOfText = -1;

    private readonly PieceCounts _pieces = new();

    // The texts as the places of their pieces in _pieces, each followed by EndOfText. Only with phrase tokens.
    private readonly List<int[]> _texts = [];

    private readonly List<(int Left, int Right)> _merges = [];
    private readonly List<(int Left, int Right)> _phraseMerges = [];

    // How many merges of the first stage the phrase merges were learned on top of.
    private int _phraseBase;

    private bool _trained, _spoiled;

    /// <exception cref="ArgumentException">The options do not fit together.</exception>
    public TokenizerTrainer(TokenizerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string[] markers = [.. options.Markers ?? throw new ArgumentException("Markers is null.", nameof(options))];
        if (markers.Any(string.IsNullOrEmpty) || markers.Distinct(StringComparer.Ordinal).Count() != markers.Length)
            throw new ArgumentException("A marker is empty or listed twice.", nameof(options));
        if (!Enum.IsDefined(options.Split))
            throw new ArgumentException("The split rule is not one of Split.", nameof(options));
        if (options.MaxDegreeOfParallelism is 0 or < -1)
            throw new ArgumentException("MaxDegreeOfParallelism must be -1 or at least 1.", nameof(options));
        Options = options with { Markers = Array.AsReadOnly(markers) };
        Check(options.Size, options.PhraseTokens);
    }

    /// <summary>What was asked for.</summary>
    public TokenizerOptions Options { get; }

    // The number of the byte 0. The markers are below it, and the merges follow the bytes.
    private int FirstByte => Options.Markers.Count;

    private int FirstMerge => FirstByte + 256;

    /// <summary>
    /// Counts the pieces of these texts. It can be called several times before training; how the texts are divided between
    /// the calls, and their order, changes nothing.
    /// </summary>
    /// <param name="texts">Read once, a part at a time, on the calling thread. Nulls are passed over.</param>
    /// <param name="progress">Told how many texts of this call have been read.</param>
    /// <param name="cancellationToken">
    /// Stops with an <see cref="OperationCanceledException"/>. Only some of the texts have then been counted, so the trainer
    /// cannot be used any more. The same holds when reading the texts fails.
    /// </param>
    /// <exception cref="InvalidOperationException">Training has already started.</exception>
    public void Add(
        IEnumerable<string> texts, IProgress<TokenizerProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        Usable();
        if (_trained)
            throw new InvalidOperationException("Texts cannot be added once training has started: what has been merged "
                + "would not be what all the texts together give.");
        cancellationToken.ThrowIfCancellationRequested();

        // Not unlimited: every batch that is being counted holds texts and counts of its own.
        var degree = Options.MaxDegreeOfParallelism > 0 ? Options.MaxDegreeOfParallelism : Environment.ProcessorCount;
        long read = 0;
        var gate = new Lock();
        var readers = new ConcurrentBag<Reader>();
        var counting = new Queue<Task>();

        void Count(List<string> batch)
        {
            if (!readers.TryTake(out var reader))
                reader = new Reader(Options);
            reader.Read(batch, cancellationToken);
            lock (gate)
            {
                var places = reader.Places;
                places.Clear();
                for (var i = 0; i < reader.Pieces.Pieces.Count; i++)
                    places.Add(_pieces.Add(reader.Pieces.Pieces[i], reader.Pieces.Counts[i]));
                if (Options.PhraseTokens > 0)
                {
                    var sequence = reader.Sequence.ToArray();
                    for (var i = 0; i < sequence.Length; i++)
                        if (sequence[i] != EndOfText)
                            sequence[i] = places[sequence[i]];
                    _texts.Add(sequence);
                }

                progress?.Report(new(TokenizerStage.Reading, read += batch.Count, 0, 0));
            }

            readers.Add(reader);
        }

        _spoiled = true; // until all of them are in
        try
        {
            // The texts are read on this thread, and only counted on others. A sequence may depend on that: what
            // File.ReadLines gives shares one open file with its copy for another thread, and can then be read only once.
            foreach (var batch in Batches(texts, cancellationToken))
            {
                if (degree == 1)
                {
                    Count(batch);
                    continue;
                }

                if (counting.Count == degree)
                    counting.Dequeue().GetAwaiter().GetResult();
                counting.Enqueue(Task.Run(() => Count(batch)));
            }

            while (counting.TryDequeue(out var task))
                task.GetAwaiter().GetResult();
        }
        finally
        {
            // Also after a failure, nothing goes on counting once this returns.
            Task.WaitAny(Task.WhenAll(counting));
        }

        cancellationToken.ThrowIfCancellationRequested();
        _spoiled = false;
    }

    /// <summary>The tokenizer of <see cref="Options"/>.</summary>
    public Tokenizer Train(IProgress<TokenizerProgress>? progress = null, CancellationToken cancellationToken = default)
        => Train(Options.Size, Options.PhraseTokens, progress, cancellationToken);

    /// <summary>
    /// The tokenizer of another size, which is the one that training for that size at once gives. Only the merges that are
    /// still missing are learned.
    /// </summary>
    /// <remarks>
    /// Without phrase tokens, a larger tokenizer holds all of a smaller one with the same numbers. Phrase tokens are learned
    /// on top of the others, so when the number of those changes, the phrase tokens are learned again.
    /// </remarks>
    /// <param name="size">As <see cref="TokenizerOptions.Size"/>.</param>
    /// <param name="phraseTokens">
    /// As <see cref="TokenizerOptions.PhraseTokens"/>. Above 0 only if it was above 0 in <see cref="Options"/>.
    /// </param>
    /// <param name="progress">Told after each merge.</param>
    /// <param name="cancellationToken">
    /// Stops with an <see cref="OperationCanceledException"/> between two merges. The merges done so far are kept: call this
    /// again, now or after <see cref="Save"/> and <see cref="Load"/>, to go on.
    /// </param>
    /// <exception cref="InvalidOperationException">No texts with anything in them have been added.</exception>
    public Tokenizer Train(
        int size, int phraseTokens, IProgress<TokenizerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Usable();
        Check(size, phraseTokens);
        if (phraseTokens > 0 && Options.PhraseTokens == 0)
            throw new ArgumentException("This trainer did not keep the order of the pieces, which phrase tokens need. "
                + "Make one with PhraseTokens above 0 and add the texts again.", nameof(phraseTokens));
        if (_pieces.Pieces.Count == 0)
            throw new InvalidOperationException("There is nothing to learn from: add texts first.");
        cancellationToken.ThrowIfCancellationRequested();
        _trained = true;

        var wanted = size - FirstMerge - phraseTokens;
        if (wanted > _merges.Count)
            LearnMerges(wanted, progress, cancellationToken);
        var first = Math.Min(wanted, _merges.Count);

        var phrases = 0;
        if (phraseTokens > 0)
        {
            if (_phraseBase != first)
            {
                _phraseMerges.Clear();
                _phraseBase = first;
            }

            if (phraseTokens > _phraseMerges.Count)
                LearnPhrases(phraseTokens, progress, cancellationToken);
            phrases = Math.Min(phraseTokens, _phraseMerges.Count);
        }

        return Build(first, phrases);
    }

    private Tokenizer Build(int first, int phrases)
    {
        var pieces = new byte[]?[FirstMerge + first + phrases];
        for (var value = 0; value < 256; value++)
            pieces[FirstByte + value] = [(byte)value];
        var merges = new (int, int, int)[first + phrases];
        for (var rank = 0; rank < merges.Length; rank++)
        {
            var (left, right) = rank < first ? _merges[rank] : _phraseMerges[rank - first];
            merges[rank] = (left, right, FirstMerge + rank);
            pieces[FirstMerge + rank] = [.. pieces[left]!, .. pieces[right]!];
        }

        var markers = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var number = 0; number < FirstByte; number++)
            markers.Add(Options.Markers[number], number);
        return Tokenizer.Trained(new BpeModel(pieces, merges, phrases), Options.Split, markers);
    }

    private void Check(int size, int phraseTokens)
    {
        if (phraseTokens < 0)
            throw new ArgumentOutOfRangeException(nameof(phraseTokens), phraseTokens, "It cannot be below 0.");
        var least = (long)FirstMerge + phraseTokens;
        if (size < least || size > BpeModel.NumberLimit)
            throw new ArgumentOutOfRangeException(nameof(size), size,
                $"It must be from {least} (the markers, the 256 bytes and the phrase tokens) to {BpeModel.NumberLimit}.");
    }

    private void Usable()
    {
        if (_spoiled)
            throw new InvalidOperationException("Reading the texts was stopped part of the way, so what is counted is "
                + "not all of them. Make a new trainer.");
    }

    private static IEnumerable<List<string>> Batches(IEnumerable<string> texts, CancellationToken cancellationToken)
    {
        var batch = new List<string>();
        var characters = 0;
        foreach (var text in texts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (text is null)
                continue;
            batch.Add(text);
            characters += Math.Min(text.Length, BatchCharacters);
            if (characters >= BatchCharacters || batch.Count == 4096)
            {
                yield return batch;
                (batch, characters) = ([], 0);
            }
        }

        if (batch.Count > 0)
            yield return batch;
    }

    /// <summary>What one thread counts of one batch, used again for the next.</summary>
    private sealed class Reader(TokenizerOptions options)
    {
        private byte[] _bytes = new byte[256];

        public PieceCounts Pieces { get; } = new();

        public List<int> Sequence { get; } = [];

        // Where each piece of this batch is among all of them.
        public List<int> Places { get; } = [];

        public void Read(List<string> batch, CancellationToken cancellationToken)
        {
            Pieces.Clear();
            Sequence.Clear();
            var phrases = options.PhraseTokens > 0;
            foreach (var text in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int start = 0, end; start < text.Length; start = end)
                {
                    end = Splitter.End(text, start, options.Split);
                    var piece = text.AsSpan(start, end - start);
                    var most = Encoding.UTF8.GetMaxByteCount(piece.Length);
                    if (most > _bytes.Length)
                        _bytes = new byte[Math.Max(most, 2 * _bytes.Length)];
                    var number = Pieces.Add(_bytes.AsSpan(0, Encoding.UTF8.GetBytes(piece, _bytes)));
                    if (phrases)
                        Sequence.Add(number);
                }

                if (phrases)
                    Sequence.Add(EndOfText);
            }
        }
    }
}
