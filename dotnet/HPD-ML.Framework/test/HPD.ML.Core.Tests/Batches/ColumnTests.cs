using HPD.ML.Abstractions;
using static HPD.ML.Core.Tests.Batches.Make;

namespace HPD.ML.Core.Tests.Batches;

public class ColumnTests
{
    [Fact]
    public void Validity_bits_are_in_arrow_order_and_zero_is_under_a_missing_value()
    {
        using var pool = Pool();
        using var column = Numbers<int>(pool, 1, null, 3, 4, 5, 6, 7, 8, null, 10);
        Assert.Equal([0b11111101, 0b10], column.Validity.Bits[..2].ToArray());
        Assert.Equal(2, column.Validity.CountMissing());
        Assert.Equal([1, 0, 3, 4, 5, 6, 7, 8, 0, 10], column.Column<int>().Values.ToArray());

        using var slice = column.Slice(7, 3);
        Assert.Equal([true, false, true], Present(slice.Validity));
        Assert.Equal(1, slice.Validity.CountMissing());
    }

    [Fact]
    public void Memory_returns_when_the_last_hold_goes_and_is_filled()
    {
        using var pool = Pool();
        var batch = Batch(("x", Numbers<int>(pool, 1, 2, 3)), ("t", Text(pool, "a text too long to be inline", "b", null)));
        var slice = batch.Slice(1, 2);
        var again = batch.Retain();
        var old = batch["x"].Column<int>().Values;
        long used = pool.Used;

        batch.Dispose();
        batch.Dispose();
        again.Dispose();
        Assert.Equal(used, pool.Used);
        Assert.Equal([2, 3], slice.Column<int>("x").Values.ToArray());
        Assert.Equal("b", slice["t"].Text().GetString(0));
        Assert.Equal(1, old[0]);

        slice.Dispose();
        Assert.Equal(0, pool.Used);
        Assert.Equal(unchecked((int)0xDDDDDDDD), old[0]);
        Assert.Throws<ObjectDisposedException>(() => batch["x"]);
        Assert.Throws<ObjectDisposedException>(() => slice.Slice(0, 1));
    }

    [Fact]
    public void Memory_is_aligned_to_64_bytes()
    {
        using var pool = Pool();
        using var column = Numbers<byte>(pool, 1, 2, 3);
        unsafe
        {
            fixed (byte* first = column.Column<byte>().Values)
                Assert.Equal(0, (long)first % 64);
        }
    }

    [Fact]
    public void The_budget_refuses_what_does_not_fit_and_reservations_share_it()
    {
        using var pool = Pool(1024);
        using (var reservation = pool.Reserve(900))
        {
            var error = Assert.Throws<MemoryBudgetException>(() => Numbers<int>(pool, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33));
            Assert.Contains("budget", error.Message);
            Assert.False(reservation.TryGrow(200));
        }
        Assert.Equal(0, pool.Used);
        using var now = Numbers<int>(pool, 1);
        Assert.Equal(64, pool.Used);
    }

    [Fact]
    public void Text_short_and_long_is_read_back()
    {
        using var pool = Pool();
        string?[] given = ["", null, "twelve bytes", "thirteen byte", new string('é', 500), "z"];
        using var column = Text(pool, given);
        Assert.Equal<IEnumerable<string?>>(given, Strings(column.Text()));
        Assert.Throws<InvalidOperationException>(() => column.Text().Codes.ToArray());
        Assert.Throws<InvalidOperationException>(() => column.Column<int>());
    }

    [Fact]
    public void Invalid_utf8_is_refused_unless_replacing_is_asked_for()
    {
        using var pool = Pool();
        using var strict = new TextBuilder(pool: pool);
        Assert.Throws<InvalidDataException>(() => strict.Append([0x61, 0xFF]));
        using var lenient = new TextBuilder(replaceInvalid: true, pool: pool);
        lenient.Append([0x61, 0xFF]);
        using var column = lenient.Finish();
        Assert.Equal("a\uFFFD", column.Text().GetString(0));
        using var bytes = new TextBuilder(DataType.Bytes, pool: pool);
        bytes.Append([0xFF]);
        using var raw = bytes.Finish();
        Assert.Equal([0xFF], raw.Text()[0].ToArray());
    }

