namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;

/// <summary>A step names the columns it computes. The others are shared, and the results do not depend on how they are read.</summary>
public class ColumnsDataHandleTests
{
    private const int Rows = 5000; // enough for several blocks

    private static readonly int[] Ids = [.. Enumerable.Range(0, Rows)];
    private static readonly string[] Texts = [.. Ids.Select(i => $"t{i}")];
    private static InMemoryDataHandle Table() => InMemoryDataHandle.FromColumns(("Id", Ids), ("Text", Texts));

    /// <summary>The input has to be read once for all, and only as far as asked.</summary>
    private sealed class Watched(IDataHandle rows)
    {
        public List<string[]> Asked { get; } = [];

        public IDataHandle Data => new CursorDataHandle(rows.Schema, columns =>
        {
            string[] names = [.. columns];
            Asked.Add(names);
            return rows.GetCursor(names);
        }, rows.RowCount);
    }

    private static ColumnsDataHandle Add<T>(IDataHandle input, string name, string read, Func<IRow, T> compute)
        => new(input, OutputColumn.AddTo(input.Schema, new Column(name, FieldType.Scalar<T>())), ComputedColumns.One(name, read, compute));

    private static ColumnsDataHandle Twice(IDataHandle input) => Add(input, "Twice", "Id", row => row.GetValue<int>("Id") * 2);

    [Fact]
    public void ColumnsThatAStepDoesNotChange_AreShared()
    {
        var twice = Twice(Table()).Materialize();
        var renamed = new ColumnRenameTransform("Text", "Words").Apply(twice);
        var copied = new ColumnCopyTransform("Id", "Same").Apply(renamed);
        var kept = (InMemoryDataHandle)ColumnSelectTransform.Drop("Twice").Apply(copied).Materialize();

        Assert.Same(Texts, kept.Column("Words"));
        Assert.Same(Ids, kept.Column("Id"));
        Assert.Same(Ids, kept.Column("Same"));
        Assert.Equal(["Id", "Words", "Same"], kept.Schema.Columns.Select(c => c.Name));
    }

    [Fact]
    public void AllAtOnce_GivesWhatRowByRowGives()
    {
        var steps = Add(Twice(Table()), "Half", "Twice", row => row.GetValue<int>("Twice") / 4.0);

        var expected = Ids.Select(i => i * 2 / 4.0);
        Assert.Equal(expected, Half(steps));
        Assert.Equal(expected, Half(steps.Materialize()));
        Assert.IsType<double[]>(((InMemoryDataHandle)steps.Materialize()).Column("Half"));

        static List<double> Half(IDataHandle data)
        {
            var values = new List<double>();
            using var cursor = data.GetCursor(["Half"]);
            while (cursor.MoveNext())
                values.Add(cursor.Current.GetValue<double>("Half"));
            return values;
        }
    }

    [Fact]
    public void AColumnCanBeReplacedByOneThatIsComputedFromIt()
    {
        var data = Add(Add(Table(), "Id", "Id", row => row.GetValue<int>("Id") + 1), "Id", "Id", row => row.GetValue<int>("Id") * 10);

        Assert.Equal(Ids.Select(i => (i + 1) * 10), (int[])((InMemoryDataHandle)data.Materialize()).Column("Id"));
        Assert.Equal(Ids.Select(i => (i + 1) * 10), TestHelpers.CollectIntColumn(data, "Id"));
        Assert.Equal(0, Ids[0]); // the caller's own array is not written to
    }

    [Fact]
    public void OnlyWhatIsAskedFor_IsReadAndComputed()
    {
        var watched = new Watched(Table());
        int computed = 0;
        var data = Add(watched.Data, "New", "Id", row => { Interlocked.Increment(ref computed); return row.GetValue<int>("Id"); });

        using (var cursor = data.GetCursor(["Text"]))
        {
            Assert.True(cursor.MoveNext());
            Assert.Equal("t0", cursor.Current.GetValue<string>("Text"));
        }
        Assert.Equal(["Text"], watched.Asked.Single());
        Assert.Equal(0, computed);

        using (var cursor = data.GetCursor(["New"]))
            Assert.True(cursor.MoveNext());
        Assert.Equal(["Id"], watched.Asked[1]);
        Assert.Equal(1, computed); // and no row is computed before it is asked for
    }

