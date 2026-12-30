namespace HPD.ML.NeuralNetworks;

using System.Buffers;

/// <summary>What several filters do with scores.</summary>
internal static class Scores
{
    public const float Out = float.NegativeInfinity;

    /// <summary>A copy of the scores, sorted from low to high, in an array that goes back to the pool.</summary>
    public static float[] Sorted(ReadOnlySpan<float> scores)
    {
        var sorted = ArrayPool<float>.Shared.Rent(scores.Length);
        scores.CopyTo(sorted);
        sorted.AsSpan(0, scores.Length).Sort();
        return sorted;
    }

    /// <summary>The count-th highest score, or the lowest if there are fewer.</summary>
    public static float Highest(ReadOnlySpan<float> scores, int count)
    {
        if (count == 1)
            return Max(scores);
        var sorted = Sorted(scores);
        float found = sorted[Math.Max(0, scores.Length - count)];
        ArrayPool<float>.Shared.Return(sorted);
        return found;
    }

    public static float Max(ReadOnlySpan<float> scores)
    {
        float max = Out;
        foreach (float score in scores)
            if (score > max)
                max = score;
        return max;
    }

    /// <summary>Rules out every score below this one.</summary>
    public static void CutBelow(Span<float> scores, float lowest)
    {
        for (int i = 0; i < scores.Length; i++)
            if (scores[i] < lowest)
                scores[i] = Out;
    }

    /// <summary>
    /// The sum of e to the power of each score less the highest. A probability is e to the power of its score less the
    /// highest, divided by this.
    /// </summary>
    public static double Total(ReadOnlySpan<float> scores, float max)
    {
        double total = 0;
        foreach (float score in scores)
            total += Math.Exp((double)score - max);
        return total;
    }

    /// <summary>The entropy of the probabilities that the scores stand for.</summary>
    public static double Entropy(ReadOnlySpan<float> scores, float max, double total)
    {
        double entropy = 0, log = Math.Log(total);
        foreach (float score in scores)
        {
            double logP = (double)score - max - log, p = Math.Exp(logP);
            if (p > 0)
                entropy -= p * logP;
        }
        return entropy;
    }

    /// <summary>A word that an option names must be one that the network has.</summary>
    public static int Word(int id, ReadOnlySpan<float> scores)
        => (uint)id < (uint)scores.Length
            ? id
            : throw new ArgumentException($"There is no word {id}: the network gives scores for {scores.Length} words, numbered from 0.");

    public static int[] Words(IEnumerable<int> ids, string name)
    {
        ArgumentNullException.ThrowIfNull(ids, name);
        int[] words = [.. ids];
        return words.All(id => id >= 0)
            ? words
            : throw new ArgumentException("A word is a number from 0.", name);
    }
}
