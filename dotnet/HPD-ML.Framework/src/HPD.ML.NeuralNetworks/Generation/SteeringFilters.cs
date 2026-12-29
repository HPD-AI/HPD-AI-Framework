namespace HPD.ML.NeuralNetworks;

/// <summary>A score to add to the last word of a run of words, when the text ends with the words before it.</summary>
/// <param name="Tokens">The run. A single word is always boosted.</param>
/// <param name="Boost">What is added: below 0 makes it less likely.</param>
public sealed record SequenceBoost(IReadOnlyList<int> Tokens, float Boost);

/// <summary>
/// The score of the end of a text grows once an answer is longer than <paramref name="After"/> new words, the more the
/// longer: its size times (<paramref name="Factor"/> to the power of the words beyond, less 1) is added.
/// </summary>
/// <param name="After">How many new words cost nothing.</param>
/// <param name="Factor">Above 0; above 1 to make answers end.</param>
public readonly record struct GrowingLengthPenalty(int After, float Factor);

/// <summary>Adds scores to words that end a given run of words (sequence bias).</summary>
public sealed class SequenceBoostFilter : ITokenFilter
{
    private readonly (int[] Tokens, float Boost)[] _boosts;

    public SequenceBoostFilter(IEnumerable<SequenceBoost> boosts)
    {
        ArgumentNullException.ThrowIfNull(boosts);
        _boosts = [.. boosts.Select(b => (Sequences.Checked(b.Tokens, nameof(boosts)), b.Boost))];
        if (_boosts.Any(b => !float.IsFinite(b.Boost)))
            throw new ArgumentException("A boost is finite. To rule a sequence out, ban it.", nameof(boosts));
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        foreach (var (tokens, boost) in _boosts)
        {
            int last = Scores.Word(tokens[^1], scores);
            if (context.Tokens.EndsWith(tokens.AsSpan(0, tokens.Length - 1)))
                scores[last] += boost;
        }
    }
}

/// <summary>Rules out the word that would complete a banned run of words.</summary>
public sealed class BannedSequencesFilter : ITokenFilter
{
    private readonly int[][] _banned;

    public BannedSequencesFilter(IEnumerable<IReadOnlyList<int>> sequences)
    {
        ArgumentNullException.ThrowIfNull(sequences);
        _banned = [.. sequences.Select(s => Sequences.Checked(s, nameof(sequences)))];
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        foreach (var tokens in _banned)
        {
            int last = Scores.Word(tokens[^1], scores);
            if (context.Tokens.EndsWith(tokens.AsSpan(0, tokens.Length - 1)))
                scores[last] = Scores.Out;
        }
    }
}

internal static class Sequences
{
    public static int[] Checked(IReadOnlyList<int> tokens, string name)
    {
        var words = Scores.Words(tokens, name);
        return words.Length > 0 ? words : throw new ArgumentException("A sequence of words has at least one.", name);
    }
}

/// <summary>Rules these words out.</summary>
public sealed class SuppressTokensFilter(IEnumerable<int> tokens) : ITokenFilter
{
    private readonly int[] _tokens = Scores.Words(tokens, nameof(tokens));

    public void Apply(Span<float> scores, in TokenContext context)
    {
        foreach (int id in _tokens)
            scores[Scores.Word(id, scores)] = Scores.Out;
    }
}

/// <summary>Rules these words out as the first new one.</summary>
public sealed class SuppressAtStartFilter(IEnumerable<int> tokens) : ITokenFilter
{
    private readonly SuppressTokensFilter _suppress = new(tokens);

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (context.NewTokens == 0)
            _suppress.Apply(scores, context);
    }
}

/// <summary>Rules the end of a text out until there are this many new words.</summary>
public sealed class MinNewTokensFilter : ITokenFilter
{
    private readonly int _least;
    private readonly SuppressTokensFilter _end;

    public MinNewTokensFilter(int least, IEnumerable<int> endTokens)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(least);
        _least = least;
        _end = new(endTokens);
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (context.NewTokens < _least)
            _end.Apply(scores, context);
    }
}

/// <summary>Makes this the first new word.</summary>
public sealed class ForcedFirstTokenFilter : ITokenFilter
{
    private readonly int _token;

    public ForcedFirstTokenFilter(int token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(token);
        _token = token;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (context.NewTokens == 0)
            Only(scores, _token);
    }

    internal static void Only(Span<float> scores, int token)
    {
        Scores.Word(token, scores);
        scores.Fill(Scores.Out);
        scores[token] = 0;
    }
}

/// <summary>
/// Makes this the last word that there is room for, as <see cref="TokenContext.MostNewTokens"/> says, so that an
/// answer cut off by its length still ends as it should. A time limit cannot do this.
/// </summary>
public sealed class ForcedLastTokenFilter : ITokenFilter
{
    private readonly int _token;

    public ForcedLastTokenFilter(int token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(token);
        _token = token;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (context.NewTokens + 1 == context.MostNewTokens)
            ForcedFirstTokenFilter.Only(scores, _token);
    }
}

/// <summary>Makes the end of a text likelier the longer an answer gets. See <see cref="GrowingLengthPenalty"/>.</summary>
public sealed class GrowingLengthPenaltyFilter : ITokenFilter
{
    private readonly GrowingLengthPenalty _penalty;
    private readonly int[] _end;

    public GrowingLengthPenaltyFilter(GrowingLengthPenalty penalty, IEnumerable<int> endTokens)
    {
        if (penalty.After < 0 || !(penalty.Factor > 0) || !float.IsFinite(penalty.Factor))
            throw new ArgumentOutOfRangeException(nameof(penalty), penalty, "After must be 0 or more, and the factor above 0.");
        _penalty = penalty;
        _end = Scores.Words(endTokens, nameof(endTokens));
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        int beyond = context.NewTokens - _penalty.After;
        if (beyond <= 0)
            return;
        float grown = MathF.Pow(_penalty.Factor, beyond) - 1;
        foreach (int id in _end)
        {
            float score = scores[Scores.Word(id, scores)];
            if (float.IsFinite(score))
                scores[id] = score + MathF.Abs(score) * grown;
        }
    }
}

/// <summary>
/// Makes every score finite, so that a network that gives none can still write: NaN becomes 0, and the infinities
/// become the very large numbers 1e30 and -1e30.
/// </summary>
public sealed class RemoveNotFiniteFilter : ITokenFilter
{
    public void Apply(Span<float> scores, in TokenContext context)
    {
        for (int i = 0; i < scores.Length; i++)
            scores[i] = float.IsNaN(scores[i]) ? 0 : Math.Clamp(scores[i], -1e30f, 1e30f);
    }
}
