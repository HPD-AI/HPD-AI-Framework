namespace HPD.ML.Clustering.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>K-means once read a gap as a number, and gave centres that mean nothing.</summary>
public class MissingValueTests
{
    private static readonly Table Whole = Table.From(("Features", new float[][] { [0, 0], [0, 1], [9, 9], [9, 8] }));
    private static readonly Table Gap = Table.From(("Features", new float?[][] { [0, 0], [0, 1], [9, null], [9, 8] }));
    private const string Message = "Row 2 of 'Features' has no value at place 1.";

    [Fact]
    public void AGap_IsRefused_InTrainingAndScoring()
    {
        ILearner[] learners =
        [
            ILearner.KMeans(options: new() { NumberOfClusters = 2, Seed = 1 }),
            ILearner.MiniBatchKMeans(options: new() { NumberOfClusters = 2, Seed = 1 }),
            ILearner.Dbscan(2, options: new() { MinimumNeighbors = 2 })
        ];
        foreach (var learner in learners)
        {
            Assert.StartsWith(Message, Assert.Throws<InvalidOperationException>(() => learner.Fit(new LearnerInput(Gap))).Message);
            var model = learner.Fit(new LearnerInput(Whole));
            Assert.StartsWith(Message, Assert.Throws<InvalidOperationException>(() => model.Transform.Apply(Gap).ToTable()).Message);
        }
        Assert.StartsWith(Message, Assert.Throws<InvalidOperationException>(() => Gap.NeighborDistances("Features", 2)).Message);
    }
}
