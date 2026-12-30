namespace HPD.ML.Recommendation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class RecommendTests
{
    /// <summary>Two factors that are easy to follow, and Anna has A and C.</summary>
    private static readonly MatrixFactorizationParameters Parameters = new(
        IdList.Of(new[] { "Anna", "Ben" }), IdList.Of(new[] { "A", "B", "C", "D", "E", "F" }), 3, [1, 0], [0, 0.5f, 0, 0, 0.5f, -1], 2,
        [1, 0, 0, 1], [2, 0, 1, 0, 0, 2, 1, 1, 1, 0, 0, 0], [0, 2, 2], [0, 2]);

    private static string Names(IEnumerable<RecommendedItem> list) => string.Concat(list.Select(r => r.Item));

    [Fact]
    public void TheBestComeFirst_WithoutWhatTheUserHas_AndEqualOnesInOrder()
    {
        // A 6, B 5.5, C 4, D 5, E 5.5, F 3
        Assert.Equal([new("B", 5.5f), new("E", 5.5f), new("D", 5), new("F", 3)], Parameters.Recommend("Anna"));
        Assert.Equal("ABEDCF", Names(Parameters.Recommend("Anna", includeSeen: true)));
        for (int count = 1; count <= 6; count++)
            Assert.Equal("ABEDCF"[..count], Names(Parameters.Recommend("Anna", count, includeSeen: true)));
    }

    [Fact]
    public void ManyItems_AreTheSameAsSortingAll()
    {
        var random = new Random(1);
        float[] biases = [.. Enumerable.Range(0, 1000).Select(_ => (float)random.Next(50))];
        var parameters = new MatrixFactorizationParameters(
            IdList.Of(new[] { 1 }), IdList.Of(Enumerable.Range(0, 1000).ToArray()), 0, [0], biases, 1, [0], new float[1000], [0, 0], []);
        var sorted = Enumerable.Range(0, 1000).OrderByDescending(i => biases[i]).ThenBy(i => i).ToArray();
        foreach (int count in new[] { 1, 10, 500, 1000, 5000 })
            Assert.Equal(sorted.Take(count), parameters.Recommend(1, count).Select(r => (int)r.Item));
    }

    [Fact]
    public void ANewUser_GetsTheItemsWithTheHighestBias()
        => Assert.Equal("BEACDF", Names(Parameters.Recommend("Zoe")));

    [Fact]
    public void Similar_IsTheCosine_WithoutTheItemItself()
    {
        var similar = Parameters.Similar("A");
        Assert.Equal("BEDCF", Names(similar)); // C is at a right angle, and F has no factors
        Assert.Equal((1f, 1f), (similar[0].Score, similar[1].Score));
        Assert.Equal(Math.Sqrt(0.5), similar[2].Score, 1e-6);
        Assert.Equal((0f, 0f), (similar[3].Score, similar[4].Score));
        Assert.Equal("BE", Names(Parameters.Similar("A", 2)));
    }

    [Fact]
    public void WrongCalls_SayWhatIsWrong()
    {
        Assert.StartsWith("The item 'Z' is not in the training data", Assert.Throws<ArgumentException>(() => Parameters.Similar("Z")).Message);
        Assert.Contains("the text", Assert.Throws<ArgumentException>(() => new MatrixFactorizationParameters(
            IdList.Of(new[] { 1 }), IdList.Of(new[] { 1 }), 0, [0], [0], 1, [0], [0], [0, 0], []).Recommend("Anna")).Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => Parameters.Recommend("Anna", 0));
        Assert.Throws<ArgumentNullException>(() => Parameters.Recommend(null!));
    }

    [Fact]
    public void AModelOrAPipeline_LeadsToItInOneStep()
    {
        var table = TestHelper.Data(("Who", new[] { "a", "a", "b" }), ("Item", new[] { 1L, 2, 1 }), ("Stars", new[] { 1, 5, 2 }));
        var learner = ILearner.MatrixFactorization("User", "Item", "Stars", new() { Seed = 1 });
        var model = (new ColumnRenameTransform("Who", "User") | learner).Fit(table);
        Assert.Equal(2L, Assert.Single(model.Recommend("b")).Item);
        Assert.Equal(1L, Assert.Single(model.Similar(2)).Item);

        var nested = new Model(model.Transform, new PipelineParameters([new PipelineParameters([Parameters])]), Contract: null);
        Assert.Same(Parameters, nested.Recommender);
        var none = new Model(model.Transform, new PipelineParameters([]), Contract: null);
        Assert.StartsWith("This model cannot recommend", Assert.Throws<InvalidOperationException>(() => none.Recommend("a")).Message);
        var two = new Model(model.Transform, new PipelineParameters([Parameters, Parameters]), Contract: null);
        Assert.StartsWith("This model has 2 recommenders", Assert.Throws<InvalidOperationException>(() => two.Recommend("a")).Message);
    }

    [Fact]
    public void AListHasTheScoresThatApplyGives()
    {
        var rows = TestHelper.Planted(50, 40, 2, 0.3, 0.3, seed: 1);
        foreach (var learner in new[] { ILearner.MatrixFactorization("User", "Item", "Stars"), ILearner.ImplicitMatrixFactorization("User", "Item") })
        {
            var model = learner.Fit(TestHelper.Table(rows));
            foreach (int user in new[] { rows.Users[0], 1000 })
            {
                var list = model.Recommend(user, 1000, includeSeen: true);
                var pairs = TestHelper.Data(("User", list.Select(_ => user).ToArray()), ("Item", list.Select(r => (int)r.Item).ToArray()));
                Assert.Equal(model.Scores(pairs), list.Select(r => r.Score));
                var seen = Enumerable.Range(0, rows.Users.Length).Where(i => rows.Users[i] == user).Select(i => rows.Items[i]).ToHashSet();
                Assert.Equal(list.Where(r => !seen.Contains((int)r.Item)), model.Recommend(user, 1000));
            }
        }
    }

    [Fact]
    public void ParametersThatDoNotFitTogether_AreRefused()
    {
        IdList one = IdList.Of(new[] { 1 }), two = IdList.Of(new[] { 1, 2 });
        ImplicitMatrixFactorizationParameters Create(IdList users, float[] userFactors, int[] starts, int[] items)
            => new(users, two, 1, userFactors, [0, 0], starts, items);
        Create(one, [0], [0, 2], [0, 1]);
        Assert.Throws<ArgumentException>(() => Create(two, [0], [0, 1, 2], [0, 1]));
        Assert.Throws<ArgumentException>(() => Create(one, [float.NaN], [0, 2], [0, 1]));
        Assert.Throws<ArgumentException>(() => Create(one, [0], [0, 1], [0, 1]));
        Assert.Throws<ArgumentException>(() => Create(one, [0], [0, 2], [1, 0]));
        Assert.Throws<ArgumentException>(() => Create(one, [0], [0, 2], [0, 2]));
        Assert.Throws<ArgumentException>(() => Create(two, [0, 0], [0, 3, 2], [0, 1]));
    }
}
