namespace HPD.ML.MulticlassClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using static Samples;

/// <summary>What both learners share: which labels and features they take, and the columns that they add.</summary>
public class BothLearnersTests
{
    private const string Softmax = "softmax", Bayes = "naive Bayes";

    public static TheoryData<string> Both => [Softmax, Bayes];

    private static ILearner Learner(string name, int? classes = null) => name == Softmax
        ? ILearner.MulticlassLogisticRegression(options: new() { NumberOfClasses = classes })
        : ILearner.NaiveBayes(options: new() { NumberOfClasses = classes });

    private static string Error(string name, IDataHandle data, int? classes = null)
        => Assert.Throws<InvalidOperationException>(() => Learner(name, classes).Fit(data)).Message;

    [Theory]
    [MemberData(nameof(Both))]
    public void Output_IsTheProbabilityOfEachClass_AndTheMostProbableOne(string name)
    {
        var data = Rows(X, Y);
        var learner = Learner(name, classes: 3);
        var scored = learner.Fit(data).Apply(data);

        Assert.Equal(["Features", "Label", "Score", "PredictedLabel"], scored.Schema.Fields.Select(c => c.Name));
        foreach (var schema in new[] { scored.Schema, learner.GetOutputSchema(data.Schema) })
        {
            Assert.Equal(DataType.Vector(DataType.Float32, 3), schema["Score"].Type);
            Assert.Equal(DataType.UInt32, schema["PredictedLabel"].Type);
        }
        var probabilities = Column<float[]>(scored, "Score");
        Assert.All(probabilities, p => Assert.Equal(1, p.Sum(), 1e-6));
        Assert.Equal(probabilities.Select(p => (uint)Array.IndexOf(p, p.Max())), Column<uint>(scored, "PredictedLabel"));
        Assert.True(Column<uint>(scored, "PredictedLabel").Zip(Y).Count(p => p.First == p.Second) >= 16);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void WithoutNumberOfClasses_TheSizeOfScoreIsKnownAfterTraining(string name)
    {
        var data = Rows(X, Y);
        Assert.Equal(DataType.List(DataType.Float32), Learner(name).GetOutputSchema(data.Schema)["Score"].Type);
        Assert.Equal(DataType.Vector(DataType.Float32, 3), Learner(name).Fit(data).Apply(data).Schema["Score"].Type);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void EveryTypeOfWholeNumber_IsTheSameLabel(string name)
    {
        var expected = Probabilities(Learner(name).Fit(Rows(X, Y)), Asked);
        foreach (Array labels in new Array[]
        {
            Y.Select(v => (uint)v).ToArray(), Y.Select(v => (long)v).ToArray(), Y.Select(v => (byte)v).ToArray(),
            Y.Select(v => (float)v).ToArray(), Y.Select(v => (double)v).ToArray(), Y.Select(v => (object)v).ToArray()
        })
            Assert.Equal(expected, Probabilities(Learner(name).Fit(Rows(X, labels)), Asked));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void YesAndNo_AreTwoClasses(string name)
    {
        var numbers = Of([0, 1]);
        var yesNo = Rows(Column<float[]>(numbers, "Features").ToArray(), Column<int>(numbers, "Label").Select(v => v == 1).ToArray());
        Assert.Equal(Probabilities(Learner(name).Fit(numbers), Asked), Probabilities(Learner(name).Fit(yesNo), Asked));
    }

    [Theory]
    [InlineData(Softmax, -1f, "Row 4 of the label 'Label' is -1, but classes are numbered from 0. ValueToKey gives -1")]
    [InlineData(Bayes, -1f, "Row 4 of the label 'Label' is -1, but classes are numbered from 0. ValueToKey gives -1")]
    [InlineData(Softmax, 1.5f, "Row 4 of the label 'Label' is 1.5, but a class is a whole number from 0.")]
    [InlineData(Bayes, 1.5f, "Row 4 of the label 'Label' is 1.5, but a class is a whole number from 0.")]
    [InlineData(Softmax, float.NaN, "Row 4 of the label 'Label' is NaN, but")]
    [InlineData(Bayes, float.NaN, "Row 4 of the label 'Label' is NaN, but")]
    public void ALabelThatIsNoClass_IsAnError(string name, float label, string expected)
    {
        var labels = Y.Select(v => (float)v).ToArray();
        labels[4] = labels[20] = label;
        Assert.StartsWith(expected, Error(name, Rows(X, labels)));
        Assert.StartsWith(expected, Error(name, Rows(X, labels), classes: 3));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void ATextOrMissingLabel_IsAnError(string name)
    {
        Assert.StartsWith("Row 0 of the label 'Label' is the text 'red', but a class is a whole number from 0. Use ValueToKey",
            Error(name, Rows(X, Y.Select(_ => "red").ToArray())));
        Assert.StartsWith("Row 1 of the label 'Label' is missing", Error(name, Rows(X, Y.Select((v, i) => i == 1 ? null : (int?)v).ToArray())));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void AClassBeyondNumberOfClasses_IsAnError(string name)
        => Assert.StartsWith("Row 2 of the label 'Label' is 2, but with NumberOfClasses = 2 they go from 0 to 1.", Error(name, Rows(X, Y), classes: 2));

    /// <summary>It may be a label that counts from 1, or an amount, so it is not guessed.</summary>
    [Theory]
    [MemberData(nameof(Both))]
    public void AGapInTheClasses_IsAnError_UnlessNumberOfClassesIsGiven(string name)
    {
        Assert.StartsWith("The label 'Label' has class 3, but no row has class 0. Number the classes from 0 without gaps",
            Error(name, Rows(X, Y.Select(v => v + 1).ToArray())));
        Assert.StartsWith("The label 'Label' has class 2, but no row has class 1.", Error(name, Of([0, 2])));
        Assert.StartsWith("The label 'Label' has class 2000000000, but no row has class 1.",
            Error(name, Rows(X, Y.Select(v => v == 0 ? 0 : 2_000_000_000).ToArray())));

        // Class 2 at the place of 4 changes nothing about the others.
        var gaps = Learner(name, classes: 6).Fit(Rows(X, Y.Select(v => new[] { 1, 3, 4 }[v]).ToArray()));
        var without = Column<float[]>(Learner(name).Fit(Rows(X, Y)).Apply(Asking(Asked)), "Score");
        Assert.Equal(without.Select(p => new[] { 0, p[0], 0, p[1], p[2], 0 }), Column<float[]>(gaps.Apply(Asking(Asked)), "Score"));
        Assert.Equal([1u, 3u], Column<uint>(gaps.Apply(Asking(Asked)), "PredictedLabel").Distinct().Order());
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void OnlyOneClass_IsAnError(string name)
    {
        Assert.StartsWith("Every row of the label 'Label' has class 0.", Error(name, Rows(X, new int[X.Length])));
        Assert.StartsWith("Every row of the label 'Label' has class 1.", Error(name, Rows(X, Y.Select(_ => 1).ToArray()), classes: 3));
        Assert.StartsWith("Every row of the label 'Label' has class 0.", Error(name, Rows(X[..1], new[] { 0 })));
        Assert.StartsWith("Every row of the label 'Label' has class 9000.", Error(name, Rows(X[..1], new[] { 9000 }), classes: 9001));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void NoRows_AreAnError(string name)
        => Assert.StartsWith("The training data has no rows", Error(name, Rows(Array.Empty<float[]>(), Array.Empty<int>())));

    [Theory]
    [MemberData(nameof(Both))]
    public void NumbersThatCannotBeUsed_AreAnError_InTrainingAndScoring(string name)
    {
        var model = Learner(name).Fit(Rows(X, Y));
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            float[][] x = [.. X];
            x[5] = [1, 2, bad];
            x[23] = [bad, 2, 3];
            string training = Error(name, Rows(x, Y));
            Assert.StartsWith("Row 5 of 'Features' has ", training);
            Assert.Contains("at position 2. It must be a number. Fill gaps with ReplaceMissing", training);

            string scoring = Assert.Throws<InvalidOperationException>(() => model.Apply(Asking(x)).ToTable()).Message;
            Assert.StartsWith("'Features' has ", scoring);
            Assert.Contains("ReplaceMissing", scoring);
        }
        Assert.StartsWith("Row 1 of 'Features' has NaN. It must", Error(name, Rows(new[] { 1f, float.NaN, 3f }, new[] { 0, 1, 1 })));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void RowsOfDifferentLengths_AreAnError(string name)
    {
        float[][] x = [.. X];
        x[7] = [1, 2];
        Assert.StartsWith("Row 7 of 'Features' has 2 values, but 3 are needed.", Error(name, Rows(x, Y)));
        Assert.StartsWith("Row 0 of 'Features' has no values", Error(name, Rows(X.Select(_ => Array.Empty<float>()).ToArray(), Y)));

        string scoring = Assert.Throws<InvalidOperationException>(() => Learner(name).Fit(Rows(X, Y)).Apply(Asking(x)).ToTable()).Message;
        Assert.StartsWith("Row 7 of 'Features' has 2 values, but 3 are needed.", scoring);
        string alone = Assert.Throws<InvalidOperationException>(
            () => Learner(name).Fit(Rows(X, Y)).Apply(Asking(new float[][] { [1, 2] })).ToTable()).Message;
        Assert.StartsWith("'Features' has 2 values, but the model was trained on 3.", alone);
    }

    [Theory]
    [MemberData(nameof(Both))]
    public void DuplicateRows_ChangeNothing_ButHowMuchTheyCount(string name)
    {
        // Two copies of all rows are as much as half the penalty.
        var twice = Rows(X.Concat(X).ToArray(), Y.Concat(Y).ToArray());
        var learner = name == Softmax ? ILearner.MulticlassLogisticRegression(options: new() { L2Regularization = 0.5f }) : Learner(name);
        var once = name == Softmax ? ILearner.MulticlassLogisticRegression(options: new() { L2Regularization = 0.25f }) : Learner(name);
        Near([.. Probabilities(once.Fit(Rows(X, Y)), Asked).Select(p => (double)p)], Probabilities(learner.Fit(twice), Asked), 1e-6);
    }

    /// <summary>Enough rows for many blocks, which are done in another order every time.</summary>
    [Theory]
    [MemberData(nameof(Both))]
    public async Task TheResult_IsTheSameEveryTime(string name)
    {
        var data = Many(20_000, 7, 5);
        double[] Numbers(IModel model) => model.Parameters is MulticlassLinearParameters p
            ? [.. p.Weights, .. p.Biases] : [.. ((NaiveBayesParameters)model.Parameters).Means, .. ((NaiveBayesParameters)model.Parameters).Variances];

        var expected = Numbers(Learner(name).Fit(data));
        for (int i = 0; i < 3; i++)
            Assert.Equal(expected, Numbers(await Learner(name).FitAsync(new LearnerInput(data))));
    }

    [Theory]
    [MemberData(nameof(Both))]
    public async Task ACancelledTraining_Stops(string name)
        => await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Learner(name).FitAsync(new LearnerInput(Rows(X, Y)), new CancellationToken(canceled: true)));

    [Theory]
    [MemberData(nameof(Both))]
    public void ManyFeatures_AreScoredToo(string name)
    {
        var data = Many(300, 700, 3);
        var scored = Learner(name).Fit(data).Apply(data);
        Assert.All(Column<float[]>(scored, "Score"), p => Assert.Equal(1, p.Sum(), 1e-5));
        Assert.True(Column<uint>(scored, "PredictedLabel").Zip(Column<int>(data, "Label")).Count(p => p.First == p.Second) > 290);
    }

    /// <summary>Row by row and all at once are two ways through the code.</summary>
    [Theory]
    [MemberData(nameof(Both))]
    public void Materialized_EqualsRowByRow(string name)
    {
        var data = Many(3000, 5, 3);
        var scored = Learner(name).Fit(data).Apply(data);
        Assert.Equal(Column<float[]>(scored, "Score"), Column<float[]>(scored.ToTable(), "Score"));
    }
}
