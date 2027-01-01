namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class HashTransformTests
{
    [Fact]
    public void Hash_ProducesUint()
    {
        var data = TestHelper.Data(("V", new string[] { "hello" }));
        var transform = new HashTransform("V");
        var result = transform.Apply(data);
        Assert.Equal(DataType.UInt32, result.Schema["V"].Type);
        Assert.IsType<uint>(Assert.Single(result.Values<object>("V")));
    }

    [Fact]
    public void Hash_Deterministic()
    {
        var data = TestHelper.Data(("V", new string[] { "hello", "hello" }));
        var transform = new HashTransform("V");
        var result = transform.Apply(data);
        var hashes = result.Values<uint>("V");
        Assert.Equal(hashes[0], hashes[1]);
    }

    [Fact]
    public void Hash_DifferentInputs_DifferentHash()
    {
        var data = TestHelper.Data(("V", new string[] { "hello", "world" }));
        var transform = new HashTransform("V");
        var result = transform.Apply(data);
        var hashes = result.Values<uint>("V");
        Assert.NotEqual(hashes[0], hashes[1]);
    }

    [Fact]
    public void Hash_NumBits_BoundsOutput()
    {
        var values = Enumerable.Range(0, 50).Select(i => $"val_{i}").ToArray();
        var data = TestHelper.Data(("V", values));
        var transform = new HashTransform("V", numBits: 8);
        var result = transform.Apply(data);
        Assert.All(result.Values<uint>("V"), hash => Assert.True(hash < 256u));
    }

    [Fact]
    public void Hash_OutputColumn_AddsNew()
    {
        var schema = new DataSchema(new DataField("V", DataType.Text));
        var transform = new HashTransform("V", outputColumnName: "Hashed");
        var outSchema = transform.GetOutputSchema(schema);
        Assert.NotNull(outSchema.Find("V"));
        Assert.NotNull(outSchema.Find("Hashed"));
        Assert.Equal(DataType.UInt32, outSchema.Find("Hashed")!.Type);
    }

    [Fact]
    public void Hash_InPlace_ChangesType()
    {
        var schema = new DataSchema(new DataField("V", DataType.Text));
        var transform = new HashTransform("V");
        var outSchema = transform.GetOutputSchema(schema);
        Assert.Equal(DataType.UInt32, outSchema.Find("V")!.Type);
    }
}
