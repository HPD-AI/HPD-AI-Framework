namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public static class RecommendationExtensions
{
    extension(ILearner)
    {
        /// <summary>
        /// Learns from ratings, such as stars, which rating a user would give an item. Adds "Score" in the units of the
        /// rating, and "Known", which is false if the user or the item was not in the training data.
        /// </summary>
        /// <param name="userColumn">Who rated: text or whole numbers.</param>
        /// <param name="itemColumn">What was rated: text or whole numbers.</param>
        /// <param name="ratingColumn">The rating: a number, higher is better.</param>
        /// <param name="options">The defaults suit most tables.</param>
        public static ILearner MatrixFactorization(
            string userColumn, string itemColumn, string ratingColumn, MatrixFactorizationOptions? options = null)
            => new MatrixFactorizationLearner(userColumn, itemColumn, ratingColumn, options);

        /// <summary>
        /// Learns from what people bought, clicked or watched, without ratings, what else suits them. Adds "Score", which
        /// is near 1 for an item that suits the user and near 0 for one that does not, and "Known", which is false if the
        /// user or the item was not in the training data.
        /// </summary>
        /// <param name="userColumn">Who: text or whole numbers.</param>
        /// <param name="itemColumn">What: text or whole numbers.</param>
        /// <param name="amountColumn">
        /// How often, how long or how much, not negative. Without it, each row counts as one. Rows with the same user and
        /// item are added up.
        /// </param>
        /// <param name="options">The defaults suit most tables.</param>
        public static ILearner ImplicitMatrixFactorization(
            string userColumn, string itemColumn, string? amountColumn = null, ImplicitMatrixFactorizationOptions? options = null)
            => new ImplicitMatrixFactorizationLearner(userColumn, itemColumn, amountColumn, options);
    }

    extension(IModel model)
    {
        /// <summary>
        /// What the recommender in this model learned. The model may be a pipeline, and may be loaded from a file.
        /// </summary>
        /// <exception cref="InvalidOperationException">There is no recommender in the model, or there are several.</exception>
        public RecommendationParameters Recommender
        {
            get
            {
                RecommendationParameters[] found = [.. In(model.Parameters)];
                return found.Length == 1
                    ? found[0]
                    : throw new InvalidOperationException(found.Length == 0
                        ? "This model cannot recommend, because it has no recommender. Fit one with ILearner.MatrixFactorization or ILearner.ImplicitMatrixFactorization."
                        : $"This model has {found.Length} recommenders. Take the one that you mean from its {nameof(PipelineParameters)}.");

                static IEnumerable<RecommendationParameters> In(ILearnedParameters parameters) => parameters switch
                {
                    RecommendationParameters recommender => [recommender],
                    PipelineParameters pipeline => pipeline.Learners.SelectMany(In),
                    _ => []
                };
            }
        }

        /// <inheritdoc cref="RecommendationParameters.Recommend"/>
        public IReadOnlyList<RecommendedItem> Recommend(object user, int count = 10, bool includeSeen = false)
            => model.Recommender.Recommend(user, count, includeSeen);

        /// <inheritdoc cref="RecommendationParameters.Similar"/>
        public IReadOnlyList<RecommendedItem> Similar(object item, int count = 10)
            => model.Recommender.Similar(item, count);
    }
}
