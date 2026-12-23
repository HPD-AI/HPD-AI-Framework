using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

public class SplitDataHandleTests
{
    [Fact]
    public void Split_DefaultFraction_80_20()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var (train, test) = handle.Split(seed: 42);

        Assert.Equal(80L, train.RowCount);
        Assert.Equal(20L, test.RowCount);
    }

    [Fact]
    public void Split_CustomFraction()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var (train, test) = handle.Split(0.3, seed: 42);

        Assert.Equal(70L, train.RowCount);
        Assert.Equal(30L, test.RowCount);
    }

    [Fact]
    public void Split_NoOverlap()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var (train, test) = handle.Split(seed: 42);

        var trainIds = TestHelpers.CollectIntColumn(train, "Id").ToHashSet();
        var testIds = TestHelpers.CollectIntColumn(test, "Id").ToHashSet();

        Assert.Empty(trainIds.Intersect(testIds));
    }

    [Fact]
    public void Split_UnionIsComplete()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var (train, test) = handle.Split(seed: 42);

        var trainIds = TestHelpers.CollectIntColumn(train, "Id");
        var testIds = TestHelpers.CollectIntColumn(test, "Id");
        var all = trainIds.Concat(testIds).Order().ToList();

        Assert.Equal(Enumerable.Range(0, 100).ToList(), all);
    }

    [Fact]
    public void Split_Deterministic_WithSeed()
    {
        var handle = TestHelpers.CreateSimpleHandle(50);
        var (train1, _) = handle.Split(seed: 42);
        var (train2, _) = handle.Split(seed: 42);

        var ids1 = TestHelpers.CollectIntColumn(train1, "Id");
        var ids2 = TestHelpers.CollectIntColumn(train2, "Id");
        Assert.Equal(ids1, ids2);
    }

    [Fact]
    public void Folds_DefaultCount_Returns5Pairs()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var folds = handle.Folds(seed: 42);

        Assert.Equal(5, folds.Count);
    }

    [Fact]
    public void Folds_EachFoldTestIsDisjoint()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var folds = handle.Folds(seed: 42);

        var allTestIds = new List<HashSet<int>>();
        foreach (var (_, test) in folds)
            allTestIds.Add(TestHelpers.CollectIntColumn(test, "Id").ToHashSet());

        for (int i = 0; i < allTestIds.Count; i++)
            for (int j = i + 1; j < allTestIds.Count; j++)
                Assert.Empty(allTestIds[i].Intersect(allTestIds[j]));
    }

    [Fact]
    public void Folds_EachFoldUnionIsComplete()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        var folds = handle.Folds(seed: 42);

        foreach (var (train, test) in folds)
        {
            var trainIds = TestHelpers.CollectIntColumn(train, "Id");
            var testIds = TestHelpers.CollectIntColumn(test, "Id");
            var all = trainIds.Concat(testIds).Order().ToList();
            Assert.Equal(Enumerable.Range(0, 100).ToList(), all);
        }
    }

    [Fact]
    public void Folds_Deterministic_WithSeed()
    {
        var handle = TestHelpers.CreateSimpleHandle(50);
        var a = handle.Folds(seed: 42);
        var b = handle.Folds(seed: 42);

        for (int i = 0; i < a.Count; i++)
        {
            var aTest = TestHelpers.CollectIntColumn(a[i].Test, "Id");
            var bTest = TestHelpers.CollectIntColumn(b[i].Test, "Id");
            Assert.Equal(aTest, bTest);
        }
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(20)]
    [InlineData(double.NaN)]
    public void Split_FractionOutside0To1_Throws(double fraction)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => TestHelpers.CreateSimpleHandle(10).Split(fraction));
        Assert.Contains("from 0 to 1", error.Message);
    }

    [Fact]
    public void Split_OnlyAFractionOf0Or1_LeavesASideEmpty()
    {
        var three = TestHelpers.CreateSimpleHandle(3);
        Assert.Equal(0, three.Split(0).Test.RowCount);
        Assert.Equal(0, three.Split(1).Train.RowCount);

        var error = Assert.Throws<InvalidOperationException>(() => three.Split(0.2));
        Assert.Contains("3 rows are too few to split with a test fraction of 0.2", error.Message);
        Assert.Throws<InvalidOperationException>(() => TestHelpers.CreateSimpleHandle(0).Split(0.2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Folds_ThatWouldLeaveASideEmpty_Throw(int count)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => TestHelpers.CreateSimpleHandle(3).Folds(count));
        Assert.Contains("at least 2 and at most the number of rows, which is 3", error.Message);
        Assert.Equal(3, TestHelpers.CreateSimpleHandle(3).Folds(3).Count);
    }
}
