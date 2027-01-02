namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>How a pipeline keeps a later learner from training on predictions that are too good.</summary>
/// <remarks>
/// <para>A model says more about the rows it was trained on than about new ones. So when a learner of a pipeline reads a
/// column that an earlier learner gives which learns from labels (<see cref="ILearner.LearnsFromLabels"/>), such as
/// Score, directly or through transforms, that step is
/// cross-fitted: the training rows are cut into folds, and each row's prediction comes from a model that was not
/// trained on it. The model of the step that is kept, and that predicts later, is trained on all rows. Nothing else
/// changes, and a pipeline in which no learner reads a prediction trains each step once.</para>
/// <para>A transform that does not name the columns it reads (<see cref="IRequiresColumns"/>), and a learner that does
/// not, count as reading every column.</para>
/// <para>Two learners that learn from labels are not cross-fitted by default: one that gives the output of its training rows
/// itself (<see cref="IFitTransform"/>), and one whose columns mean something else in every model
/// (<see cref="IFoldAware.SameMeaningInEveryFold"/>), such as a feature selection.</para>
/// <para>The folds are trained at the same time where the learner says that it can (<see cref="IFoldAware.MostFoldsAtOnce"/>),
/// as many as there are processors and as memory has room for. The results are those of one at a time, and so is the
/// error if several fail: that of the first fold. Linear models, naive Bayes and matrix factorization do, and LightGBM
/// with <c>NumberOfThreads = 1</c>. LightGBM otherwise, neural networks and learners that do not say are trained one fold
/// at a time.</para>
/// <para>There are 5 folds, or fewer if there are fewer rows, groups or times. They keep the groups of the pipeline's
/// learners (<see cref="IHasGroups"/>) together, and otherwise give each fold its share of each class. The same rows
/// give the same folds: the seed is the one given to <c>CrossFit</c>, otherwise that of the execution environment,
/// otherwise 0. Cross-validation and tuning that are told how to split use the same for these folds.</para>
/// <para>Rows in the order of time must be said so: <c>learner.CrossFit(by: SplitBy.Time("Date"))</c>. Each fold then
/// learns from earlier rows only, and the earliest part, which no model can honestly predict, is left out of what the
/// later steps train on.</para>
/// <para>Validation data is not cut into folds: it goes through the model trained on all training rows, and every fold
/// model may use it to decide when to stop. A model given to continue from is treated as before: its earlier steps are
/// applied, not fitted again, so continue on rows that they have not seen.</para>
/// <para>Steps before the cross-fitted one are fitted once, on all training rows. One of them that learns from the labels
/// and is not cross-fitted, such as a feature selection, would then have seen the rows that a fold holds out. So each fold
/// repeats every step from that one through the cross-fitted one, and only the columns that the latter gives are taken
/// from the folds. The steps that are kept are those fitted on all rows. Between such a step and the cross-fitted one,
/// no step may change the number of rows. This costs nothing where no later learner reads a prediction: a selection
/// followed by a final model is fitted once, and cross-validation of the whole pipeline measures it honestly.</para>
/// <para><c>WithoutCrossFit</c> on the selecting step turns the repeating off. A learner of your own is treated so if it
/// answers <see cref="ILearner.LearnsFromLabels"/> with true and <see cref="IFoldAware.SameMeaningInEveryFold"/> with
/// false. If a later learner reads values of that step itself that are predictions, nothing can make them honest.</para>
/// <para>A transform that you fitted yourself and put into the pipeline, and a model given to continue from, are only
/// applied. Nothing records which rows they have seen, so nothing warns if those are among the training rows.</para>
/// </remarks>
public static class CrossFitExtensions
{
    extension(ILearner learner)
    {
        /// <summary>
        /// Sets how this step of a pipeline is cross-fitted when a later learner reads its output. It also turns
        /// cross-fitting on for a learner that is not cross-fitted by default. Do not do that for one whose
        /// outputs mean something else in every model, such as the numbers of clusters.
        /// </summary>
        /// <param name="folds">How many folds, at least 2.</param>
        /// <param name="by">What must be kept apart or shared alike. Default: see <see cref="CrossFitExtensions"/>.</param>
        /// <param name="seed">The same seed gives the same folds of the same rows.</param>
        /// <param name="atOnce">
        /// The most folds to train at the same time, 1 for one after the other. Default: as many as the learner, the
        /// processors and the memory allow. It changes no result.
        /// </param>
        public ILearner CrossFit(int folds = CrossFitting.Folds, SplitBy? by = null, int? seed = null, int? atOnce = null)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(folds, 2);
            if (atOnce is { } most)
                ArgumentOutOfRangeException.ThrowIfLessThan(most, 1, nameof(atOnce));
            return new CrossFitLearner(CrossFitting.Unwrap(learner), true, folds, by, seed, atOnce);
        }

        /// <summary>
        /// Later steps of a pipeline train on what this step's model says about its own training rows. That is too good
        /// for a model that learned from their labels.
        /// </summary>
        public ILearner WithoutCrossFit()
            => new CrossFitLearner(CrossFitting.Unwrap(learner), false, CrossFitting.Folds, null, null, null);
    }
}
