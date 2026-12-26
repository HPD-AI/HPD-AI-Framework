namespace HPD.ML.Recommendation;

/// <summary>
/// What was learned from what people bought or clicked. A score is near 1 for an item that suits the user and near 0 for
/// one that does not. It is not a probability, and can be a little outside.
/// </summary>
/// <remarks>
/// For an unknown user, the score of an item is the share of all users who have it, from 0 to 1. An unknown item has the
/// score 0, because nobody has it.
/// </remarks>
public sealed class ImplicitMatrixFactorizationParameters : RecommendationParameters
{
    private readonly float[] _shares;

    /// <param name="users">The users.</param>
    /// <param name="items">The items.</param>
    /// <param name="factorCount">The factors that each user and each item has.</param>
    /// <param name="userFactors">The factors of all users, one user after another.</param>
    /// <param name="itemFactors">The factors of all items, one item after another.</param>
    /// <param name="seenStarts">For each user, where their items start in <paramref name="seenItems"/>, and then the count of all.</param>
    /// <param name="seenItems">The items that each user has, as places in <paramref name="items"/> that go up.</param>
    public ImplicitMatrixFactorizationParameters(
        IdList users, IdList items, int factorCount, float[] userFactors, float[] itemFactors, int[] seenStarts, int[] seenItems)
        : base(users, items, factorCount, userFactors, itemFactors, seenStarts, seenItems)
    {
        var counts = new int[items.Count];
        foreach (int item in seenItems)
            counts[item]++;
        _shares = Array.ConvertAll(counts, count => count / (float)users.Count);
    }

    /// <summary>The share of all users who have each item, in the order of <see cref="RecommendationParameters.Items"/>.</summary>
    public ReadOnlySpan<float> Shares => _shares;

    internal override float Score(int user, int item)
        => item < 0 ? 0 : user < 0 ? _shares[item] : Fit(user, item);
}
