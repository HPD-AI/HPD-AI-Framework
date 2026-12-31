namespace HPD.ML.NeuralNetworks;

using System.Diagnostics;
using System.Numerics;

/// <summary>Why an answer ended.</summary>
public enum StopReason
{
    /// <summary>Its last word is one of the <see cref="GenerationOptions.EndTokens"/>.</summary>
    EndToken,

    /// <summary>It reached <see cref="GenerationOptions.MaxNewTokens"/> or <see cref="GenerationOptions.MaxTotalTokens"/>.</summary>
    Length,

    /// <summary>The network cannot read further: it remembers no more positions.</summary>
    NetworkFull,

    /// <summary><see cref="GenerationOptions.MaxTime"/> passed.</summary>
    Time
}

/// <summary>One new word of one answer.</summary>
/// <param name="Answer">Which answer, from 0.</param>
/// <param name="Id">The word.</param>
/// <param name="Stopped">Why the answer ends with this word, or null if it goes on.</param>
public readonly record struct GeneratedToken(int Answer, int Id, StopReason? Stopped);

/// <summary>One whole answer.</summary>
/// <param name="Tokens">The new words, without the prompt.</param>
/// <param name="Stopped">Why it ended.</param>
public sealed record GeneratedAnswer(IReadOnlyList<int> Tokens, StopReason Stopped);

/// <summary>
/// Writes with a network, one word after another. The network takes word numbers as <c>[rows, length]</c> and gives
/// scores as <c>[rows, length, words]</c>. It is fed bit by bit, so its attention must be causal and remember, and it
/// stops where what it remembers is full.
/// </summary>
/// <remarks>
/// A generator may be used again, also while another of its runs is going on: each run has its own memory of the text.
/// The runs are lazy: a word is computed when it is asked for.
/// <para>
/// With a <see cref="Placement"/>, several devices write together and give the words of one device: each has its part of
/// the weights and of the memory of the text. It is the placement the network was trained with, or one that
/// <c>Placement.Suggest</c> gives for writing.
/// </para>
/// </remarks>
public sealed class Generator
{
    private readonly Module _network;
    private readonly GenerationOptions _options;
    private readonly Precision _precision;
    private readonly bool _repeatable;
    private readonly PlacementMap? _placement;
    private Step? _spare; // of an earlier run, so that the next need not record again

    /// <param name="network">The network to write with.</param>
    /// <param name="options">How words are picked.</param>
    /// <param name="precision">In how many bits an engine may compute matrix products.</param>
    /// <param name="placement">
    /// Which devices write together. If not given, one does: writing word by word on several is not faster unless the
    /// network is too large for one.
    /// </param>
    /// <param name="repeatable">
    /// Whether the same numbers must give the same scores to the last bit, as for <see cref="Step"/>. With false, a GPU may
    /// write faster, and two runs with one seed, or split in other ways, may then pick other words where two are almost
    /// equally likely.
    /// </param>
    public Generator(
        Module network, GenerationOptions? options = null, Precision precision = Precision.Float32, Placement? placement = null,
        bool repeatable = true)
    {
        ArgumentNullException.ThrowIfNull(network);
        _network = network;
        _options = options ?? new();
        _precision = precision;
        _repeatable = repeatable;
        _placement = placement?.Of(network);
        Filters = _options.MakeFilters();
    }

    /// <summary>
    /// What changes the scores before each word, in this order: what the options ask for, and any that you add, take
    /// away or move. A run uses the list as it is when it starts.
    /// </summary>
    public IList<ITokenFilter> Filters { get; }

    /// <summary>
    /// What writing after a prompt of this length takes on each device, caches included, without writing anything: that of
    /// reading the prompt or of one word, whichever takes more.
    /// </summary>
    /// <param name="promptLength">How many words the prompt has.</param>
    public PlacementReport Report(int promptLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(promptLength);
        var step = NewStep();
        int rows = _options.Answers;
        Values Words(int length) => new(new float[rows * length], rows, length);
        var one = step.Report(Words(1));
        int longest = Piece(promptLength);
        if (longest == 1)
            return one;
        var piece = step.Report(Words(longest));
        return piece.PeakBytes > one.PeakBytes ? piece : one;
    }

