using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

public class SplitByTests
{
    private static InMemoryDataHandle Data(params (string Name, Array Values)[] columns)
    {
        var all = columns.Prepend(("Id", Enumerable.Range(0, columns[0].Values.Length).ToArray())).ToArray();
        return InMemoryDataHandle.FromColumns(all);
    }

    /// <summary>One group per entry, of that many rows.</summary>
    private static InMemoryDataHandle Grouped(params int[] sizes)
        => Data(("Customer", sizes.SelectMany((size, i) => Enumerable.Repeat($"c{i}", size)).ToArray()));

    private static List<int> Ids(IDataHandle data) => TestHelpers.CollectIntColumn(data, "Id");

    private static List<T> Column<T>(IDataHandle data, string name)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([name]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(name));
        return values;
    }

    private static void AssertEveryRowOnce(IDataHandle data, IDataHandle train, IDataHandle test)
        => Assert.Equal(Ids(data), Ids(train).Concat(Ids(test)).Order());

    // ── Group ──

    [Fact]
    public void Group_IsOnOneSideOnly_AndTheTestIsNearItsSize()
    {
        var data = Grouped([.. Enumerable.Range(0, 60).Select(i => 1 + i % 7)]);
        for (int seed = 0; seed < 20; seed++)
        {
            var (train, test) = data.Split(0.2, SplitBy.Group("Customer"), seed);
            Assert.Empty(Column<string>(train, "Customer").Intersect(Column<string>(test, "Customer")));
            AssertEveryRowOnce(data, train, test);
            Assert.InRange(test.RowCount!.Value, data.RowCount!.Value / 5 - 3, data.RowCount!.Value / 5 + 3);
            Assert.Equal(Ids(train).Order(), Ids(train));
        }
    }

    [Fact]
    public void Group_MuchLargerThanTheTest_IsTrainedOn()
    {
        var data = Grouped(90, 4, 3, 3);
        for (int seed = 0; seed < 10; seed++)
        {
            var (_, test) = data.Split(0.1, SplitBy.Group("Customer"), seed);
            Assert.DoesNotContain("c0", Column<string>(test, "Customer"));
            Assert.InRange(test.RowCount!.Value, 6, 10);
        }
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0.5)]
    [InlineData(0.99)]
    public void Group_BothSidesGetAGroup(double fraction)
    {
        var (train, test) = Grouped(50, 50).Split(fraction, SplitBy.Group("Customer"), seed: 1);
        Assert.Equal(50, train.RowCount);
        Assert.Equal(50, test.RowCount);
    }

    [Fact]
    public void Group_OneGroup_Throws_UnlessASideIsMeantToBeEmpty()
    {
        var data = Grouped(10);
        Assert.Equal(0, data.Split(0, SplitBy.Group("Customer")).Test.RowCount);
        Assert.Equal(0, data.Split(1, SplitBy.Group("Customer")).Train.RowCount);
        var error = Assert.Throws<InvalidOperationException>(() => data.Split(0.2, SplitBy.Group("Customer")));
        Assert.Contains("'Customer' holds one group", error.Message);
    }

    [Fact]
    public void GroupFolds_KeepGroupsWhole_AndSpreadUnevenOnes()
    {
        var data = Grouped(40, 30, 10, 10, 5, 5, 4, 3, 2, 1);
        var folds = data.Folds(3, SplitBy.Group("Customer"), seed: 1);

        Assert.All(folds, f => Assert.Empty(Column<string>(f.Train, "Customer").Intersect(Column<string>(f.Test, "Customer"))));
        Assert.All(folds, f => AssertEveryRowOnce(data, f.Train, f.Test));
        Assert.Equal(Ids(data), folds.SelectMany(f => Ids(f.Test)).Order());
        Assert.Equal([35L, 35L, 40L], folds.Select(f => f.Test.RowCount!.Value).Order());
    }

    [Fact]
    public void GroupFolds_WithFewerGroupsThanFolds_Throw()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => Grouped(5, 5, 5).Folds(5, SplitBy.Group("Customer")));
        Assert.Contains("at most the number of groups in 'Customer', which is 3", error.Message);
        Assert.Equal(3, Grouped(5, 5, 5).Folds(3, SplitBy.Group("Customer")).Count);
    }

    public static TheoryData<Array> Keys => new()
    {
        new[] { "a", "a", "b", "b", "c", "c" },
        new[] { 1, 1, 2, 2, 3, 3 },
        new[] { 1L, 1L, 2L, 2L, long.MaxValue, long.MaxValue },
        new[] { 0.5f, 0.5f, 1.5f, 1.5f, -1f, -1f },
        new[] { new DateTime(2026, 1, 1), new(2026, 1, 1), new(2026, 1, 2), new(2026, 1, 2), new(2026, 1, 3), new(2026, 1, 3) }
    };

    [Theory]
    [MemberData(nameof(Keys))]
    public void Group_TakesKeysOfManyTypes(Array keys)
    {
        var folds = Data(("Key", keys)).Folds(3, SplitBy.Group("Key"), seed: 1);
        Assert.All(folds, f =>
        {
            var test = Ids(f.Test);
            Assert.Equal(2, test.Count);
            Assert.Equal(test[0] + 1, test[1]);
        });
    }

    public static TheoryData<string, Array> Missing => new()
    {
        { "Group", new[] { "a", null, "b" } },
        { "Group", new[] { "a", " ", "b" } },
        { "Label", new[] { 1f, float.NaN, 0f } },
        { "Label", new bool?[] { true, null, false } },
        { "Time", new[] { 1.0, double.NaN, 3.0 } },
        { "Time", new DateTime?[] { DateTime.MinValue, null, DateTime.MaxValue } }
    };

    [Theory]
    [MemberData(nameof(Missing))]
    public void AMissingValue_IsAnErrorThatNamesTheRow(string kind, Array values)
    {
        var by = kind == "Group" ? SplitBy.Group("X") : kind == "Label" ? SplitBy.Label("X") : SplitBy.Time("X");
        var data = Data(("X", values));
        Assert.Contains("Row 1 of the column 'X' has no value", Assert.Throws<InvalidOperationException>(() => data.Split(0.5, by)).Message);
        Assert.Throws<InvalidOperationException>(() => data.Folds(2, by));
    }

    [Fact]
    public void AWrongColumn_SaysWhatToDo()
    {
        var data = Data(("Features", new[] { new float[] { 1 }, [2] }), ("When", new[] { "2026-01-01", "2026-01-02" }));
        Assert.Contains("There is no column 'Nope'", Assert.Throws<InvalidOperationException>(() => data.Split(0.5, SplitBy.Group("Nope"))).Message);
        Assert.Contains("single value", Assert.Throws<InvalidOperationException>(() => data.Split(0.5, SplitBy.Group("Features"))).Message);
        Assert.Contains("no order in time", Assert.Throws<InvalidOperationException>(() => data.Split(0.5, SplitBy.Time("When"))).Message);
        var mixed = Data(("X", new object[] { 1, 2L }));
        Assert.Contains("both Int32 and Int64", Assert.Throws<InvalidOperationException>(() => mixed.Split(0.5, SplitBy.Time("X"))).Message);
    }

    // ── Label ──

    [Theory]
    [InlineData(0.2)]
    [InlineData(0.33)]
    [InlineData(0.5)]
    public void Label_BothSidesGetTheirShareWithinOneRow(double fraction)
    {
        var labels = Enumerable.Repeat("a", 71).Concat(Enumerable.Repeat("b", 17)).Concat(Enumerable.Repeat("c", 5)).Append("d").ToArray();
        var data = Data(("Answer", labels));
        for (int seed = 0; seed < 20; seed++)
        {
            var (train, test) = data.Split(fraction, SplitBy.Label("Answer"), seed);
            AssertEveryRowOnce(data, train, test);
            Assert.Equal((long)(labels.Length * fraction), test.RowCount);
            foreach (var answer in labels.Distinct())
                Assert.InRange(Column<string>(test, "Answer").Count(a => a == answer) - labels.Count(a => a == answer) * fraction, -1, 1);
            Assert.Contains("d", Column<string>(train, "Answer"));
        }
    }

    [Fact]
    public void LabelFolds_AreEvenInEveryAnswer_AndAllRows()
    {
        var labels = Enumerable.Range(0, 103).Select(i => i == 0 ? 2 : i % 3 == 0 ? 1 : 0).ToArray();
        var data = Data(("Answer", labels));
        var folds = data.Folds(5, SplitBy.Label("Answer"), seed: 1);

        Assert.Equal(Ids(data), folds.SelectMany(f => Ids(f.Test)).Order());
        foreach (int answer in new[] { 0, 1, 2 })
        {
            var counts = folds.Select(f => Column<int>(f.Test, "Answer").Count(a => a == answer)).ToList();
            Assert.InRange(counts.Max() - counts.Min(), 0, 1);
        }
        Assert.InRange(folds.Max(f => f.Test.RowCount!.Value) - folds.Min(f => f.Test.RowCount!.Value), 0, 1);
    }

    // ── Time ──

    [Fact]
    public void Time_TheLatestRowsAreTheTest_AndRowsOfOneTimeStayTogether()
    {
        // Out of order, with ties: days 1..10, several rows each.
        var days = Enumerable.Range(0, 97).Select(i => new DateOnly(2026, 1, 1).AddDays(i * 7 % 10)).ToArray();
        var data = Data(("Date", days));
        var (train, test) = data.Split(0.2, SplitBy.Time("Date"), seed: 1);

        AssertEveryRowOnce(data, train, test);
        Assert.True(Column<DateOnly>(train, "Date").Max() < Column<DateOnly>(test, "Date").Min());
        Assert.InRange(test.RowCount!.Value, 15, 25);
        Assert.Equal(Ids(test), Ids(data.Split(0.2, SplitBy.Time("Date"), seed: 2).Test));
    }

    [Fact]
    public void TimeFolds_NeverLearnFromTheFuture()
    {
        var times = Enumerable.Range(0, 100).Select(i => (long)((99 - i) / 3)).ToArray();
        var folds = Data(("At", times)).Folds(4, SplitBy.Time("At"));

        Assert.Equal(4, folds.Count);
        Assert.All(folds, f => Assert.True(Column<long>(f.Train, "At").Max() < Column<long>(f.Test, "At").Min()));
        Assert.All(folds, f => Assert.InRange(f.Test.RowCount!.Value, 17, 23));
        for (int i = 1; i < folds.Count; i++)
            Assert.Equal(Ids(folds[i - 1].Train).Concat(Ids(folds[i - 1].Test)).Order(), Ids(folds[i].Train));
    }

    [Fact]
    public void Time_WithUnevenTimes_GivesEveryFoldRows()
    {
        var times = Enumerable.Repeat(1, 100).Concat([2, 3, 4]).ToArray();
        var folds = Data(("At", times)).Folds(3, SplitBy.Time("At"));
        Assert.All(folds, f => Assert.True(f.Train.RowCount > 0 && f.Test.RowCount > 0));
    }

    [Fact]
    public void Time_WithTooFewTimes_Throws()
    {
        var one = Data(("At", new[] { 1, 1, 1 }));
        Assert.Contains("holds one time", Assert.Throws<InvalidOperationException>(() => one.Split(0.5, SplitBy.Time("At"))).Message);
        var three = Data(("At", new[] { 1, 2, 3, 3 }));
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => three.Folds(3, SplitBy.Time("At")));
        Assert.Contains("less than the number of different times in 'At', which is 3", error.Message);
        Assert.Equal(2, three.Folds(2, SplitBy.Time("At")).Count);
    }

    // ── All kinds ──

    [Fact]
    public void TheSameSeed_GivesTheSameSplit()
    {
        var data = Data(
            ("Customer", Enumerable.Range(0, 200).Select(i => $"c{i / 4}").ToArray()),
            ("Answer", Enumerable.Range(0, 200).Select(i => i % 3).ToArray()));
        foreach (var by in new[] { SplitBy.Group("Customer"), SplitBy.Label("Answer") })
        {
            Assert.Equal(Ids(data.Split(0.2, by, 5).Test), Ids(data.Split(0.2, by, 5).Test));
            Assert.NotEqual(Ids(data.Split(0.2, by, 5).Test), Ids(data.Split(0.2, by, 6).Test));
            Assert.Equal(Ids(data.Folds(5, by, 5)[0].Test), Ids(data.Folds(5, by, 5)[0].Test));
            Assert.NotEqual(Ids(data.Folds(5, by, 5)[0].Test), Ids(data.Folds(5, by, 6)[0].Test));
        }
    }

    // ── The groups of a learner ──

    private sealed class Grouping(params string[] columns) : ILearner, IHasGroups
    {
        public IReadOnlyList<string> GroupColumns => columns;
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input, CancellationToken ct = default) => throw new NotSupportedException();
        public IObservable<ProgressEvent> Progress => throw new NotSupportedException();
    }

    /// <summary>Three searches of each of 20 customers, one day each.</summary>
    private static InMemoryDataHandle Searches() => Data(
        ("Query", Enumerable.Range(0, 240).Select(i => i / 4).ToArray()),
        ("Customer", Enumerable.Range(0, 240).Select(i => $"c{i / 12}").ToArray()),
        ("Day", Enumerable.Range(0, 240).Select(i => i / 4).ToArray()),
        ("Row", Enumerable.Range(0, 240).ToArray()),
        ("Half", Enumerable.Range(0, 240).Select(i => i % 2).ToArray()));

    private static void AssertApart(IEnumerable<(IDataHandle Train, IDataHandle Test)> folds)
        => Assert.All(folds, f => Assert.Empty(Column<int>(f.Train, "Query").Intersect(Column<int>(f.Test, "Query"))));

    [Fact]
    public void FoldsFor_SplitsByTheGroupsOfTheLearner()
    {
        var data = Searches();
        var ranker = new Grouping("Query");
        AssertApart(data.FoldsFor(ranker, 5, seed: 1));
        Assert.Equal(
            data.Folds(5, SplitBy.Group("Query"), 1).Select(f => Ids(f.Test)),
            data.FoldsFor(ranker, 5, seed: 1).Select(f => Ids(f.Test)));
        // A learner without groups splits as Folds does.
        Assert.Equal(
            data.Folds(5, seed: 1).Select(f => Ids(f.Test)),
            data.FoldsFor(new Grouping(), 5, seed: 1).Select(f => Ids(f.Test)));
    }

    [Fact]
    public void FoldsFor_TakesASplitThatKeepsTheGroupsWhole()
    {
        var data = Searches();
        AssertApart(data.FoldsFor(new Grouping("Query"), 5, SplitBy.Group("Customer"), 1));
        AssertApart(data.FoldsFor(new Grouping("Query"), 5, SplitBy.Time("Day"), 1));
        Assert.All(data.FoldsFor(new Grouping("Query"), 5, SplitBy.Group("Customer"), 1),
            f => Assert.Empty(Column<string>(f.Train, "Customer").Intersect(Column<string>(f.Test, "Customer"))));
    }

    [Theory]
    [InlineData("Group", "Row")]
    [InlineData("Group", "Half")]
    [InlineData("Label", "Half")]
    [InlineData("Time", "Row")]
    public void FoldsFor_RefusesASplitThatWouldLeak(string kind, string column)
    {
        var by = kind == "Group" ? SplitBy.Group(column) : kind == "Label" ? SplitBy.Label(column) : SplitBy.Time(column);
        // Six folds cut time at rows 34, 69 and so on, where searches of 3 rows do not end.
        var data = Data(
            ("Query", Enumerable.Range(0, 240).Select(i => i / 3).ToArray()),
            ("Row", Enumerable.Range(0, 240).ToArray()),
            ("Half", Enumerable.Range(0, 240).Select(i => i % 2).ToArray()));
        var error = Assert.Throws<InvalidOperationException>(() => data.FoldsFor(new Grouping("Query"), 6, by, 1));
        Assert.Contains("'Query'", error.Message);
        Assert.Contains("Leave SplitBy out", error.Message);
    }

    [Fact]
    public void FoldsFor_WithoutTheColumn_OrWithTwoDifferentOnes_SaysWhatToDo()
    {
        var data = Searches();
        Assert.Contains("apply that step to the data first",
            Assert.Throws<InvalidOperationException>(() => data.FoldsFor(new Grouping("Nope"))).Message);
        var two = new Grouping("Query", "Day");
        Assert.Contains("Pass SplitBy.Group", Assert.Throws<InvalidOperationException>(() => data.FoldsFor(two)).Message);
        AssertApart(data.FoldsFor(two, 5, SplitBy.Group("Customer"), 1));
    }

    [Fact]
    public void Pipelines_PassTheGroupsOn_ByTheirNamesInTheData()
    {
        ILearner renamed = new ColumnRenameTransform("Query", "Search")
            | (new ColumnCopyTransform("Search", "GroupId") | (ILearner)new Grouping("GroupId"));
        ILearner longer = renamed | new ColumnCopyTransform("Customer", "Other");

        Assert.Equal(["Query"], ((IHasGroups)longer).GroupColumns);
        AssertApart(Searches().FoldsFor(longer, 5, seed: 1));
        Assert.Empty(((IHasGroups)(new ColumnCopyTransform("A", "B") | (ILearner)new Grouping())).GroupColumns);
    }

    // ── Duplicates ──

    [Fact]
    public void RowsAlsoIn_FindsExactlyEqualRows()
    {
        var train = InMemoryDataHandle.FromColumns(
            ("Text", new[] { "a", "b", "c" }), ("X", new[] { new[] { 1f, float.NaN }, [2f], [3f] }), ("N", new[] { 1, 2, 3 }));
        var test = InMemoryDataHandle.FromColumns(
            ("Text", new[] { "a", "b", "B" }), ("X", new[] { new[] { 1f, float.NaN }, [2.5f], [3f] }), ("N", new[] { 9, 2, 3 }));

        Assert.Equal(["a", "b"], Column<string>(test.RowsAlsoIn(train, "Text"), "Text"));
        Assert.Equal(["a", "B"], Column<string>(test.RowsAlsoIn(train, "X"), "Text"));
        Assert.Equal(["b"], Column<string>(test.RowsAlsoIn(train, "Text", "N"), "Text"));
        Assert.Equal(0, test.RowsAlsoIn(train).RowCount);
        Assert.Equal(3, train.RowsAlsoIn(train).RowCount);
    }

    [Fact]
    public void WithoutDuplicates_KeepsTheFirstOfEqualRows()
    {
        var data = Data(("Text", new[] { "a", "b", "a", null, null }), ("X", new[] { new[] { 1f }, [2f], [1f], [4f], [4f] }));
        Assert.Equal([0, 1, 3], Ids(data.WithoutDuplicates("Text", "X")));
        Assert.Equal(5, data.WithoutDuplicates().RowCount);
    }

    [Fact]
    public void Duplicates_WithAWrongColumnOrType_Throw()
    {
        var ints = Data(("N", new[] { 1 }));
        var longs = Data(("N", new[] { 1L }));
        Assert.Contains("There is no column 'Nope'", Assert.Throws<InvalidOperationException>(() => ints.WithoutDuplicates("Nope")).Message);
        Assert.Contains("same type", Assert.Throws<InvalidOperationException>(() => ints.RowsAlsoIn(longs, "N")).Message);
    }
}