    [Fact]
    public void One_accessor_reads_plain_dictionary_and_categorical_text()
    {
        using var pool = Pool();
        using var dictionary = ColumnData.Dictionary(Numbers<int>(pool, 1, 0, null, 1), Text(pool, "Boston", "a long name of a city"));
        using var categorical = ColumnData.Categorical(Numbers<int>(pool, 1, 0, null, 1), new CategoryMap("Boston", "a long name of a city"));
        string?[] expected = ["a long name of a city", "Boston", null, "a long name of a city"];
        Assert.Equal<IEnumerable<string?>>(expected, Strings(dictionary.Text()));
        Assert.Equal<IEnumerable<string?>>(expected, Strings(categorical.Text()));
        Assert.True(dictionary.Text().IsDictionary);
        Assert.Equal(2, categorical.Text().DictionaryCount);
        Assert.Equal("Boston", categorical.Categorical()[1]);
        Assert.Throws<ArgumentException>(() => ColumnData.Categorical(Numbers<int>(pool, 2), new CategoryMap("a")));
    }

    [Fact]
    public void A_vector_is_one_block_with_validity_for_rows_and_elements()
    {
        using var pool = Pool();
        using var writer = new ColumnWriter<float>(DataType.Vector(DataType.Float32, 3), pool: pool);
        writer.Append([1, 2, 3]);
        writer.AppendMissingRow();
        writer.Append(7);
        writer.AppendMissing();
        writer.Append(9);
        using var column = writer.Finish();

        var view = column.Column<float>();
        Assert.Equal([1, 2, 3, 0, 0, 0, 7, 0, 9], view.Values.ToArray());
        Assert.Equal([true, false, true], Present(view.Validity));
        Assert.Equal([true, true, true, false, false, false, true, false, true], Present(view.ElementValidity));
        Assert.Equal([3, 3], view.Tensor.Lengths.ToArray().Select(n => (int)n));
        Assert.Equal(9, view.Tensor[2, 2]);

        using var slice = column.Slice(2, 1);
        Assert.Equal([7, 0, 9], slice.Column<float>().Values.ToArray());
        Assert.Equal([true, false, true], Present(slice.Column<float>().ElementValidity));

        writer.Append(1);
        Assert.Throws<InvalidOperationException>(() => writer.Finish());
    }

    [Fact]
    public void Sparse_rows_keep_their_indices_through_slice_and_gather()
    {
        using var pool = Pool();
        using var builder = new SparseBuilder<float>(100, pool);
        builder.Append([1, 50], [2f, 3f]);
        builder.AppendMissing();
        builder.Append([], []);
        builder.Append([7, 99], [4f, 5f], missing: [1]);
        Assert.Throws<ArgumentException>(() => builder.Append([3, 3], [1f, 1f]));
        Assert.Throws<ArgumentException>(() => builder.Append([100], [1f]));
        using var column = builder.Finish();

        using var slice = column.Slice(1, 3);
        var sparse = slice.Sparse<float>();
        Assert.Equal(100, sparse.Size);
        Assert.Equal([7, 99], sparse[2].Indices.ToArray());
        Assert.Equal([4f, 0f], sparse[2].Values.ToArray());
        Assert.Equal([true, false], Present(sparse[2].Validity));
        Assert.Throws<InvalidOperationException>(() => column.Column<float>());

        using var gathered = column.Gather([3, -1, 0], pool);
        var picked = gathered.Sparse<float>();
        Assert.Equal([0, 2, 2, 4], picked.Offsets.ToArray());
        Assert.Equal([7, 99, 1, 50], picked.Indices.ToArray());
        Assert.Equal([true, false], Present(picked[0].Validity));
        Assert.Equal([true, false, true], Present(picked.Validity));
    }

    [Fact]
    public void Lists_maps_and_structs_gather_with_their_children()
    {
        using var pool = Pool();
        using var lists = Lists(pool, [1, 2], null, [], [3]);
        using var gathered = lists.Gather([3, -1, 0, 1], pool);
        var view = gathered.List();
        Assert.Equal([0, 1, 1, 3, 3], view.Offsets.ToArray());
        Assert.Equal([3, 1, 2], view.Child.Column<int>().Values.ToArray());
        Assert.Equal([true, false, true, false], Present(view.Validity));

        using var structs = ColumnData.Struct([("n", Numbers<int>(pool, 1, 2, 3)), ("s", Text(pool, "a", "b", "c"))], missing: [1], pool: pool);
        using var slice = structs.Slice(1, 2);
        Assert.Equal([2, 3], slice.Struct()["n"].Column<int>().Values.ToArray());
        Assert.Equal([false, true], Present(slice.Validity));
        using var back = structs.Gather([2, -1], pool);
        Assert.Equal<IEnumerable<string?>>(["c", null], Strings(back.Struct()["s"].Text()));

        var entries = ColumnData.Struct([("key", Text(pool, "k")), ("value", Numbers<int>(pool, 5))], pool: pool);
        using var maps = new ListBuilder(pool);
        maps.Append(1);
        using var map = maps.Finish(entries, DataType.Map(DataType.Text, DataType.Int32));
        Assert.Equal(DataKind.Map, map.Type.Kind);
        Assert.Equal("k", map.List().Child.Struct()["key"].Text().GetString(0));
    }

