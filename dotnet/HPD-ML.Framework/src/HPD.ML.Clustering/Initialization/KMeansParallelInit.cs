namespace HPD.ML.Clustering;

using System.Runtime.InteropServices;
using HPD.ML.Core;

/// <summary>
/// K-Means|| (parallel) initialization (Bahmani et al., VLDB 2012).
/// O(log N) passes, samples O(K) points per pass, then reduces via K-Means++.
/// </summary>
internal static class KMeansParallelInit
{
    internal static float[] Initialize(FeatureMatrix data, int k, Random rng, CancellationToken ct)
        => Initialize(TrainingRows<byte>.Held(data, []), k, rng, ct);

    internal static float[] Initialize(TrainingRows<byte> data, int k, Random rng, CancellationToken ct)
    {
        int n = data.Count, dim = data.Width;
        int oversampleFactor = 2 * k;
        int rounds = Math.Max(5, (int)Math.Ceiling(Math.Log(n)));

        // Start with one random centroid
        var chosen = new List<float>(data.Gather([rng.Next(n)])); // the candidates, one after another
        int candidates = 1, measured = 0;

        var minDistSq = new float[n];
        Array.Fill(minDistSq, float.MaxValue);

        for (int round = 0; round < rounds; round++)
        {
            // Update min distances to the candidates that are new
            var fresh = CollectionsMarshal.AsSpan(chosen)[(measured * dim)..].ToArray();
            int added = candidates - measured;
            measured = candidates;
            foreach (var block in data.InOrder())
                for (int r = 0; r < block.Count; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    int i = block.First + r;
                    var point = block[r];
                    for (int c = 0; c < added; c++)
                    {
                        float dist = DistanceHelper.DistanceSquared(point, fresh.AsSpan(c * dim, dim), dim);
                        if (dist < minDistSq[i])
                            minDistSq[i] = dist;
                    }
                }

            double totalDist = 0;
            for (int i = 0; i < n; i++)
                totalDist += minDistSq[i];

            if (totalDist < 1e-10) break;

            // Sample O(K) new candidates with probability proportional to D²
            var sampled = new List<int>();
            for (int i = 0; i < n; i++)
            {
                double prob = oversampleFactor * minDistSq[i] / totalDist;
                if (rng.NextDouble() < prob)
                    sampled.Add(i);
            }

            // If no new candidates were added, stop early
            if (sampled.Count == 0) break;
            chosen.AddRange(data.Gather(CollectionsMarshal.AsSpan(sampled)));
            candidates += sampled.Count;
        }

        // Reduce candidates to K centroids via K-Means++
        while (candidates < k)
        {
            chosen.AddRange(data.Gather([rng.Next(n)]));
            candidates++;
        }

        return KMeansPlusPlusInit.Initialize(new FeatureMatrix([.. chosen], candidates, dim), k, rng, ct);
    }
}
