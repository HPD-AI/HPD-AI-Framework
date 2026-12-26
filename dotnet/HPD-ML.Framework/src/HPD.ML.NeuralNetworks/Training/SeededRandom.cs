namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Random numbers that are computed, not drawn: each is a function of the seed, the step, which draw of the step it
/// is, and its position in that draw. Nothing is remembered, so nothing has to be saved to go on later, and the
/// numbers can be computed in any order.
/// </summary>
/// <remarks>Uses nothing else of this library. Changing it changes what every seed gives.</remarks>
internal static class SeededRandom
{
    private const ulong Golden = 0x9E3779B97F4A7C15;

    /// <summary>What the numbers of one draw have in common. Give it to the other methods.</summary>
    public static ulong Draw(int seed, ulong step, ulong draw)
        => Mix(Mix(Mix((uint)seed + Golden) + step) + draw * Golden);

    /// <summary>64 random bits.</summary>
    public static ulong Bits(ulong draw, ulong position) => Mix(draw + (position + 1) * Golden);

    /// <summary>From 0 to below 1.</summary>
    public static float Uniform(ulong draw, ulong position) => (Bits(draw, position) >> 40) * (1f / (1 << 24));

    /// <summary>From a normal distribution with average 0 and spread 1.</summary>
    public static float Normal(ulong draw, ulong position)
    {
        ulong bits = Bits(draw, position);
        float radius = (bits >> 40) * (1f / (1 << 24)), turn = ((bits >> 16) & 0xFFFFFF) * (1f / (1 << 24));
        return MathF.Sqrt(-2 * MathF.Log(1 - radius)) * MathF.Cos(MathF.Tau * turn);
    }

    /// <summary>Puts the numbers in a random order.</summary>
    public static void Shuffle(Span<int> numbers, ulong draw)
    {
        for (int i = numbers.Length - 1; i > 0; i--)
        {
            int other = (int)Math.BigMul(Bits(draw, (ulong)i), (ulong)(i + 1), out _);
            (numbers[i], numbers[other]) = (numbers[other], numbers[i]);
        }
    }

    // The last step of SplitMix64.
    private static ulong Mix(ulong x)
    {
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EB;
        return x ^ (x >> 31);
    }
}