    [Fact]
    public void SeveralSteps_ReadTheirSourceOnce()
    {
        var watched = new Watched(Table());
        var data = Add(Twice(watched.Data), "Four", "Twice", row => row.GetValue<int>("Twice") * 2).Materialize();

        Assert.Single(watched.Asked);
        Assert.Equal(Rows, data.RowCount);
    }

    [Fact]
    public void SeveralColumnsFromOneValue_AreComputedTogether()
    {
        int computed = 0;
        var schema = new Schema([.. Table().Schema.Columns, new Column("Sum", FieldType.Scalar<long>()), new Column("Even", FieldType.Scalar<bool>())]);
        var data = new ColumnsDataHandle(Table(), schema, new ComputedColumns<long>(["Id"], () => row =>
            {
                Interlocked.Increment(ref computed);
                return row.GetValue<int>("Id") + 1L;
            })
            .Give("Sum", sum => sum)
            .Give("Even", sum => sum % 2 == 0)
            .Give("NotInTheSchema", sum => sum)).Materialize();

        Assert.Equal(Rows, computed);
        Assert.Equal(Ids.Select(i => i + 1L), (long[])((InMemoryDataHandle)data).Column("Sum"));
        Assert.Equal(Ids.Select(i => i % 2 == 1), (bool[])((InMemoryDataHandle)data).Column("Even"));
        Assert.Equal(["Id", "Text", "Sum", "Even"], data.Schema.Columns.Select(c => c.Name));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(700)]
    public void IfSeveralRowsFail_TheFirstIsReported(int first)
    {
        var data = Add(Table(), "New", "Id", row => row.GetValue<int>("Id") is var id && id >= first
            ? throw new InvalidOperationException($"row {id}")
            : id);

        for (int again = 0; again < 20; again++)
            Assert.Equal($"row {first}", Assert.Throws<InvalidOperationException>(() => data.Materialize()).Message);
    }

    [Fact]
    public void TheFirstRow_IsDoneBeforeAllOthers()
    {
        var data = new ColumnsDataHandle(Table(),
            OutputColumn.AddTo(Table().Schema, new Column("First", FieldType.Scalar<int>())),
            new ComputedColumns<int>(["Id"], () =>
            {
                int? first = null;
                return row => first ??= row.GetValue<int>("Id");
            }).Give("First", value => value));

        Assert.All((int[])((InMemoryDataHandle)data.Materialize()).Column("First"), value => Assert.Equal(0, value));
    }

    [Fact]
    public void EveryRow_CanBeCancelled()
    {
        int rows = 0;
        Assert.Throws<OperationCanceledException>(() => Materializer.Read(Twice(Table()), () =>
        {
            if (Interlocked.Increment(ref rows) > 100)
                throw new OperationCanceledException();
        }));
        Assert.InRange(rows, 101, Rows / 2);
    }

    [Fact]
    public void AValueThatIsReadLate_IsPassedOnAndNotRead()
    {
        LateValue[] photos = [new Unreadable(), new Unreadable()];
        var schema = new Schema([new Column("Id", FieldType.Scalar<int>()), new Column("Photo", new FieldType(typeof(float[])))]);
        var table = new InMemoryDataHandle(schema, new() { ["Id"] = new[] { 1, 2 }, ["Photo"] = photos });

        Assert.Same(photos, ((InMemoryDataHandle)Twice(table).Materialize()).Column("Photo"));
        using var cursor = Twice(table).GetCursor(["Photo", "Twice"]);
        Assert.True(cursor.MoveNext());
        Assert.Same(photos[0], LateValue.Of(cursor.Current, "Photo"));
    }

