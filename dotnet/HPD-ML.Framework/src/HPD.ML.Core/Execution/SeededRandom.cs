namespace HPD.ML.Core;

/// <summary>
/// Deterministic RNG helper. Given a seed, produces reproducible sequences.
/// </summary>
public static class SeededRandom
{
    /// <summary>
    /// Create a Random instance from an optional seed.
    /// If seed is null, returns Random.Shared (non-deterministic).
    /// </summary>
    public static Random Create(int? seed) => seed.HasValue ? new Random(seed.Value) : Random.Shared;

    /// <summary>
    /// Derive a child seed from a parent seed and an index.
    /// Ensures different components get different but reproducible sequences.
    /// </summary>
    public static int? Derive(int? parentSeed, int index)
        => parentSeed.HasValue ? unchecked(parentSeed.Value * 31 + index) : null;

    /// <summary>A number that follows from the parts alone, the same on every machine and .NET version.</summary>
    public static ulong Key(params ReadOnlySpan<ulong> parts)
    {
        ulong key = 0;
        foreach (ulong part in parts)
        {
            ulong state = key ^ part;
            key = Next(ref state);
        }
        return key;
    }

    /// <summary>Puts values in the random order that belongs to a key.</summary>
    public static void Shuffle<T>(Span<T> values, ulong key)
    {
        for (int i = values.Length - 1; i > 0; i--)
        {
            int j = (int)Math.BigMul(Next(ref key), (ulong)(i + 1), out _);
            (values[i], values[j]) = (values[j], values[i]);
        }
    }

    // SplitMix64.
    private static ulong Next(ref ulong state)
    {
        ulong x = state += 0x9E3779B97F4A7C15;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EB;
        return x ^ (x >> 31);
    }
}
