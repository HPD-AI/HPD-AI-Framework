namespace HPD.ML.Clustering;

using HPD.ML.Core;

/// <summary>
/// Random initialization: pick K data points uniformly at random using Fisher-Yates partial shuffle.
/// </summary>
internal static class RandomInit
{
    internal static float[] Initialize(FeatureMatrix data, int k, Random rng)
        => Initialize(TrainingRows<byte>.Held(data, []), k, rng);

    internal static float[] Initialize(TrainingRows<byte> data, int k, Random rng)
    {
        int n = data.Count;

        // Fisher-Yates partial shuffle to select K distinct indices
        var indices = new int[n];
        for (int i = 0; i < n; i++) indices[i] = i;

        int count = Math.Min(k, n);
        for (int i = 0; i < count; i++)
        {
            int j = rng.Next(i, n);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }

        var centroids = new float[k * data.Width];
        data.Gather(indices.AsSpan(0, count)).CopyTo(centroids, 0);
        return centroids;
    }
}
