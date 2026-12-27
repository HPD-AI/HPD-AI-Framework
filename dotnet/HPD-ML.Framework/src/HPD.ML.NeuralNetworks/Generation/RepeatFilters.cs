namespace HPD.ML.NeuralNetworks;

using System.Buffers;

/// <summary>
/// Makes words that the text already has less likely: a positive score is divided by the penalty and a negative one
/// multiplied, once for each word however often it came. Below 1 it favors them.
/// </summary>
public sealed class RepeatPenaltyFilter : ITokenFilter
{
    private readonly float _penalty;
    private readonly int? _window;

    /// <param name="penalty">Above 0; 1 changes nothing.</param>
    /// <param name="window">How many of the last words count, the prompt included; null for all.</param>
    public RepeatPenaltyFilter(float penalty, int? window = null)
    {
        _penalty = penalty > 0 && float.IsFinite(penalty)
            ? penalty
            : throw new ArgumentOutOfRangeException(nameof(penalty), penalty, "The repeat penalty must be above 0.");
        _window = SeenWords.Checked(window);
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        using var seen = new SeenWords(scores.Length);
        foreach (int id in SeenWords.Last(context.Tokens, _window))
            if (seen.First(id))
                scores[id] = scores[id] < 0 ? scores[id] * _penalty : scores[id] / _penalty;
    }
}

/// <summary>Takes the penalty off the score of every word that the text already has, once.</summary>
public sealed class PresencePenaltyFilter : ITokenFilter
{
    private readonly float _penalty;
    private readonly int? _window;

    /// <param name="penalty">What is taken off.</param>
    /// <param name="window">How many of the last words count, the prompt included; null for all.</param>
    public PresencePenaltyFilter(float penalty, int? window = null)
    {
        _penalty = float.IsFinite(penalty)
            ? penalty
            : throw new ArgumentOutOfRangeException(nameof(penalty), penalty, "The presence penalty must be finite.");
        _window = SeenWords.Checked(window);
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        using var seen = new SeenWords(scores.Length);
        foreach (int id in SeenWords.Last(context.Tokens, _window))
            if (seen.First(id))
                scores[id] -= _penalty;
    }
}

/// <summary>Takes the penalty off the score of a word once for every time that the text has it.</summary>
public sealed class FrequencyPenaltyFilter : ITokenFilter
{
    private readonly float _penalty;
    private readonly int? _window;

    /// <param name="penalty">What is taken off each time.</param>
    /// <param name="window">How many of the last words count, the prompt included; null for all.</param>
    public FrequencyPenaltyFilter(float penalty, int? window = null)
    {
        _penalty = float.IsFinite(penalty)
            ? penalty
            : throw new ArgumentOutOfRangeException(nameof(penalty), penalty, "The frequency penalty must be finite.");
        _window = SeenWords.Checked(window);
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        foreach (int id in SeenWords.Last(context.Tokens, _window))
            if ((uint)id < (uint)scores.Length)
                scores[id] -= _penalty;
    }
}

/// <summary>Rules out a word that would repeat a run of words that the text, prompt included, already has.</summary>
public sealed class NoRepeatNGramFilter : ITokenFilter
{
    private readonly int _size;

    /// <param name="size">How many words make a run. 1 means that no word comes twice.</param>
    public NoRepeatNGramFilter(int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        _size = size;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        var tokens = context.Tokens;
        if (tokens.Length < _size)
            return;
        var last = tokens[^(_size - 1)..];
        for (int i = 0; i + _size <= tokens.Length; i++)
            if ((uint)tokens[i + _size - 1] < (uint)scores.Length && tokens.Slice(i, _size - 1).SequenceEqual(last))
                scores[tokens[i + _size - 1]] = Scores.Out;
    }
}

/// <summary>One bit for each word, so that a penalty finds each only once. It makes no new arrays.</summary>
internal readonly ref struct SeenWords
{
    private readonly ulong[] _bits;
    private readonly int _words;

    public SeenWords(int words)
    {
        _words = words;
        _bits = ArrayPool<ulong>.Shared.Rent((words + 63) / 64);
        _bits.AsSpan(0, (words + 63) / 64).Clear();
    }

    /// <summary>Whether it is a word that the network has, asked about for the first time.</summary>
    public bool First(int id)
    {
        if ((uint)id >= (uint)_words || (_bits[id >> 6] & 1UL << id) != 0)
            return false;
        _bits[id >> 6] |= 1UL << id;
        return true;
    }

    public void Dispose() => ArrayPool<ulong>.Shared.Return(_bits);

    public static int? Checked(int? window)
        => window is null or >= 1
            ? window
            : throw new ArgumentOutOfRangeException(nameof(window), window, "The window is at least 1 word.");

    public static ReadOnlySpan<int> Last(ReadOnlySpan<int> tokens, int? window)
        => window < tokens.Length ? tokens[^window.Value..] : tokens;
}
