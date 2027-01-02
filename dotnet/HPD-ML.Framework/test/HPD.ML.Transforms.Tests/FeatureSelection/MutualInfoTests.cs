namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class MutualInfoTests
{
    [Fact]
    public void MI_SelectsTopK()
    {
        // Feature1 = label (perfect correlation), Feature2-5 = random
        var label = new float[] { 0, 1, 0, 1, 0, 1, 0, 1, 0, 1 };
        var feat1 = label.ToArray(); // identical to label
        var feat2 = new float[] { 5, 5, 5, 5, 5, 5, 5, 5, 5, 5 }; // constant
        var feat3 = new float[] { 9, 8, 7, 6, 5, 4, 3, 2, 1, 0 }; // descending
        var data = TestHelper.Data(
            ("Label", label), ("F1", feat1), ("F2", feat2), ("F3", feat3));
        var learner = new MutualInfoFeatureSelectionLearner("Label", ["F1", "F2", "F3"], topK: 2);
        var model = learner.Fit(new LearnerInput(data));
        var result = model.Transform.Apply(data);
        // Should have Label + 2 selected features
        Assert.Equal(3, result.Schema.Count);
        Assert.NotNull(result.Schema.Find("Label"));
    }

    [Fact]
    public void MI_CorrelatedFeature_HighScore()
    {
        var label = new float[] { 0, 0, 0, 0, 0, 1, 1, 1, 1, 1 };
        var correlated = label.ToArray();
        var random = new float[] { 3, 1, 4, 1, 5, 9, 2, 6, 5, 3 };
        var data = TestHelper.Data(
            ("Label", label), ("Corr", correlated), ("Rand", random));
        var learner = new MutualInfoFeatureSelectionLearner("Label", ["Corr", "Rand"], topK: 1);
        var model = learner.Fit(new LearnerInput(data));
        var p = Assert.IsType<MutualInfoParameters>(model.Parameters);
        // Correlated feature should have higher MI
        Assert.True(p.FeatureScores.ContainsKey("Corr"));
    }

    public static TheoryData<Array> ZerosAndOnes =>
    [
        new bool[] { false, false, false, true, true, true },
        new uint[] { 0, 0, 0, 1, 1, 1 },
        new short[] { 0, 0, 0, 1, 1, 1 },
        new byte[] { 0, 0, 0, 1, 1, 1 },
        new decimal[] { 0, 0, 0, 1, 1, 1 },
    ];

    /// <summary>The useful column is last, so that a tie would not pick it by chance.</summary>
    [Theory]
    [MemberData(nameof(ZerosAndOnes))]
    public void MI_ReadsEveryNumberType(Array values)
    {
        float[] floats = [0, 0, 0, 1, 1, 1], noise = [0, 1, 0, 1, 0, 1];
        string Pick(Array label, Array signal) => Assert.Single(
            ((MutualInfoFeatureSelectionTransform)new MutualInfoFeatureSelectionLearner("Label", ["Noise", "Signal"], topK: 1)
                .Fit(new LearnerInput(TestHelper.Data(("Label", label), ("Noise", noise), ("Signal", signal)))).Transform).SelectedColumns);

        Assert.Equal("Signal", Pick(values, floats)); // as the label
        Assert.Equal("Signal", Pick(floats, values)); // as a feature
    }

    [Fact]
    public void MI_RandomFeature_LowScore()
    {
        var label = new float[] { 0, 0, 0, 0, 0, 1, 1, 1, 1, 1 };
        var correlated = label.ToArray();
        var constant = new float[] { 5, 5, 5, 5, 5, 5, 5, 5, 5, 5 };
        var data = TestHelper.Data(
            ("Label", label), ("Corr", correlated), ("Const", constant));
        var learner = new MutualInfoFeatureSelectionLearner("Label", ["Corr", "Const"], topK: 1);
        var model = learner.Fit(new LearnerInput(data));
        // Top-1 should be Corr, not Const
        var result = model.Transform.Apply(data);
        Assert.NotNull(result.Schema.Find("Corr"));
        Assert.Null(result.Schema.Find("Const"));
    }

    [Fact]
    public void MI_Schema_OnlySelectedColumns()
    {
        var data = TestHelper.Data(
            ("Label", new float[] { 0, 1 }),
            ("F1", new float[] { 1, 2 }),
            ("F2", new float[] { 3, 4 }),
            ("F3", new float[] { 5, 6 }));
        var transform = new MutualInfoFeatureSelectionTransform("Label", ["F1", "F3"]);
        var outSchema = transform.GetOutputSchema(data.Schema);
        Assert.Equal(3, outSchema.Count); // Label + F1 + F3
        Assert.NotNull(outSchema.Find("Label"));
        Assert.NotNull(outSchema.Find("F1"));
        Assert.NotNull(outSchema.Find("F3"));
        Assert.Null(outSchema.Find("F2"));
    }

    [Fact]
    public void MI_EmptyData_ReturnsEmptySelection()
    {
        var data = TestHelper.Data(("Label", Array.Empty<float>()), ("F1", Array.Empty<float>()));
        var learner = new MutualInfoFeatureSelectionLearner("Label", ["F1"], topK: 1);
        var model = learner.Fit(new LearnerInput(data));
        var p = Assert.IsType<MutualInfoParameters>(model.Parameters);
        Assert.Empty(p.FeatureScores);
    }

    [Fact]
    public void MI_Discretize_CorrectBins()
    {
        var values = new List<float> { 1, 2, 3, 4 };
        var bins = MutualInfoFeatureSelectionLearner.Discretize(values, numBins: 2);
        Assert.Equal(4, bins.Length);
        // Should have 2 distinct bin values
        var unique = bins.Distinct().Count();
        Assert.True(unique <= 2);
    }

    [Fact]
    public void MI_ComputeMI_PerfectCorrelation()
    {
        var x = new int[] { 0, 0, 1, 1 };
        var y = new int[] { 0, 0, 1, 1 };
        var mi = MutualInfoFeatureSelectionLearner.ComputeMutualInformation(x, y, 4);
        Assert.True(mi > 0);
    }

    [Fact]
    public void MI_ComputeMI_Independent()
    {
        // Uniform independent: all 4 combinations equally likely
        var x = new int[] { 0, 0, 1, 1 };
        var y = new int[] { 0, 1, 0, 1 };
        var mi = MutualInfoFeatureSelectionLearner.ComputeMutualInformation(x, y, 4);
        Assert.Equal(0.0, mi, 0.001);
    }

    [Fact]
    public void MI_Parameters_HasScores()
    {
        var data = TestHelper.Data(
            ("Label", new float[] { 0, 1, 0, 1 }),
            ("F1", new float[] { 0, 1, 0, 1 }));
        var learner = new MutualInfoFeatureSelectionLearner("Label", ["F1"], topK: 1);
        var model = learner.Fit(new LearnerInput(data));
        var p = Assert.IsType<MutualInfoParameters>(model.Parameters);
        Assert.Single(p.FeatureScores);
        Assert.True(p.FeatureScores["F1"] > 0);
    }

    [Fact]
    public async Task MI_FitAsync_SameResult()
    {
        var data = TestHelper.Data(
            ("Label", new float[] { 0, 1, 0, 1 }),
            ("F1", new float[] { 0, 1, 0, 1 }));
        var learner = new MutualInfoFeatureSelectionLearner("Label", ["F1"], topK: 1);
        var syncModel = learner.Fit(new LearnerInput(data));
        var asyncModel = await learner.FitAsync(new LearnerInput(data));
        var syncP = (MutualInfoParameters)syncModel.Parameters;
        var asyncP = (MutualInfoParameters)asyncModel.Parameters;
        Assert.Equal(syncP.FeatureScores["F1"], asyncP.FeatureScores["F1"], 0.001);
    }

    // 64 classes, and a feature that says whether the class is odd: that is one bit of it. Binned into 32 by quantiles,
    // neighbouring classes, one odd and one even, fell into one bin, and the feature seemed to say almost nothing.
    [Fact]
    public void MutualInformation_CountsAClassLabelAsClasses()
    {
        var label = Enumerable.Range(0, 6_400).Select(i => i % 64).ToArray();
        var odd = label.Select(c => (float)(c % 2)).ToArray();
        IDataHandle Data(ColumnData labels) => Table.From(("Odd", ColumnData.From<float>(odd)), ("Label", labels));
        double Score(ColumnData labels)
            => ((MutualInfoParameters)new MutualInfoFeatureSelectionLearner("Label", ["Odd"], 1)
                .Fit(new LearnerInput(Data(labels))).Parameters).FeatureScores["Odd"];

        Assert.Equal(Math.Log(2), Score(ColumnData.From<int>(label)), 10);
        // A number that is not a whole number type is binned, as before.
        double binned = Score(ColumnData.From<float>(Array.ConvertAll(label, c => (float)c)));
        var bins = MutualInfoFeatureSelectionLearner.Discretize(Array.ConvertAll(label, c => (float)c), 32);
        Assert.Equal(32, bins.Distinct().Count());
        Assert.Equal(MutualInfoFeatureSelectionLearner.ComputeMutualInformation(
            MutualInfoFeatureSelectionLearner.Discretize(odd, 32), bins, label.Length), binned);
        Assert.Equal(0.013485, binned, 6);
    }
}
