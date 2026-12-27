namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class ConcatenateTests
{
    private static ISchema SchemaOf(params (string Name, FieldType Type)[] columns)
        => new Schema([.. columns.Select(c => new Column(c.Name, c.Type))]);

    private static IFieldType OutputType(ISchema input, params string[] inputs)
        => ITransform.Concatenate("Out", inputs).GetOutputSchema(input).FindByName("Out")!.Type;

    // ── Values ─────────────────────────────────────────────

    [Fact]
    public void Joins_InTheOrderGiven()
    {
        var data = TestHelper.Data(
            ("A", new[] { 1f, 2f }), ("V", new float[][] { [10, 11], [20, 21] }), ("B", new[] { 5, 6 }));

        var rows = TestHelper.CollectFloatArray(ITransform.Concatenate("Out", "B", "V", "A").Apply(data), "Out");

        Assert.Equal([5, 10, 11, 1], rows[0]);
        Assert.Equal([6, 20, 21, 2], rows[1]);
    }

    public static TheoryData<Array> Scalars =>
    [
        new[] { 3f }, new[] { 3.0 }, new[] { 3m }, new sbyte[] { 3 }, new byte[] { 3 }, new short[] { 3 },
        new ushort[] { 3 }, new[] { 3 }, new[] { 3u }, new[] { 3L }, new[] { 3ul },
    ];

    [Theory]
    [MemberData(nameof(Scalars), DisableDiscoveryEnumeration = true)]
    public void EveryNumericType_IsSupported(Array values)
        => Assert.Equal([3f], TestHelper.CollectFloatArray(
            ITransform.Concatenate("Out", "A").Apply(TestHelper.Data(("A", values))), "Out").Single());

    [Fact]
    public void Bool_IsOneOrZero()
        => Assert.Equal([[1f], [0f]], TestHelper.CollectFloatArray(
            ITransform.Concatenate("Out", "A").Apply(TestHelper.Data(("A", new[] { true, false }))), "Out"));

    [Fact]
    public void NaN_IsKept()
        => Assert.Equal([float.NaN], TestHelper.CollectFloatArray(
            ITransform.Concatenate("Out", "A").Apply(TestHelper.Data(("A", new[] { double.NaN }))), "Out").Single());

    [Fact]
    public void OtherColumns_AreUntouched()
    {
        var data = TestHelper.Data(("A", new[] { 1 }), ("Name", new[] { "x" }));
        var result = ITransform.Concatenate("Out", "A").Apply(data);

        Assert.Equal(["A", "Name", "Out"], result.Schema.Columns.Select(c => c.Name));
        Assert.Equal(1L, result.RowCount);
        Assert.Equal("x", TestHelper.CollectString(result, "Name").Single());
        Assert.Equal(1, Assert.IsType<int>(TestHelper.CollectObject(result, "A").Single()));
        Assert.True(ITransform.Concatenate("Out", "A").Properties.PreservesRowCount);
    }

    [Fact]
    public void FittedOneHot_JoinsWithScalars()
    {
        var data = TestHelper.Data(("City", new[] { "X", "Y" }), ("Age", new[] { 4, 5 }));
        var encoded = ILearner.OneHotEncode("City").Fit(new LearnerInput(data)).Transform.Apply(data);
        var result = ITransform.Concatenate("Out", "Age", "City").Apply(encoded);

        Assert.Equal([3], result.Schema.FindByName("Out")!.Type.Dimensions!);
        Assert.Equal([[4f, 1, 0], [5f, 0, 1]], TestHelper.CollectFloatArray(result, "Out"));
    }

    [Fact]
    public void LaterTransforms_CanReadEveryColumn()
    {
        // Existing transforms copy every column, whichever ones their own cursor was asked for.
        var data = TestHelper.Data(("A", new[] { 1 }), ("B", new[] { 2 }));
        var result = ILearner.MinMaxNormalize("B").Fit(new LearnerInput(data)).Transform
            .Apply(ITransform.Concatenate("Out", "A").Apply(data));

        Assert.Equal([0f], TestHelper.CollectFloat(result, "B"));
    }

    // ── Schema ─────────────────────────────────────────────

    [Fact]
    public void Schema_CarriesTheLength_WhenEveryInputsIsKnown()
    {
        var type = OutputType(SchemaOf(
            ("A", FieldType.Scalar<int>()), ("V", FieldType.Vector<float>(4)), ("Pixels", FieldType.Vector<float>(3, 2, 2))),
            "A", "V", "Pixels");

        Assert.Equal(typeof(float), type.ClrType);
        Assert.True(type.IsVector);
        Assert.Equal([17], type.Dimensions!);
    }

    [Fact]
    public void Schema_HasNoLength_WhenAnInputsIsUnknown()
    {
        var unknown = new[]
        {
            new FieldType(typeof(float[])),            // InMemoryDataHandle.FromColumns
            new FieldType(typeof(float), IsVector: true),
            FieldType.Vector<float>(),
        };
        foreach (var vector in unknown)
        {
            var type = OutputType(SchemaOf(("A", FieldType.Scalar<int>()), ("V", vector)), "A", "V");
            Assert.True(type.IsVector);
            Assert.Null(type.Dimensions);
        }
    }

    [Fact]
    public void Schema_AfterAnUnfittedOneHot_DoesNotClaimALength()
    {
        var input = SchemaOf(("City", FieldType.Scalar<string>()), ("Age", FieldType.Scalar<int>()));
        var type = OutputType(ILearner.OneHotEncode("City").GetOutputSchema(input), "Age", "City");

        Assert.True(type.IsVector);
        Assert.Null(type.Dimensions);
    }

    [Fact]
    public void Schema_MissingColumn_IsNamed()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => OutputType(SchemaOf(("A", FieldType.Scalar<int>())), "A", "Agee"));
        Assert.Contains("'Agee'", error.Message);
    }

    public static TheoryData<FieldType> Unsupported =>
    [
        FieldType.Scalar<string>(), FieldType.Scalar<DateTime>(), FieldType.Vector<double>(3), new(typeof(double[])),
        new(typeof(string[])),
    ];

    [Theory]
    [MemberData(nameof(Unsupported), DisableDiscoveryEnumeration = true)]
    public void Schema_UnsupportedType_IsNamed(FieldType type)
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => OutputType(SchemaOf(("A", FieldType.Scalar<int>()), ("Bad", type)), "A", "Bad"));
        Assert.Contains("'Bad'", error.Message);
        Assert.Contains(type.ClrType.Name, error.Message);
    }

    [Fact]
    public void NoInputs_IsAnError()
        => Assert.Throws<ArgumentException>(() => ITransform.Concatenate("Out"));

    // ── An output name that exists already ─────────────────

    [Fact]
    public void ExistingOutputColumn_IsReplaced()
    {
        var data = TestHelper.Data(("Out", new[] { "old" }), ("A", new[] { 1 }));
        var result = ITransform.Concatenate("Out", "A").Apply(data);

        Assert.Equal(["A", "Out"], result.Schema.Columns.Select(c => c.Name));
        Assert.Equal([1f], TestHelper.CollectFloatArray(result, "Out").Single());
    }

    [Fact]
    public void OutputColumn_CanBeAnInput()
    {
        var data = TestHelper.Data(("Out", new float[][] { [1, 2] }), ("A", new[] { 3 }));
        var result = ITransform.Concatenate("Out", "Out", "A").Apply(data);

        Assert.Equal([1f, 2, 3], TestHelper.CollectFloatArray(result, "Out").Single());
    }

    // ── Bad rows ───────────────────────────────────────────

    [Fact]
    public void VectorThatChangesLength_IsNamed()
    {
        var data = TestHelper.Data(("A", new[] { 1, 2 }), ("V", new float[][] { [1, 2], [1, 2, 3] }));
        var error = Assert.Throws<InvalidOperationException>(
            () => TestHelper.CollectFloatArray(ITransform.Concatenate("Out", "A", "V").Apply(data), "Out"));

        Assert.Contains("'V'", error.Message);
        Assert.Contains("3", error.Message);
        Assert.Contains("2", error.Message);
    }

    [Fact]
    public void VectorThatDiffersFromItsSchema_IsNamed()
    {
        var schema = (Schema)SchemaOf(("V", FieldType.Vector<float>(3)));
        var data = new InMemoryDataHandle(schema, new() { ["V"] = new float[][] { [1, 2] } });
        var error = Assert.Throws<InvalidOperationException>(
            () => TestHelper.CollectFloatArray(ITransform.Concatenate("Out", "V").Apply(data), "Out"));

        Assert.Contains("'V'", error.Message);
    }

    [Fact]
    public void EachCursor_ChecksLengthsAfresh()
    {
        var concatenate = ITransform.Concatenate("Out", "V");
        Assert.Equal([1f], TestHelper.CollectFloatArray(
            concatenate.Apply(TestHelper.Data(("V", new float[][] { [1] }))), "Out").Single());
        Assert.Equal([1f, 2], TestHelper.CollectFloatArray(
            concatenate.Apply(TestHelper.Data(("V", new float[][] { [1, 2] }))), "Out").Single());
    }
}

/// <summary>A column the transform passes through keeps the row contract.</summary>
public sealed class ConcatenatedRowContractTests : BoxedRowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
    {
        var array = Array.CreateInstance(columnType, 1);
        array.SetValue(value, 0);
        return First(ITransform.Concatenate("Out", "A").Apply(TestHelper.Data((ReadCase.Column, array), ("A", new[] { 1 }))));
    }

    [Fact]
    public void Output_FollowsTheContractToo()
    {
        var row = First(ITransform.Concatenate("Out", "A").Apply(TestHelper.Data(("A", new[] { 1 }))));

        Assert.IsType<float[]>(row.GetValue<object>("Out"));
        Assert.True(row.TryGetValue<float[]>("Out", out _));
        Assert.False(row.TryGetValue<float>("Out", out _));
        Assert.Contains("'Out'", Assert.Throws<InvalidCastException>(() => row.GetValue<float>("Out")).Message);
        Assert.NotNull(row.Schema.FindByName("Out"));
    }

    private static IRow First(IDataHandle data)
    {
        using var cursor = data.GetCursor(data.Schema.Columns.Select(c => c.Name));
        Assert.True(cursor.MoveNext());
        return cursor.Current;
    }
}
