namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Files of apache/parquet-testing (see Fixtures/apache/SOURCE.txt).</summary>
public class ParquetApacheTests
{
    [Theory]
    [InlineData("old_list_structure")]
    [InlineData("repeated_no_annotation")]
    [InlineData("repeated_primitive_no_list")]
    [InlineData("nonnullable.impala")]
    [InlineData("nested_maps.snappy")]
    [InlineData("hadoop_lz4_compressed")]
    [InlineData("datapage_v2_empty_datapage.snappy")]
    [InlineData("int32_with_uuid_logical_type")]
    [InlineData("unknown-logical-type")]
    [InlineData("nation.dict-malformed")]
    public void ReadsWhatPyarrowReads(string name)
        => Fixtures.Matches(Fixtures.Open($"apache/{name}.parquet"), Fixtures.Expected($"apache/{name}.json"));

    // pyarrow 27 does not give these; the values are those of the files' description.
    [Theory]
    [InlineData("empty_data_pages_v1")]
    [InlineData("empty_data_pages_v2")]
    public void PassesOverPagesWithoutValues(string name)
    {
        var table = Fixtures.Open($"apache/{name}.parquet").ToTable();
        Assert.Equal([1L, 2L, 3L], table.Batches[0]["int64"].Column<long>().Values.ToArray());
    }

    // pyarrow does not know the annotation yet; the values are those of finite_vector.md.
    [Fact]
    public void ReadsFiniteVectors()
    {
        var table = Fixtures.Open("apache/finite_vector_v1.parquet").ToTable();
        var batch = table.Batches[0];
        Assert.Equal(DataType.Vector(DataType.Float32, 5), table.Schema["vector_float"].Type);
        Assert.Equal(DataType.List(DataType.Vector(DataType.Int32, 2)), table.Schema["vector_list"].Type);
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal([i + 0.5f, -0.0f, float.Epsilon, -0.25f, 100f], batch["vector_float"].Column<float>().Row(i).ToArray());
            Assert.Equal(i >= 2, !batch["vector_nullable"].IsMissing(i));
        }
        var list = batch["vector_list"].List();
        var offsets = list.Offsets.ToArray();
        Assert.Equal([0, 0, 1, 2, 4, 6, 9], offsets);
        Assert.True(list.Child.IsMissing(0));
        Assert.Equal([11, 12], list.Child.Column<int>().Row(list.Child.Length - 1).ToArray());
    }
}
