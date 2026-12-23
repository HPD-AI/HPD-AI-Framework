namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;

/// <summary>Managed scoring gives exactly what the native library predicts with the same booster.</summary>
public class NativeParityTests
{
    public static TheoryData<LightGbmObjective, BoostingType> EveryObjectiveAndBoosting()
    {
        var cases = new TheoryData<LightGbmObjective, BoostingType>();
        foreach (var objective in Enum.GetValues<LightGbmObjective>())
            foreach (var boosting in Enum.GetValues<BoostingType>())
                cases.Add(objective, boosting);
        return cases;
    }

    private static LightGbmOptions With(LightGbmOptions options, BoostingType boosting) => options with
    {
        Boosting = boosting,
        // A random forest must sample; GOSS must not.
        BaggingFraction = boosting == BoostingType.RandomForest ? 0.7 : 1,
        BaggingFrequency = boosting == BoostingType.RandomForest ? 1 : 0,
        FeatureFraction = boosting == BoostingType.RandomForest ? 0.8 : 1,
    };

    [NativeTheory]
    [MemberData(nameof(EveryObjectiveAndBoosting))]
    public void RawScores_AreNative(LightGbmObjective objective, BoostingType boosting)
        => AssertParity(TrainingData.Create(objective), With(TrainingData.Options(objective), boosting));

    /// <summary>The learner's output columns against the native prediction of the same training.</summary>
    [NativeTheory]
    [MemberData(nameof(EveryObjectiveAndBoosting))]
    public void LearnerOutput_IsNative(LightGbmObjective objective, BoostingType boosting)
    {
        var data = TrainingData.Create(objective);
        var options = With(TrainingData.Options(objective), boosting);
        using var booster = NativeBooster.Train(data, options);
        var rows = TrainingData.Probes(TreeModelParser.Parse(booster.ModelText()));

        var model = new LightGbmLearner(options: options).Fit(new LearnerInput(data));
        var output = model.Transform.Apply(TrainingData.Create(rows, _ => 0));

        var raw = booster.Predict(rows, raw: true);
        var native = booster.Predict(rows, raw: false);
        switch (objective)
        {
            case LightGbmObjective.Binary:
                Assert.Equal(raw.Select(r => (float)r[0]), TestHelper.CollectFloat(output, "Score"));
                Assert.Equal(native.Select(r => (float)r[0]), TestHelper.CollectFloat(output, "Probability"));
                Assert.Equal(native.Select(r => (float)r[0] >= 0.5f), TestHelper.CollectBool(output, "PredictedLabel"));
                break;
            case LightGbmObjective.Multiclass:
                Assert.Equal(native.Select(r => r.Select(p => (float)p).ToArray()), TestHelper.CollectFloatArray(output, "Score"));
                Assert.Equal(raw.Select(r => (uint)Array.IndexOf(r, r.Max())), TestHelper.CollectUint(output, "PredictedLabel"));
                break;
            default:
                Assert.Equal(native.Select(r => (float)r[0]), TestHelper.CollectFloat(output, "Score"));
                break;
        }
    }

    [NativeTheory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void MissingValueOptions(bool handleMissing, bool zeroAsMissing)
    {
        var data = TrainingData.Create(LightGbmObjective.Regression);
        var options = TrainingData.Options(LightGbmObjective.Regression, iterations: 20) with
        {
            HandleMissingValue = handleMissing, UseZeroAsMissing = zeroAsMissing
        };
        AssertParity(data, options);
    }

    /// <summary>Missing values that are best sent left and best sent right.</summary>
    [NativeTheory]
    [InlineData(-5f)]
    [InlineData(5f)]
    public void MissingValues_GoWhereTrainingSentThem(float labelOfMissing)
    {
        var data = TrainingData.Create(TrainingData.Features(300, 1), x => float.IsNaN(x[1]) ? labelOfMissing : x[1] / 10);
        var ensemble = AssertParity(data, TrainingData.Options(LightGbmObjective.Regression, 60));
        Assert.Equal(labelOfMissing, ensemble.Score([0.1f, float.NaN, 0.3f, 7])[0], 0.1);
    }

    /// <summary>LightGbmOptions cannot mark a categorical feature, but the trees and the parser support them.</summary>
    [NativeTheory]
    [InlineData(LightGbmObjective.Regression)]
    [InlineData(LightGbmObjective.Binary)]
    [InlineData(LightGbmObjective.Multiclass)]
    public void CategoricalSplits(LightGbmObjective objective)
    {
        var ensemble = AssertParity(TrainingData.Create(objective, rows: 800), TrainingData.Options(objective),
            "categorical_feature=3 min_data_per_group=1 cat_smooth=1 cat_l2=0");
        Assert.Contains(ensemble.Trees, t => t.IsCategoricalSplit.Contains(true) && t.IsCategoricalSplit.Contains(false));
        // Bit 31 of the first word, and the second word.
        Assert.Contains(ensemble.Trees, t => t.CategoricalValues.Any(v => v?.Contains(31) == true));
        Assert.Contains(ensemble.Trees, t => t.CategoricalValues.Any(v => v?.Any(c => c >= 32) == true));
    }

    [NativeTheory]
    [InlineData(LightGbmObjective.Regression)]
    [InlineData(LightGbmObjective.Binary)]
    [InlineData(LightGbmObjective.Multiclass)]
    [InlineData(LightGbmObjective.Poisson)]
    public void NothingToSplit(LightGbmObjective objective)
    {
        var ensemble = AssertParity(
            TrainingData.Create(objective, rows: 30), TrainingData.Options(objective) with { MinDataInLeaf = 100 });
        Assert.All(ensemble.Trees, t => Assert.Equal(1, t.NumLeaves));
    }

    [NativeFact]
    public void MulticlassWithAnAbsentClass()
        => AssertParity(
            TrainingData.Create(TrainingData.Features(200, 1), x => x[0] > 0 ? 2 : 0),
            TrainingData.Options(LightGbmObjective.Multiclass));

    [NativeFact]
    public void Weights_ChangeTheModel()
    {
        var data = TrainingData.Create(LightGbmObjective.Regression);
        var options = TrainingData.Options(LightGbmObjective.Regression);
        using var plain = NativeBooster.Train(data, options);
        using var weighted = NativeBooster.Train(data, options, weightColumn: "Weight");

        float[][] rows = TrainingData.Features(50, 3);
        Assert.NotEqual(plain.Predict(rows, raw: true), weighted.Predict(rows, raw: true));
        AssertParity(weighted);
    }

    private static TreeEnsemble AssertParity(IDataHandle data, LightGbmOptions options, string extraParameters = "")
    {
        using var booster = NativeBooster.Train(data, options, extraParameters);
        return AssertParity(booster);
    }

    private static TreeEnsemble AssertParity(NativeBooster booster)
    {
        var ensemble = TreeModelParser.Parse(booster.ModelText());
        Assert.NotEmpty(ensemble.Trees);
        var rows = TrainingData.Probes(ensemble);
        var native = booster.Predict(rows, raw: true);
        for (int i = 0; i < rows.Length; i++)
            Assert.True(native[i].SequenceEqual(ensemble.Score(rows[i])),
                $"Row [{string.Join(", ", rows[i])}]: native {string.Join(", ", native[i])}, managed {string.Join(", ", ensemble.Score(rows[i]))}");
        return ensemble;
    }
}
