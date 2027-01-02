namespace HPD.ML.Transforms.Tests.Categorical;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class TargetEncodeTests
{
    private static Table Rows(double[] labels) => Table.From(
        ("city", Enumerable.Range(0, labels.Length).Select(i => i % 7 == 0 ? null : $"c{i % 5}").ToArray()),
        ("label", labels));

    private static double[] Labels(int seed = 1)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, 60).Select(_ => (double)random.Next(2))];
    }

    private static float[] Encoded(IDataHandle data) => data.ToTable().ReadSingles("city");

    [Fact]
    public void A_value_gets_its_mean_label_drawn_toward_that_of_all()
    {
        var data = Table.From(("city", new[] { "a", "a", "b", null }), ("label", new double[] { 1, 0, 1, 1 }));

        var model = new TargetEncodeLearner("city", "label", smoothing: 2).Fit(new LearnerInput(data));
        var applied = Encoded(model.Transform.Apply(Table.From(("city", new[] { "a", "b", "new", null }))));

        Assert.Equal([(1 + 1.5f) / 4, (1 + 1.5f) / 3, 0.75f, (1 + 1.5f) / 3], applied);
        Assert.Equal(DataType.Float32, model.Transform.GetOutputSchema(data.Schema)["city"].Type);
    }

    [Fact]
    public void A_training_rows_number_does_not_depend_on_its_own_label()
    {
        var learner = new TargetEncodeLearner("city", "label", folds: 5, seed: 3);
        var labels = Labels();
        var before = Encoded(learner.FitTransform(new LearnerInput(Rows(labels))).TrainOutput);

        for (int row = 0; row < labels.Length; row++)
        {
            var other = (double[])labels.Clone();
            other[row] = 100;
            var after = Encoded(learner.FitTransform(new LearnerInput(Rows(other))).TrainOutput);
            Assert.Equal(before[row], after[row]);
        }
    }

    [Fact]
    public void Folds_in_time_leave_the_first_rows_without_a_number()
    {
        var data = Table.From(("city", Enumerable.Repeat("a", 40).ToArray()),
            ("label", Enumerable.Range(0, 40).Select(i => (double)i).ToArray()),
            ("day", Enumerable.Range(0, 40).ToArray()));

        var output = new TargetEncodeLearner("city", "label", folds: 3, by: SplitBy.Time("day"), smoothing: 0)
            .FitTransform(new LearnerInput(data)).TrainOutput.ToTable();

        var column = output.Batches[0]["city"];
        Assert.True(column.IsMissing(0));
        // The second quarter sees the first, whose labels are 0 to 9.
        Assert.Equal(4.5f, column.GetValue(10));
        Assert.Equal(9.5f, column.GetValue(20));
    }
}