    private sealed class Late(string value) : LargeValue
    {
        public int Reads;
        public override object Read() { Reads++; return value; }
    }

    [Fact]
    public void Large_values_are_not_read_until_asked_for()
    {
        using var pool = Pool();
        var late = new Late("photo");
        using var column = ColumnData.Large(DataType.Text, [late, null], pool);
        using var gathered = column.Gather([1, 0], pool);
        Assert.Equal(0, late.Reads);
        Assert.Equal([false, true], Present(gathered.Validity));
        Assert.Equal("photo", gathered.Large()[1]!.Read());
    }

    [Fact]
    public void Dates_times_decimals_and_uuids_are_numbers_with_typed_views()
    {
        using var pool = Pool();
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var number = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(id.ToByteArray(bigEndian: true));
        using var batch = Batch(
            ("when", ColumnData.From<long>([1_500_000_001, -1], DataType.Timestamp(TimeUnit.Nanosecond, "UTC"), pool)),
            ("day", ColumnData.From<int>([1, -1], DataType.Date, pool)),
            ("time", ColumnData.From<long>([3_600_000, 0], DataType.Time(TimeUnit.Millisecond), pool)),
            ("price", ColumnData.From<Int128>([12345, -5], DataType.Decimal(38, 2), pool)),
            ("id", ColumnData.From<UInt128>([number, 0], DataType.Uuid, pool)),
            ("huge", ColumnData.From<Int128>([Int128.Parse("100000000000000000000000000000000000000"), Int128.Parse("12345678901234567890123456789012345678")], DataType.Decimal(38, 10), pool)));

        Assert.Equal(DateTime.UnixEpoch.AddTicks(15_000_000), batch.Column(new ColumnName<DateTime>("when"))[0]);
        Assert.Equal(DateTime.UnixEpoch.AddTicks(-1), batch.Column(new ColumnName<DateTime>("when"))[1]);
        Assert.Equal(new DateOnly(1969, 12, 31), batch.Column(new ColumnName<DateOnly>("day"))[1]);
        Assert.Equal(new TimeOnly(1, 0), batch.Column(new ColumnName<TimeOnly>("time"))[0]);
        Assert.Equal(123.45m, batch.Column(new ColumnName<decimal>("price"))[0]);
        Assert.Equal(-0.05m, batch.Column(new ColumnName<decimal>("price"))[1]);
        Assert.Equal(id, batch.Column(new ColumnName<Guid>("id"))[0]);
        Assert.Equal(1e28m, batch.Column(new ColumnName<decimal>("huge"))[0]);
        Assert.Throws<OverflowException>(() => batch.Column(new ColumnName<decimal>("huge"))[1]);
        Assert.Equal(1_500_000_001, batch.Column<long>("when")[0]);
    }

    [Fact]
    public void A_writer_changes_its_own_memory_in_place_and_copies_shared_or_borrowed_memory()
    {
        using var pool = Pool();
        var column = Numbers<float>(pool, 2, null, 4);
        nint before = Address(column);
        var writer = ColumnWriter<float>.Edit(column, pool);
        writer *= 10f;
        writer += 1f;
        writer -= 1f;
        writer /= 2f;
        using var changed = writer.Finish();
        Assert.Equal(before, Address(changed));
        Assert.Equal([10, 0, 20], changed.Column<float>().Values.ToArray());
        Assert.Equal([true, false, true], Present(changed.Validity));

        var shared = ColumnWriter<float>.Edit(changed.Retain(), pool);
        shared *= 2f;
        using var doubled = shared.Finish();
        Assert.NotEqual(before, Address(doubled));
        Assert.Equal([10, 0, 20], changed.Column<float>().Values.ToArray());
        Assert.Equal([20, 0, 40], doubled.Column<float>().Values.ToArray());

        float[] mine = [1, 2];
        var borrowed = ColumnWriter<float>.Edit(ColumnData.Borrow<float>(mine), pool);
        borrowed += 1f;
        using var added = borrowed.Finish();
        Assert.Equal([1, 2], mine);
        Assert.Equal([2, 3], added.Column<float>().Values.ToArray());

        static unsafe nint Address(ColumnData column)
        {
            fixed (float* first = column.Column<float>().Values)
                return (nint)first;
        }
    }

