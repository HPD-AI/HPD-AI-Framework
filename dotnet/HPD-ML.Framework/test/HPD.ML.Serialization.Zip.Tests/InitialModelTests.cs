namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// A learner continues from an InitialModel or refuses it, but never ignores it. It is here because this
/// project knows every library.
/// </summary>
public class InitialModelTests
{
    /// <summary>The learners that are not checked here, and why.</summary>
    private static readonly Dictionary<string, string> Others = new()
    {
        ["AveragedPerceptronLearner"] = "continues from it",
        ["OnlineGradientDescentLearner"] = "continues from it",
        ["NeuralNetworkLearner"] = "continues from it; tested in its own tests",
        ["PipelineLearner"] = "continues from it; tested in Core",
        ["CrossFitLearner"] = "does what the learner it holds does; tested in Core",
    };

    private static ILearner[] Learners
        => [.. RequiredColumnsTests.Cases.Select(c => c.Step).OfType<ILearner>()
            .Where(l => !Others.ContainsKey(l.GetType().Name)).DistinctBy(l => l.GetType())];

    [Fact]
    public void EveryLearnerIsChecked()
        => Assert.Equal(
            CodecCoverageTests.Implementations<ILearner>().Select(t => t.Name).Order(),
            Learners.Select(l => l.GetType().Name).Concat(Others.Keys).Order());

    [Fact]
    public async Task AnInitialModel_IsRefusedBeforeTheDataIsRead()
    {
        var unreadable = new Unreadable(Data.Table(1, seed: 1).Schema);
        var initial = new Model(ColumnSelectTransform.Drop("X"), new PipelineParameters([]), Contract: ByHand.Contract);
        var input = new LearnerInput(unreadable, InitialModel: initial);

        foreach (var learner in Learners)
        {
            string name = learner.GetType().Name;
            Assert.StartsWith($"{name} cannot continue", Assert.Throws<NotSupportedException>(() => learner.Fit(input)).Message);
            Assert.StartsWith($"{name} cannot continue", (await Assert.ThrowsAsync<NotSupportedException>(() => learner.FitAsync(input))).Message);
        }
    }
}
