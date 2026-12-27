namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;

/// <summary>Runs alone, since it measures the memory of the process.</summary>
[CollectionDefinition(nameof(NativeMemoryTests), DisableParallelization = true)]
[Collection(nameof(NativeMemoryTests))]
public class NativeMemoryTests
{
    /// <summary>Growth is about zero. Not freeing the datasets costs 27 MB here, not freeing the booster 65 MB.</summary>
    [NativeFact]
    public void RepeatedTraining_FreesTheNativeObjects()
    {
        var data = TrainingData.Create(LightGbmObjective.Regression, rows: 20_000);
        var good = TrainingData.Options(LightGbmObjective.Regression, 1);
        var bad = new LightGbmOptions { Boosting = BoostingType.RandomForest, NumberOfThreads = 1 };

        long Megabytes(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                new LightGbmLearner(options: good).Fit(new LearnerInput(data, data));
                Assert.Throws<InvalidOperationException>(() => new LightGbmLearner(options: bad).Fit(new LearnerInput(data)));
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            return process.WorkingSet64 / 1_000_000;
        }

        long before = Megabytes(10);
        long growth = Megabytes(60) - before;
        Assert.True(growth < 15, $"{growth} MB more after 60 rounds");
    }
}