    // How many words of the prompt are read next, with so many left: a full chunk, and then the largest power of two that
    // is left. So a prompt takes few runs, and prompts of all lengths take no more than a few shapes of steps.
    private int Piece(int left) => left >= _options.PromptChunk ? _options.PromptChunk : 1 << BitOperations.Log2((uint)left);

    private Step NewStep() => new(
        x => [_network.Forward(x[0])], training: false, precision: _precision, placement: _placement, repeatable: _repeatable);

    /// <summary>The new words of the one answer to the prompt, one at a time.</summary>
    /// <param name="prompt">At least one word.</param>
    /// <param name="cancellationToken">Stops the run with an <see cref="OperationCanceledException"/>.</param>
    public IEnumerable<int> Run(IReadOnlyList<int> prompt, CancellationToken cancellationToken = default)
        => _options.Answers == 1
            ? Ids(RunAll(prompt, cancellationToken))
            : throw new InvalidOperationException(
                $"Run gives one answer, and {_options.Answers} are asked for. Use RunAll or Complete.");

    /// <summary>The new words of all answers as they come: in each round, one for each answer that goes on.</summary>
    public IEnumerable<GeneratedToken> RunAll(IReadOnlyList<int> prompt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        int[] words = [.. prompt];
        if (words.Length == 0)
            throw new ArgumentException("The prompt needs at least one word.", nameof(prompt));
        if (words.Any(id => id < 0))
            throw new ArgumentException("A word is a number from 0.", nameof(prompt));
        if (_options.MaxTotalTokens is { } total && words.Length + Math.Max(1, _options.MinNewTokens) > total)
            throw new ArgumentException(
                $"A prompt of {words.Length} words leaves too little room in MaxTotalTokens = {total}.", nameof(prompt));
        return Write(words, [.. Filters], cancellationToken);
    }

    /// <summary>All answers to the prompt, when all have ended.</summary>
    public IReadOnlyList<GeneratedAnswer> Complete(IReadOnlyList<int> prompt, CancellationToken cancellationToken = default)
    {
        var tokens = Enumerable.Range(0, _options.Answers).Select(_ => new List<int>()).ToArray();
        var stopped = new StopReason[_options.Answers];
        foreach (var (answer, id, reason) in RunAll(prompt, cancellationToken))
        {
            tokens[answer].Add(id);
            if (reason is { } why)
                stopped[answer] = why;
        }
        return [.. tokens.Select((t, i) => new GeneratedAnswer(t, stopped[i]))];
    }

    private static IEnumerable<int> Ids(IEnumerable<GeneratedToken> tokens)
    {
        foreach (var token in tokens)
            yield return token.Id;
    }

    private IEnumerable<GeneratedToken> Write(int[] prompt, ITokenFilter[] filters, CancellationToken cancel)
    {
        long started = Stopwatch.GetTimestamp();
        var step = Interlocked.Exchange(ref _spare, null) ?? NewStep();
        try
        {
            step.ClearCaches();
            int rows = _options.Answers, length = prompt.Length;
            var scores = ReadPrompt(step, prompt, cancel);

            var (most, limit) = Limit(step.Room, length);
            var texts = new int[rows][];
            for (int row = 0; row < rows; row++)
            {
                texts[row] = new int[length + Math.Min(most ?? 64, 4096)];
                prompt.CopyTo(texts[row], 0);
            }
            var done = new bool[rows];
            var next = new Values(new float[rows], rows, 1);
            Values[] input = [next]; // used again for every word

            for (int count = 0, going = rows; going > 0; count++)
            {
                cancel.ThrowIfCancellationRequested();
                int words = scores.Shape[2], last = scores.Shape[1] - 1;
                for (int row = 0; row < rows; row++)
                {
                    // An answer that has ended is still fed its last word, as the rows go together.
                    if (done[row])
                        continue;
                    if (length + count == texts[row].Length)
                        Array.Resize(ref texts[row], texts[row].Length * 2);

                    var mine = scores.Data.AsSpan((row * (last + 1) + last) * words, words);
                    int id = Pick(mine, new TokenContext(texts[row].AsSpan(0, length + count), length, most, _options.Seed ?? 0, row), filters);
                    texts[row][length + count] = id;
                    next.Data[row] = id;

                    StopReason? stopped =
                        _options.EndTokens.Contains(id) ? StopReason.EndToken
                        : count + 1 == most ? limit
                        : _options.MaxTime is { } time && Stopwatch.GetElapsedTime(started) >= time ? StopReason.Time
                        : null;
                    if (stopped is not null)
                    {
                        done[row] = true;
                        going--;
                    }
                    yield return new(row, id, stopped);
                }
                if (going > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    scores = step.Run(input)[0];
                }
            }
        }
        finally
        {
            Volatile.Write(ref _spare, step);
        }
    }

