namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.LightGBM;
using HPD.ML.MulticlassClassification;
using HPD.ML.Recommendation;
using HPD.ML.Regression;

/// <summary>
/// A label named like a column that the learner adds is refused: its prediction would hide the label, and
/// metrics would compare the prediction with itself. It is here because this project knows every library.
/// </summary>
public class LabelNameTests
{
    private static readonly Dictionary<string, Func<string, ILearner>> Learners = new()
    {
        ["LogisticRegression"] = label => new LogisticRegressionLearner(label, "Inputs"),
        ["Sdca"] = label => new SdcaLearner(label, "Inputs"),
        ["AveragedPerceptron"] = label => new AveragedPerceptronLearner(label, "Inputs"),
        ["LinearSvm"] = label => new LinearSvmLearner(label, "Inputs"),
        ["OrdinaryLeastSquares"] = label => new OrdinaryLeastSquaresLearner(label, "Inputs"),
        ["SdcaRegression"] = label => new SdcaRegressionLearner(label, "Inputs"),
        ["OnlineGradientDescent"] = label => new OnlineGradientDescentLearner(label, "Inputs"),
        ["PoissonRegression"] = label => new PoissonRegressionLearner(label, "Inputs"),
        ["MulticlassLogisticRegression"] = label => new MulticlassLogisticRegressionLearner(label, "Inputs"),
        ["NaiveBayes"] = label => new NaiveBayesLearner(label, "Inputs"),
        ["MatrixFactorization"] = label => new MatrixFactorizationLearner("Who", "What", label),
        ["ImplicitMatrixFactorization"] = label => new ImplicitMatrixFactorizationLearner("Who", "What", label),
        ["LightGbm, regression"] = label => new LightGbmLearner(label, "Inputs"),
        ["LightGbm, yes or no"] = label => new LightGbmLearner(label, "Inputs", new() { Objective = LightGbmObjective.Binary }),
        ["LightGbm, classes"] = label => new LightGbmLearner(label, "Inputs", new() { Objective = LightGbmObjective.Multiclass, NumberOfClasses = 3 }),
    };

    public static TheoryData<string> Names => [.. Learners.Keys];

    [Fact]
    public void EveryLearnerOfThesePackagesIsChecked()
        => Assert.Equal(
            CodecCoverageTests.Implementations<ILearner>()
                .Where(t => t.Namespace is "HPD.ML.BinaryClassification" or "HPD.ML.Regression" or "HPD.ML.LightGBM" or "HPD.ML.MulticlassClassification" or "HPD.ML.Recommendation")
                .Select(t => t.Name).Order(),
            Learners.Values.Select(create => create("Y").GetType().Name).Distinct().Order());

    [Theory]
    [MemberData(nameof(Names))]
    public async Task ALabelNamedLikeAnOutputColumn_IsRefusedBeforeTheDataIsRead(string name)
    {
        var create = Learners[name];
        var added = create("Y").GetOutputSchema(Unreadable("Y").Schema).Columns.Select(c => c.Name).Except(["Inputs", "Y"]).ToList();
        Assert.Contains("Score", added);

        foreach (string label in added)
        {
            var input = new LearnerInput(Unreadable(label));
            string message = Assert.Throws<InvalidOperationException>(() => create(label).Fit(input)).Message;
            Assert.StartsWith($"The label column '{label}' has the name of a column that", message);
            Assert.Contains($"new ColumnRenameTransform(\"{label}\", ", message);
            Assert.Equal(message, (await Assert.ThrowsAsync<InvalidOperationException>(() => create(label).FitAsync(input))).Message);
        }
    }

    [Fact]
    public void TheAdviceWorks()
    {
        var data = new ColumnRenameTransform("Target", "Score").Apply(Data.Table(100, seed: 1));
        var model = (new ColumnRenameTransform("Score", "Truth") | new OrdinaryLeastSquaresLearner("Truth", "Inputs")).Fit(data);
        Assert.Equal(["Truth", "Score"], model.Apply(data).Schema.Columns.Select(c => c.Name).Where(n => n is "Truth" or "Score"));
    }

    private static IDataHandle Unreadable(string label) => new CursorDataHandle(
        InMemoryDataHandle.FromColumns(("Inputs", new[] { new float[] { 1, 2 } }), (label, new float[] { 1 })).Schema,
        _ => throw new NotSupportedException("The data was read."));
}
