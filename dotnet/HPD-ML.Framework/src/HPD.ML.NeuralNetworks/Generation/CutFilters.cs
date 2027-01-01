namespace HPD.ML.NeuralNetworks;

using System.Buffers;

/// <summary>Divides the scores: below 1 makes likely words likelier still, above 1 evens the words out.</summary>
public sealed class TemperatureFilter : ITokenFilter
{
    private readonly float _temperature;

    public TemperatureFilter(float temperature)
        => _temperature = temperature > 0 && float.IsFinite(temperature)
            ? temperature
            : throw new ArgumentOutOfRangeException(nameof(temperature), temperature, "The temperature must be above 0.");

    public void Apply(Span<float> scores, in TokenContext context)
    {
        // With a temperature so small that the highest score would leave the numbers there are, all are first counted from
        // it: the same chances come out, and the likeliest words stay at 0.
        float highest = Scores.Max(scores);
        float from = float.IsFinite(highest) && !float.IsFinite(highest / _temperature) ? highest : 0;
        for (int i = 0; i < scores.Length; i++)
            scores[i] = (scores[i] - from) / _temperature;
    }
}

/// <summary>Keeps the highest scores, this many, and any that equal the lowest of them.</summary>
public sealed class TopKFilter : ITokenFilter
{
    private readonly int _count;

    public TopKFilter(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        _count = count;
    }

    public void Apply(Span<float> scores, in TokenContext context) => Scores.CutBelow(scores, Scores.Highest(scores, _count));
}

/// <summary>Keeps the likeliest words whose probabilities together reach <c>p</c>, also called nucleus sampling.</summary>
public sealed class TopPFilter : ITokenFilter
{
    private readonly float _p;
    private readonly int _keep;

    public TopPFilter(float p, int minTokensToKeep = 1)
    {
        _p = p > 0 && p <= 1 ? p : throw new ArgumentOutOfRangeException(nameof(p), p, "Top-p is above 0, up to 1.");
        ArgumentOutOfRangeException.ThrowIfLessThan(minTokensToKeep, 1);
        _keep = minTokensToKeep;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (_p >= 1)
            return;
        var sorted = Scores.Sorted(scores);
        int n = scores.Length;
        float max = sorted[n - 1];
        double total = Scores.Total(scores, max), below = 0, most = (1 - (double)_p) * total;
        // From the least likely word: it goes while all up to it make up no more than 1 - p.
        int out_ = 0;
        while (out_ < n - _keep && (below += Math.Exp((double)sorted[out_] - max)) <= most)
            out_++;
        if (out_ > 0)
            Scores.CutBelow(scores, sorted[out_]);
        ArrayPool<float>.Shared.Return(sorted);
    }
}

/// <summary>Keeps the words that are at least <c>p</c> times as likely as the likeliest.</summary>
public sealed class MinPFilter : ITokenFilter
{
    private readonly float _p;
    private readonly int _keep;

    public MinPFilter(float p, int minTokensToKeep = 1)
    {
        _p = p is >= 0 and <= 1 ? p : throw new ArgumentOutOfRangeException(nameof(p), p, "Min-p is from 0 to 1.");
        ArgumentOutOfRangeException.ThrowIfLessThan(minTokensToKeep, 1);
        _keep = minTokensToKeep;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (_p == 0)
            return;
        float lowest = Scores.Max(scores) + MathF.Log(_p);
        if (_keep > 1)
            lowest = MathF.Min(lowest, Scores.Highest(scores, _keep));
        Scores.CutBelow(scores, lowest);
    }
}

/// <summary>
/// Keeps the likeliest words until the entropy they make up passes a part of the whole entropy (top-h). Only the 100
/// likeliest words are looked at, and their probabilities are taken among themselves.
/// </summary>
public sealed class TopHFilter : ITokenFilter
{
    private const int Looked = 100;
    private readonly float _h;

    public TopHFilter(float h)
        => _h = h > 0 && h <= 1 ? h : throw new ArgumentOutOfRangeException(nameof(h), h, "Top-h is above 0, up to 1.");

    public void Apply(Span<float> scores, in TokenContext context)
    {
        var sorted = Scores.Sorted(scores);
        int n = scores.Length, looked = Math.Min(Looked, n);
        var top = sorted.AsSpan(n - looked, looked);
        float max = top[^1];
        double total = Scores.Total(top, max), most = Scores.Entropy(top, max, total) * _h;

        double sum = 0, log = Math.Log(total);
        int kept = 0;
        while (kept < looked)
        {
            double logP = (double)top[looked - 1 - kept] - max - log, p = Math.Exp(logP);
            sum -= p > 0 ? p * logP : 0;
            if (sum > most)
                break;
            kept++;
        }
        Scores.CutBelow(scores, top[looked - Math.Max(kept, 1)]);
        ArrayPool<float>.Shared.Return(sorted);
    }
}

/// <summary>
/// Typical sampling: keeps the words whose surprise is nearest the average surprise (the entropy), until their
/// probabilities together reach <c>p</c>. The likeliest word may be ruled out.
/// </summary>
public sealed class TypicalFilter : ITokenFilter
{
    private readonly float _p;
    private readonly int _keep;