    // In pieces, the same text in every row. Gives the scores of the last run.
    private Values ReadPrompt(Step step, int[] prompt, CancellationToken cancel)
    {
        int rows = _options.Answers;
        var made = new Dictionary<int, Values>(); // one array for each length of a piece
        Values? scores = null;
        for (int at = 0; at < prompt.Length;)
        {
            cancel.ThrowIfCancellationRequested();
            int size = Piece(prompt.Length - at);
            if (!made.TryGetValue(size, out var input))
                made[size] = input = new Values(new float[rows * size], rows, size);
            for (int row = 0; row < rows; row++)
            for (int i = 0; i < size; i++)
                input.Data[row * size + i] = prompt[at + i];
            try
            {
                scores = step.Run(input)[0];
            }
            catch (ArgumentException) when (at == 0 && size > 1)
            {
                // A first piece that is longer than the network remembers fails before anything says how much that is.
                // One word says it, and then the whole prompt is named. The caches are emptied before the next run.
                step.Run(new Values(new float[rows], rows, 1));
                CheckRoom(step, prompt.Length);
                throw;
            }
            at += size;

            if (step.Forgets)
                throw new InvalidOperationException(
                    "A MultiHeadAttention of this network remembers nothing, so it cannot write word by word. Give it remember.");
            CheckRoom(step, prompt.Length);
            if (scores.Shape.Length != 3 || scores.Shape[0] != rows || scores.Shape[1] != size)
                throw new InvalidOperationException(
                    $"To write, a network takes [rows, length] and gives [rows, length, words]. This one gives {scores} " +
                    $"for [{rows}, {size}].");
        }
        return scores!;
    }

    private static void CheckRoom(Step step, int prompt)
    {
        if (prompt > step.Room)
            throw new ArgumentException(
                $"A prompt of {prompt} words is longer than the {step.Room} positions that the network remembers.");
    }

    /// <summary>How many new words there can be at most, and what it is called when an answer gets there.</summary>
    private (int? Most, StopReason Reason) Limit(int room, int prompt)
    {
        int? most = _options.MaxNewTokens ?? _options.MaxTotalTokens - prompt;
        var reason = StopReason.Length;
        // The last new word is never read, so there is room for one more than the network can read.
        if (room != int.MaxValue && !(most <= room - prompt + 1))
            (most, reason) = (room - prompt + 1, StopReason.NetworkFull);
        if (most < _options.MinNewTokens)
            throw new ArgumentException(
                $"The network has room for {most} new words after this prompt, fewer than MinNewTokens = {_options.MinNewTokens}.");
        if (most is null && _options.ForcedLastToken is not null)
            throw new InvalidOperationException("ForcedLastToken needs a length: set MaxNewTokens or MaxTotalTokens.");
        return (most, reason);
    }

    private int Pick(Span<float> scores, in TokenContext context, ITokenFilter[] filters)
    {
        foreach (var filter in filters)
            filter.Apply(scores, context);

        int best = 0;
        float max = float.NegativeInfinity;
        for (int i = 0; i < scores.Length; i++)
        {
            if (float.IsNaN(scores[i]))
                throw new InvalidOperationException(
                    "A score is NaN, so no word can be picked. Check the network's numbers, or set RemoveNotFinite.");
            if (scores[i] > max)
                (best, max) = (i, scores[i]);
        }
        if (max == float.NegativeInfinity)
            throw new InvalidOperationException("Every word is ruled out, so none can be picked. Loosen the settings.");
        if (_options.Temperature == 0)
            return best;
        if (float.IsPositiveInfinity(max))
            throw new InvalidOperationException("A score is infinite, so none can be sampled. Set RemoveNotFinite.");

        double at = context.Pick * Scores.Total(scores, max), sum = 0;
        for (int i = 0; i < scores.Length; i++)
            if ((sum += Math.Exp((double)scores[i] - max)) > at)
                return i;
        return best; // only if rounding left the sum just short
    }
}
