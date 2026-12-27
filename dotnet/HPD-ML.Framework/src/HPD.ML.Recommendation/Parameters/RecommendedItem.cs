namespace HPD.ML.Recommendation;

/// <summary>One item of a list that <see cref="RecommendationParameters"/> gives.</summary>
/// <param name="Item">The item as in the training data: a string, or a whole number of the type of the column.</param>
/// <param name="Score">What the list is ordered by, the highest first.</param>
public readonly record struct RecommendedItem(object Item, float Score);
