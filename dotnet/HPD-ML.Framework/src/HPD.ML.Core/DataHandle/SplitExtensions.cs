namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Splits rows, at random or as a <see cref="SplitBy"/> says. The parts are views of the same data, not copies, and
/// keep its row order. Data that is not a table is read into memory first.
/// </summary>
public static class SplitExtensions
{
    extension(IDataHandle data)
    {
        /// <summary>Splits into training and test data.</summary>
        /// <param name="testFraction">The part of the rows that goes to Test, rounded down. 0 or 1 leaves one side empty.</param>
        /// <param name="by">What must be kept apart or shared alike. Default: rows are taken at random.</param>
        /// <param name="seed">The same seed gives the same split of the same rows. Default: another split every time.</param>
        /// <exception cref="ArgumentOutOfRangeException">The fraction is not from 0 to 1.</exception>
        /// <exception cref="InvalidOperationException">
        /// There are too few rows, groups or times to give both sides one, or the column of <paramref name="by"/> is
        /// missing, has a row without a value, or holds values of the wrong type.
        /// </exception>
        public (TableView Train, TableView Test) Split(double testFraction = 0.2, SplitBy? by = null, int? seed = null)
        {
            if (!(testFraction is >= 0 and <= 1))
                throw new ArgumentOutOfRangeException(nameof(testFraction), testFraction,
                    "The test fraction must be from 0 to 1, such as 0.2 for a fifth of the rows.");

            var rows = data.ToTable();
            var (train, test) = Splitter.Split(rows, Count(rows), testFraction, by, Random(seed));
            return (View(rows, train), View(rows, test));
        }

        /// <summary>
        /// Splits for cross-validation. Every row is in the Test data of exactly one fold, except with
        /// <see cref="SplitBy.Time"/>, which says what it does.
        /// </summary>
        /// <param name="count">How many folds, at least 2 and at most one per row, or per group.</param>
        /// <param name="by">What must be kept apart or shared alike. Default: rows are taken at random.</param>
        /// <param name="seed">The same seed gives the same folds of the same rows. Default: other folds every time.</param>
        /// <exception cref="ArgumentOutOfRangeException">There are fewer than 2 folds, or more than rows or groups.</exception>
        /// <exception cref="InvalidOperationException">As for <c>Split</c>.</exception>
        public IReadOnlyList<(TableView Train, TableView Test)> Folds(int count = 5, SplitBy? by = null, int? seed = null)
        {
            var rows = data.ToTable();
            return Views(rows, Splitter.Folds(rows, Count(rows), count, by, Random(seed)));
        }

        /// <summary>
        /// The folds to measure a learner with. If it has groups (<see cref="IHasGroups"/>), no group is in both the
        /// training and the test data of a fold: without <paramref name="by"/> the folds are split by them.
        /// Cross-validation and tuning use this.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="by"/> would put a group of the learner on both sides, or the data has no column of its groups.
        /// </exception>
        /// <inheritdoc cref="extension(IDataHandle).Folds(int, SplitBy?, int?)" path="/param"/>
        public IReadOnlyList<(TableView Train, TableView Test)> FoldsFor(
            ILearner learner, int count = 5, SplitBy? by = null, int? seed = null)
        {
            return data.FoldsFor((learner as IHasGroups)?.GroupColumns ?? [], count, by, seed);
        }

        /// <summary>The split that keeps the groups in these columns together.</summary>
        internal (TableView Train, TableView Test) SplitFor(
            IReadOnlyList<string> columns, double testFraction, SplitBy? by, int? seed)
        {
            if (columns.Count == 0)
                return data.Split(testFraction, by, seed);

            if (by is null && columns.Count > 1)
                throw new InvalidOperationException(
                    $"The learners group their rows by different columns: {string.Join(", ", columns)}. " +
                    "Pass SplitBy.Group with a column that keeps every one of these groups together.");
            by ??= SplitBy.Group(columns[0]);

            var rows = data.ToTable();
            int length = Count(rows);
            var groups = columns.Select(column => Splitter.LearnerGroups(rows, length, column, by)).ToList();
            var split = Splitter.Split(rows, length, testFraction, by, Random(seed));
            foreach (var group in groups)
                group.CheckApart([split], by);
            return (View(rows, split.Train), View(rows, split.Test));
        }

        /// <summary>The folds that keep the groups in these columns together.</summary>
        internal IReadOnlyList<(TableView Train, TableView Test)> FoldsFor(
            IReadOnlyList<string> columns, int count, SplitBy? by, int? seed)
        {
            if (columns.Count == 0)
                return data.Folds(count, by, seed);

            if (by is null && columns.Count > 1)
                throw new InvalidOperationException(
                    $"The learners group their rows by different columns: {string.Join(", ", columns)}. " +
                    "Pass SplitBy.Group with a column that keeps every one of these groups together.");
            by ??= SplitBy.Group(columns[0]);

            var rows = data.ToTable();
            int length = Count(rows);
            var groups = columns.Select(column => Splitter.LearnerGroups(rows, length, column, by)).ToList();
            var folds = Splitter.Folds(rows, length, count, by, Random(seed));
            foreach (var group in groups)
                group.CheckApart(folds, by);
            return Views(rows, folds);
        }
    }

    private static Random Random(int? seed) => seed.HasValue ? new Random(seed.Value) : System.Random.Shared;

    private static int Count(Table rows) => checked((int)rows.RowCount!.Value);

    private static (TableView, TableView)[] Views(Table rows, (int[] Train, int[] Test)[] folds)
        => Array.ConvertAll(folds, fold => (View(rows, fold.Train), View(rows, fold.Test)));

    private static TableView View(Table rows, int[] indices)
    {
        Array.Sort(indices);
        return new(rows, indices.Select(i => (long)i));
    }
}
