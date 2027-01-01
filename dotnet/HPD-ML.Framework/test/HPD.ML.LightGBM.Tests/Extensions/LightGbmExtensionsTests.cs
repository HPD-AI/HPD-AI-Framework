namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class LightGbmExtensionsTests
{
    [Fact]
    public void LightGbm_DefaultOptions_CreatesLearner()
    {
        var learner = ILearner.LightGbm();
        Assert.NotNull(learner);
        Assert.IsType<LightGbmLearner>(learner);
    }

    [Fact]
    public void LightGbmBinaryClassification_SetsObjective()
    {
        var learner = ILearner.LightGbmBinaryClassification();
        Assert.IsType<LightGbmLearner>(learner);
        // Verify via output schema — binary mode produces Score + Probability + PredictedLabel
        var schema = new DataSchema(new DataField("Features", DataType.Vector(DataType.Float32, 2)));
        var outputSchema = learner.GetOutputSchema(schema);
        Assert.NotNull(outputSchema.Find("Probability"));
        Assert.NotNull(outputSchema.Find("PredictedLabel"));
    }

    [Fact]
    public void LightGbmRegression_SetsObjective()
    {
        var learner = ILearner.LightGbmRegression();
        Assert.IsType<LightGbmLearner>(learner);
        var schema = new DataSchema(new DataField("Features", DataType.Vector(DataType.Float32, 2)));
        var outputSchema = learner.GetOutputSchema(schema);
        Assert.NotNull(outputSchema.Find("Score"));
        Assert.Null(outputSchema.Find("Probability"));
    }

    [Fact]
    public void LightGbmMulticlass_SetsObjectiveAndClasses()
    {
        var learner = ILearner.LightGbmMulticlass(5);
        Assert.IsType<LightGbmLearner>(learner);
        var schema = new DataSchema(new DataField("Features", DataType.Vector(DataType.Float32, 2)));
        var outputSchema = learner.GetOutputSchema(schema);
        var scoreCol = outputSchema.Find("Score");
        Assert.NotNull(scoreCol);
        Assert.Equal(DataKind.Vector, scoreCol!.Type.Kind);
        Assert.NotNull(outputSchema.Find("PredictedLabel"));
    }

    [Fact]
    public void LightGbmRanking_SetsObjective()
    {
        var learner = ILearner.LightGbmRanking();
        Assert.IsType<LightGbmLearner>(learner);
        var schema = new DataSchema(new DataField("Features", DataType.Vector(DataType.Float32, 2)));
        var outputSchema = learner.GetOutputSchema(schema);
        Assert.NotNull(outputSchema.Find("Score"));
        Assert.Null(outputSchema.Find("Probability"));
    }
}