    private sealed class Unreadable : LateValue
    {
        public override object Read() => throw new InvalidOperationException("It was read.");
    }

    [Fact]
    public void RowsStay_WhenNoColumnIsLeft()
    {
        Assert.Equal(Rows, ColumnSelectTransform.Drop("Id", "Text").Apply(Table()).Materialize().RowCount);
        Assert.Equal(0, Twice(InMemoryDataHandle.FromColumns(("Id", Array.Empty<int>()))).Materialize().RowCount);
    }

    [Fact]
    public void ARow_StaysAsItIs_AndHasNoColumnThatWasLeftOut()
    {
        using var cursor = ColumnSelectTransform.Keep("Twice").Apply(Twice(Table())).GetCursor(["Twice"]);
        Assert.True(cursor.MoveNext());
        Assert.True(cursor.MoveNext());
        var row = cursor.Current;
        Assert.True(cursor.MoveNext());

        Assert.Equal(2, row.GetValue<int>("Twice"));
        Assert.False(row.TryGetValue<int>("Id", out _));
        Assert.Throws<KeyNotFoundException>(() => row.GetValue<int>("Id"));
    }

    // ── A cursor over data in memory computes some rows ahead ──

    [Fact]
    public void ACursor_ComputesOnlyAFewRowsAhead()
    {
        int computed = 0;
        var data = Add(Table(), "New", "Id", row => { Interlocked.Increment(ref computed); return row.GetValue<int>("Id"); });
        using var cursor = data.GetCursor(["New"]);
        for (int read = 1; read <= Rows; read++)
        {
            Assert.True(cursor.MoveNext());
            Assert.Equal(read - 1, cursor.Current.GetValue<int>("New"));
            Assert.InRange(computed, read, Math.Max(64, read * 5 / 4 + 64));
        }
        Assert.False(cursor.MoveNext());
        Assert.Equal(Rows, computed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(700)]
    public void ACursor_GivesTheRowsBeforeTheOneThatFails(int wrong)
    {
        var data = Add(Twice(Table()), "New", "Twice", row => row.GetValue<int>("Twice") is var twice && twice >= 2 * wrong
            ? throw new InvalidOperationException($"row {twice / 2}")
            : twice);
        using var cursor = data.GetCursor(["New"]);
        for (int row = 0; row < wrong; row++)
        {
            Assert.True(cursor.MoveNext());
            Assert.Equal(2 * row, cursor.Current.GetValue<int>("New"));
        }
        Assert.Equal($"row {wrong}", Assert.Throws<InvalidOperationException>(() => cursor.MoveNext()).Message);
    }

    [Fact]
    public void WhatTheFirstRowSays_HoldsForTheWholePass_AndNotForTheNext()
    {
        int starts = 0;
        var data = new ColumnsDataHandle(Table(),
            OutputColumn.AddTo(Table().Schema, new Column("First", FieldType.Scalar<int>())),
            new ComputedColumns<int>(["Id"], () =>
            {
                starts++;
                int? first = null;
                return row => first ??= row.GetValue<int>("Id");
            }).Give("First", value => value));

        Assert.All(TestHelpers.CollectIntColumn(data, "First"), value => Assert.Equal(0, value));
        Assert.All(TestHelpers.CollectIntColumn(data, "First"), value => Assert.Equal(0, value));
        Assert.Equal(2, starts);
    }

    [Fact]
    public void ARowFromACursor_CanBeKept_AndHasAllThatWasAskedFor()
    {
        var rows = new List<IRow>();
        using var cursor = Twice(Table()).GetCursor(["Twice", "Text", "Unknown"]);
        while (cursor.MoveNext())
            rows.Add(cursor.Current);

        Assert.Equal(Ids.Select(i => 2 * i), rows.Select(r => r.GetValue<int>("Twice")));
        Assert.Equal(Texts, rows.Select(r => r.GetValue<string>("Text")));
        Assert.Throws<KeyNotFoundException>(() => rows[0].GetValue<int>("Unknown"));
    }
}