    public TypicalFilter(float p, int minTokensToKeep = 1)
    {
        _p = p > 0 && p < 1 ? p : throw new ArgumentOutOfRangeException(nameof(p), p, "Typical-p is above 0 and below 1.");
        ArgumentOutOfRangeException.ThrowIfLessThan(minTokensToKeep, 1);
        _keep = minTokensToKeep;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        int n = scores.Length;
        float max = Scores.Max(scores);
        double total = Scores.Total(scores, max), entropy = Scores.Entropy(scores, max, total), log = Math.Log(total);

        // How far each word is from the average surprise, and its probability, sorted by the first.
        var far = ArrayPool<double>.Shared.Rent(n);
        var probability = ArrayPool<double>.Shared.Rent(n);
        for (int i = 0; i < n; i++)
        {
            double logP = (double)scores[i] - max - log;
            far[i] = Math.Abs(-logP - entropy);
            probability[i] = Math.Exp(logP);
        }
        far.AsSpan(0, n).Sort(probability.AsSpan(0, n));

        double sum = 0;
        int last = 0;
        while (last < n - 1 && (sum += probability[last]) < _p)
            last++;
        double furthest = far[Math.Max(last, Math.Min(_keep, n) - 1)];
        for (int i = 0; i < n; i++)
            if (Math.Abs(-((double)scores[i] - max - log) - entropy) > furthest)
                scores[i] = Scores.Out;
        ArrayPool<double>.Shared.Return(far);
        ArrayPool<double>.Shared.Return(probability);
    }
}

/// <summary>Rules out the words less likely than <c>epsilon</c>.</summary>
public sealed class EpsilonCutoffFilter : ITokenFilter
{
    private readonly float _epsilon;
    private readonly int _keep;

    public EpsilonCutoffFilter(float epsilon, int minTokensToKeep = 1)
    {
        _epsilon = epsilon > 0 && epsilon < 1
            ? epsilon
            : throw new ArgumentOutOfRangeException(nameof(epsilon), epsilon, "The epsilon cutoff is above 0 and below 1.");
        ArgumentOutOfRangeException.ThrowIfLessThan(minTokensToKeep, 1);
        _keep = minTokensToKeep;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        float max = Scores.Max(scores);
        Cut(scores, max, Scores.Total(scores, max), _epsilon, _keep);
    }

    internal static void Cut(Span<float> scores, float max, double total, double lowest, int keep)
    {
        float kept = Scores.Highest(scores, keep);
        for (int i = 0; i < scores.Length; i++)
            if (scores[i] < kept && Math.Exp((double)scores[i] - max) / total < lowest)
                scores[i] = Scores.Out;
    }
}

/// <summary>
/// Like <see cref="EpsilonCutoffFilter"/>, but lower where the network is unsure: the cutoff is the smaller of epsilon
/// and the square root of epsilon times e to the power of minus the entropy.
/// </summary>
public sealed class EtaCutoffFilter : ITokenFilter
{
    private readonly float _epsilon;
    private readonly int _keep;

    public EtaCutoffFilter(float epsilon, int minTokensToKeep = 1)
    {
        _epsilon = epsilon > 0 && epsilon < 1
            ? epsilon
            : throw new ArgumentOutOfRangeException(nameof(epsilon), epsilon, "The eta cutoff is above 0 and below 1.");
        ArgumentOutOfRangeException.ThrowIfLessThan(minTokensToKeep, 1);
        _keep = minTokensToKeep;
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        float max = Scores.Max(scores);
        double total = Scores.Total(scores, max), entropy = Scores.Entropy(scores, max, total);
        double eta = Math.Min(_epsilon, Math.Sqrt(_epsilon) * Math.Exp(-entropy));
        EpsilonCutoffFilter.Cut(scores, max, total, eta, _keep);
    }
}

/// <summary>
/// XTC ("exclude top choices"): now and then, rules out every word more likely than a threshold except the least likely
/// of them, so that the answer does not always take the obvious word.
/// </summary>
public sealed class XtcFilter : ITokenFilter
{
    private readonly float _probability, _threshold;
    private readonly int[] _ignored;

    /// <param name="probability">How often it is done, from 0 to 1, decided anew for each word.</param>
    /// <param name="threshold">From 0 to 0.5.</param>
    /// <param name="ignored">Words that it never rules out, such as those that end a text.</param>
    public XtcFilter(float probability, float threshold = 0.1f, IEnumerable<int>? ignored = null)
    {
        _probability = probability is >= 0 and <= 1
            ? probability
            : throw new ArgumentOutOfRangeException(nameof(probability), probability, "The XTC probability is from 0 to 1.");
        _threshold = threshold is >= 0 and <= 0.5f
            ? threshold
            : throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "The XTC threshold is from 0 to 0.5.");
        _ignored = Scores.Words(ignored ?? [], nameof(ignored));
    }

    public void Apply(Span<float> scores, in TokenContext context)
    {
        if (context.Random() >= _probability)
            return;

        float max = Scores.Max(scores);
        double total = Scores.Total(scores, max);
        // The score of the least likely word above the threshold.
        float least = float.PositiveInfinity;
        foreach (float score in scores)
            if (score < least && Math.Exp((double)score - max) / total > _threshold)
                least = score;

        var kept = ArrayPool<float>.Shared.Rent(_ignored.Length);
        for (int i = 0; i < _ignored.Length; i++)
            kept[i] = (uint)_ignored[i] < (uint)scores.Length ? scores[_ignored[i]] : 0;
        for (int i = 0; i < scores.Length; i++)
            if (scores[i] > least)
                scores[i] = Scores.Out;
        for (int i = 0; i < _ignored.Length; i++)
            if ((uint)_ignored[i] < (uint)scores.Length)
                scores[_ignored[i]] = kept[i];
        ArrayPool<float>.Shared.Return(kept);
    }
}