    [Fact]
    public void Borrowed_memory_is_not_copied()
    {
        float[] mine = [1, 2, 3, 4];
        using var column = ColumnData.Borrow<float>(mine, DataType.Vector(DataType.Float32, 2));
        mine[3] = 9;
        Assert.Equal(2, column.Length);
        Assert.Equal(9, column.Column<float>().Row(1)[1]);
    }

    [Fact]
    public void Rows_gather_from_several_batches_and_know_where_they_came_from()
    {
        using var pool = Pool();
        ColumnBatch Part(int source, string?[] text, int?[][] unused, params int?[] numbers) => new(
            new DataSchema(new DataField("n", DataType.Int32), new DataField("t", DataType.Text)),
            [Numbers(pool, numbers), Text(pool, text)], sources: RowPositions.Range(source, 100, numbers.Length));

        var first = Part(0, ["a long text in the first", "b"], [], 1, 2);
        var empty = Part(1, [], []);
        var second = Part(2, [null, "a long text in the second"], [], null, 4);
        using var dictionary = Batch(("n", Numbers<int>(pool, 5)),
            ("t", ColumnData.Dictionary(Numbers<int>(pool, 0), Text(pool, "a long text of a dictionary"))));

        var result = ColumnBatch.Gather([first, empty, second, dictionary], [4, 3, -1, 0, 2], sequence: 7, pool: pool);
        first.Dispose();
        empty.Dispose();
        second.Dispose();
        using (result)
        {
            Assert.Equal(7, result.Sequence);
            Assert.Equal([5, 4, 0, 1, 0], result.Column<int>("n").Values.ToArray());
            Assert.Equal<IEnumerable<string?>>(["a long text of a dictionary", "a long text in the second", null, "a long text in the first", null],
                Strings(result["t"].Text()));
            Assert.Equal(new SourceRow(2, 101), result.Sources[1]);
            Assert.Equal(new SourceRow(-1, -1), result.Sources[2]);
            Assert.Equal(new SourceRow(0, 100), result.Sources[3]);
            using var slice = result.Slice(3, 2);
            Assert.Equal(new SourceRow(2, 100), slice.Sources[1]);
        }
    }

    [Fact]
    public void A_batch_checks_its_columns_and_select_shares_them()
    {
        using var pool = Pool();
        var error = Assert.Throws<ArgumentException>(() => new ColumnBatch(
            new DataSchema(new DataField("a", DataType.Int32), new DataField("b", DataType.Int32)),
            [Numbers<int>(pool, 1), Numbers<int>(pool, 1, 2)]));
        Assert.Contains("'b'", error.Message);
        Assert.Equal(0, pool.Used);

        var batch = Batch(("a", Numbers<int>(pool, 1)), ("b", Numbers<int>(pool, 2)));
        var selected = batch.Select("b");
        batch.Dispose();
        using (selected)
            Assert.Equal(2, selected.Column<int>("b")[0]);
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public void Types_are_compared_by_value()
    {
        Assert.Equal(DataType.Vector(DataType.Float32, 2, 3), DataType.Vector(DataType.Float32, 2, 3));
        Assert.NotEqual(DataType.Vector(DataType.Float32, 2, 3), DataType.Vector(DataType.Float32, 6));
        Assert.Equal(DataType.Categorical(new CategoryMap("a")), DataType.Categorical(new CategoryMap("a")));
        Assert.NotEqual(DataType.Timestamp(TimeUnit.Second), DataType.Timestamp(TimeUnit.Second, "UTC"));
        var schema = new DataSchema(new DataField("x", DataType.Int32), new DataField("x", DataType.Text));
        Assert.Equal(1, schema.IndexOf("x"));
        Assert.Contains("x", Assert.Throws<KeyNotFoundException>(() => schema["y"]).Message);
    }
}
