namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Recommendation;

/// <summary>What only a recommender has: ids of any type, and lists of items from a loaded model.</summary>
public class RecommendationRoundTripTests
{
    public static TheoryData<Array> Users => [
        new[] { "Anna", "\ud800", "Anna", "Cleo" }, new[] { 3, -1, 3, 2 }, new long[] { 3, long.MinValue, 3, 2 }, new uint[] { 3, uint.MaxValue, 3, 2 },
        new ulong[] { 3, ulong.MaxValue, 3, 2 }, new short[] { 3, -1, 3, 2 }, new ushort[] { 3, 1, 3, 2 }, new byte[] { 3, 1, 3, 2 }, new sbyte[] { 3, -1, 3, 2 }];

    [Theory]
    [MemberData(nameof(Users))]
    public void ALoadedModel_GivesTheSameLists(Array users)
    {
        var table = InMemoryDataHandle.FromColumns(("User", users), ("Item", new[] { "a", "b", "c", "a" }), ("Stars", new[] { 1, 5, 4, 2 }));
        ILearner[] learners = [ILearner.MatrixFactorization("User", "Item", "Stars"), ILearner.ImplicitMatrixFactorization("User", "Item")];
        foreach (var learner in learners)
        {
            var model = (new ColumnCopyTransform("Stars", "Copy") | learner).Fit(table);
            var loaded = RoundTrip.SaveAndLoad(model);

            Assert.Equal(users.GetType().GetElementType(), loaded.Recommender.Users.Type);
            Assert.Equal(model.Recommender.Users, loaded.Recommender.Users);
            foreach (var user in users)
                foreach (bool includeSeen in new[] { false, true })
                    Assert.Equal(model.Recommend(user, 3, includeSeen), loaded.Recommend(user, 3, includeSeen));
            Assert.Equal(2, loaded.Recommend(users.GetValue(1)!).Count);
            Assert.Equal(model.Similar("a"), loaded.Similar("a"));
        }
    }
}
