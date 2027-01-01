namespace HPD.ML.Clustering;

using HPD.ML.Core;

/// <summary>
/// K-Means|| (parallel) initialization (Bahmani et al., VLDB 2012).
/// O(log N) passes, samples O(K) points per pass, then reduces via K-Means++.
/// </summary>
internal static class KMeansParallelInit
{
    internal static float[] Initialize(FeatureMatrix data, int k, Random rng, CancellationToken ct)
    {
        int n = data.Rows, dim = data.Width;
        int oversampleFactor = 2 * k;
        int rounds = Math.Max(5, (int)Math.Ceiling(Math.Log(n)));

        // Start with one random centroid
        var candidates = new List<int>(); // rows of the data
        int firstIdx = rng.Next(n);
        candidates.Add(firstIdx);

        var minDistSq = new float[n];
        Array.Fill(minDistSq, float.MaxValue);

        for (int round = 0; round < rounds; round++)
        {
            // Update min distances to ALL candidates (not just new ones)
            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                var point = data[i];
                foreach (int candidate in candidates)
                {
                    float dist = DistanceHelper.DistanceSquared(point, data[candidate], dim);
                    if (dist < minDistSq[i])
                        minDistSq[i] = dist;
                }
            }

            double totalDist = 0;
            for (int i = 0; i < n; i++)
                totalDist += minDistSq[i];

            if (totalDist < 1e-10) break;

            // Sample O(K) new candidates with probability proportional to D²
            int prevCount = candidates.Count;
            for (int i = 0; i < n; i++)
            {
                double prob = oversampleFactor * minDistSq[i] / totalDist;
                if (rng.NextDouble() < prob)
                    candidates.Add(i);
            }

            // If no new candidates were added, stop early
            if (candidates.Count == prevCount) break;
        }

        // Reduce candidates to K centroids via K-Means++
        if (candidates.Count <= k)
        {
            while (candidates.Count < k)
                candidates.Add(rng.Next(n));
        }

        var chosen = new float[checked(candidates.Count * dim)];
        for (int c = 0; c < candidates.Count; c++)
            data[candidates[c]].CopyTo(chosen.AsSpan(c * dim));
        return KMeansPlusPlusInit.Initialize(new FeatureMatrix(chosen, candidates.Count, dim), k, rng, ct);
    }
}
