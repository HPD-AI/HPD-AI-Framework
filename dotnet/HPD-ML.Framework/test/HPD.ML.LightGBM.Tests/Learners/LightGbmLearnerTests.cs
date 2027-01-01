namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

public class LightGbmLearnerTests
{
    [Fact]
    public void Constructor_DefaultColumns()
    {
        var learner = new LightGbmLearner();
        Assert.NotNull(learner);
        Assert.NotNull(learner.Progress);
    }

    [Fact]
    public void Constructor_CustomColumns()
    {
        var learner = new LightGbmLearner(
            labelColumn: "MyLabel",
            featureColumn: "MyFeatures",
            options: new LightGbmOptions { NumberOfIterations = 50 });
        Assert.NotNull(learner);
    }

    /// <summary>Uses a second copy of the library, for which loading lib_lightgbm fails.</summary>
    [Fact]
    public void Fit_WithoutTheNativeLibrary_SaysWhatToDo()
    {
        var context = new AssemblyLoadContext("without lib_lightgbm");
        var assembly = context.LoadFromAssemblyPath(typeof(LightGbmLearner).Assembly.Location);
        NativeLibrary.SetDllImportResolver(assembly, (_, _, _) => throw new DllNotFoundException("the loader's reason"));
        var learner = (ILearner)Activator.CreateInstance(
            assembly.GetType(typeof(LightGbmLearner).FullName!)!, "Label", "Features", null)!;

        var error = Assert.Throws<DllNotFoundException>(
            () => learner.Fit(new LearnerInput(TrainingData.Create(LightGbmObjective.Regression))));

        Assert.Contains($"could not be loaded on {RuntimeInformation.RuntimeIdentifier}", error.Message);
        Assert.Contains("put lib_lightgbm.", error.Message);
        Assert.Contains("the loader's reason", error.Message);
        Assert.IsType<DllNotFoundException>(error.InnerException);
    }

    [Fact]
    public void GetOutputSchema_MatchesObjective()
    {
        var learner = new LightGbmLearner(options: new LightGbmOptions
        {
            Objective = LightGbmObjective.Binary
        });

        var inputSchema = new DataSchema(new DataField("Features", DataType.Vector(DataType.Float32, 3)));

        var outputSchema = learner.GetOutputSchema(inputSchema);
        Assert.NotNull(outputSchema.Find("Score"));
        Assert.NotNull(outputSchema.Find("Probability"));
        Assert.NotNull(outputSchema.Find("PredictedLabel"));
    }
}
