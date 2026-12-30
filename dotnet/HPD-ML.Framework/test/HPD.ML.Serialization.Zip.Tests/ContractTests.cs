namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using HPD.ML.MulticlassClassification;
using HPD.ML.Regression;
using HPD.ML.Transforms;

/// <summary>What a model says it takes and gives, and that the file keeps it.</summary>
public class ContractTests
{
    private static IDataHandle Houses() => InMemoryDataHandle.FromColumns(
        ("Id", new[] { "a", "b", "c", "d" }),
        ("Size", new float[] { 50, 80, 120, 200 }),
        ("Rooms", new float[] { 2, 3, 4, 6 }),
        ("Price", new float[] { 100, 160, 240, 400 }),
        ("Sold", new[] { false, true, false, true }));

    private static string[] Names(ISchema schema) => [.. schema.Columns.Select(c => c.Name)];

    private static ModelOperation Predicting(IModel model) => Assert.Single(model.Contract!.Operations);

    [Fact]
    public void APipeline_TakesWhatItReads_AndGivesWhatItAnswers()
    {
        var model = (ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.OrdinaryLeastSquares("Price")).Fit(Houses());

        var predict = Predicting(model);

        Assert.Equal(ModelContract.Predict, predict.Name);
        Assert.Equal(["Size", "Rooms"], Names(predict.Inputs)); // not the label, nor a column that nothing reads
        Assert.Equal(["Score"], Names(predict.Outputs)); // not Features, which only the model uses
    }

    [Fact]
    public void AColumnThatIsChangedInPlace_IsTakenOnce()
    {
        var model = (ILearner.MinMaxNormalize("Size")
            | ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.OrdinaryLeastSquares("Price")).Fit(Houses());

        Assert.Equal(["Size", "Rooms"], Names(Predicting(model).Inputs));
        Assert.Equal(["Score"], Names(Predicting(model).Outputs));
    }

    [Fact]
    public void AScoreThatIsCalibrated_IsStillAnAnswer()
    {
        var model = (ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.LogisticRegression("Sold")).Fit(Houses());

        Assert.Equal(["Size", "Rooms"], Names(Predicting(model).Inputs));
        Assert.Contains("Score", Names(Predicting(model).Outputs));
        Assert.Contains("PredictedLabel", Names(Predicting(model).Outputs));
    }

    [Fact]
    public void ALabelThatAStepTurnsIntoNumbers_IsNotAnInput()
    {
        var keys = new Dictionary<string, int> { ["small"] = 0, ["large"] = 1 };
        var data = InMemoryDataHandle.FromColumns(
            ("Size", new float[] { 1, 2, 8, 9 }),
            ("Kind", new[] { "small", "small", "large", "large" }));

        var model = (ITransform.Concatenate("Features", "Size")
            | ITransform.ValueToKey("Kind", keys)
            | ILearner.NaiveBayes("Kind")).Fit(data);

        Assert.Equal(["Size"], Names(Predicting(model).Inputs));
        Assert.DoesNotContain("Kind", Names(Predicting(model).Outputs));
        var row = model.PredictOne(("Size", 9f));
        Assert.NotNull(row.Schema.FindByName("PredictedLabel"));
    }

    [Fact]
    public void ALabelThatAStepCannotDoWithout_IsAnInput()
    {
        var model = (new ColumnCopyTransform("Price", "Kept")
            | ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.OrdinaryLeastSquares("Price")).Fit(Houses());

        // Predicting without it fails, so the contract does not leave it out.
        Assert.Contains("Price", Names(Predicting(model).Inputs));
        Assert.Throws<InvalidOperationException>(() => model.PredictOne(("Size", 80f), ("Rooms", 3f)));
    }

    [Fact]
    public void TheInputsAreEnough_ToGetTheOutputs()
    {
        var model = (ILearner.MinMaxNormalize("Size")
            | ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.LogisticRegression("Sold")).Fit(Houses());

        var row = model.PredictOne([.. Predicting(model).Inputs.Columns.Select(c => (c.Name, (object)100f))]);

        Assert.All(Predicting(model).Outputs.Columns, c => Assert.NotNull(row.Schema.FindByName(c.Name)));
    }

    [Fact]
    public void ASavedModel_KeepsIt()
    {
        var model = (ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.OrdinaryLeastSquares("Price")).Fit(Houses());

        var loaded = RoundTrip.SaveAndLoad(model);

        var (before, after) = (Predicting(model), Predicting(loaded));
        Assert.Equal(before.Name, after.Name);
        Assert.Equal(Describe(before.Inputs), Describe(after.Inputs));
        Assert.Equal(Describe(before.Outputs), Describe(after.Outputs));

        static string[] Describe(ISchema schema)
            => [.. schema.Columns.Select(c => $"{c.Name} {c.Type.ClrType.Name} {c.Type.IsVector}")];
    }

    [Fact]
    public void WithoutAContract_AModelIsNotSaved_AndTheErrorSaysWhy()
    {
        var model = (ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.OrdinaryLeastSquares("Price")).Fit(Houses());

        var error = Assert.Throws<InvalidOperationException>(
            () => RoundTrip.SaveAndLoad(new Model(model.Transform, model.Parameters, Contract: null)));
        Assert.Contains("IRequiresColumns", error.Message);
    }

    [Fact]
    public void AStepThatDoesNotSayWhatItReads_GivesNoContract_AndTheModelIsNotSaved()
    {
        var model = (new LambdaTransform(row => row, schema => schema)
            | ITransform.Concatenate("Features", "Size", "Rooms")
            | ILearner.OrdinaryLeastSquares("Price")).Fit(Houses());

        Assert.Null(model.Contract);
        Assert.Throws<InvalidOperationException>(() => model.Save(Path.GetTempFileName()));
    }
}
