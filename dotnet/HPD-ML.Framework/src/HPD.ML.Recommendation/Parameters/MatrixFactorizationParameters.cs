namespace HPD.ML.Recommendation;

/// <summary>
/// What was learned from ratings. A score is the average rating, plus how much higher this user rates and this item is
/// rated than usual, plus how well the factors of the two go together.
/// </summary>
/// <remarks>
/// Whatever is unknown is left out. So an unknown user gives an item the average plus the bias of the item, and an unknown
/// user and an unknown item together give the average.
/// </remarks>
public sealed class MatrixFactorizationParameters : RecommendationParameters
{
    private readonly float[] _userBiases, _itemBiases;

    /// <param name="users">The users.</param>
    /// <param name="items">The items.</param>
    /// <param name="average">The average rating.</param>
    /// <param name="userBiases">A number for each user.</param>
    /// <param name="itemBiases">A number for each item.</param>
    /// <param name="factorCount">The factors that each user and each item has.</param>
    /// <param name="userFactors">The factors of all users, one user after another.</param>
    /// <param name="itemFactors">The factors of all items, one item after another.</param>
    /// <param name="seenStarts">For each user, where their items start in <paramref name="seenItems"/>, and then the count of all.</param>
    /// <param name="seenItems">The items that each user rated, as places in <paramref name="items"/> that go up.</param>
    public MatrixFactorizationParameters(
        IdList users, IdList items, double average, float[] userBiases, float[] itemBiases,
        int factorCount, float[] userFactors, float[] itemFactors, int[] seenStarts, int[] seenItems)
        : base(users, items, factorCount, userFactors, itemFactors, seenStarts, seenItems)
    {
        if (!double.IsFinite(average))
            throw new ArgumentOutOfRangeException(nameof(average), average, "The average must be a finite number.");
        Check(userBiases, users.Count, nameof(userBiases));
        Check(itemBiases, items.Count, nameof(itemBiases));
        (Average, _userBiases, _itemBiases) = (average, userBiases, itemBiases);
    }

    /// <summary>The average of all ratings.</summary>
    public double Average { get; }

    /// <summary>How much higher than usual each user rates, in the order of <see cref="RecommendationParameters.Users"/>.</summary>
    public ReadOnlySpan<float> UserBiases => _userBiases;

    /// <summary>How much higher than usual each item is rated, in the order of <see cref="RecommendationParameters.Items"/>.</summary>
    public ReadOnlySpan<float> ItemBiases => _itemBiases;

    internal override float Score(int user, int item)
        => (float)(Average
            + (user < 0 ? 0 : _userBiases[user])
            + (item < 0 ? 0 : _itemBiases[item])
            + (user < 0 || item < 0 ? 0 : Fit(user, item)));
}
