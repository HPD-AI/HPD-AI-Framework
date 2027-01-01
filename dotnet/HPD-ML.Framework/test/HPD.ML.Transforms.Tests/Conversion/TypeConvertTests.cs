namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class TypeConvertTests
{
    [Fact]
    public void TypeConvert_IntToFloat()
    {
        var data = TestHelper.Data(("V", new int[] { 42 }));
        var transform = new TypeConvertTransform("V", typeof(float));
        var result = transform.Apply(data);
        var values = TestHelper.CollectFloat(result, "V");
        Assert.Equal(42f, values[0], 0.01f);
    }

    [Fact]
    public void TypeConvert_FloatToDouble()
    {
        var data = TestHelper.Data(("V", new float[] { 3.14f }));
        var transform = new TypeConvertTransform("V", typeof(double));
        var result = transform.Apply(data);
        var val = Assert.IsType<double>(Assert.Single(TestHelper.CollectObject(result, "V")));
        Assert.Equal(3.14, val, 0.01);
    }

    [Fact]
    public void TypeConvert_StringToInt()
    {
        var data = TestHelper.Data(("V", new string[] { "123" }));
        var transform = new TypeConvertTransform("V", typeof(int));
        var result = transform.Apply(data);
        var values = TestHelper.CollectInt(result, "V");
        Assert.Equal(123, values[0]);
    }

    [Fact]
    public void TypeConvert_Schema_UpdatesType()
    {
        var schema = new DataSchema(new DataField("V", DataType.Int32));
        var transform = new TypeConvertTransform("V", typeof(double));
        var outSchema = transform.GetOutputSchema(schema);
        Assert.Equal(DataType.Float64, outSchema.Find("V")!.Type);
    }

    [Fact]
    public void TypeConvert_GenericFactory()
    {
        var transform = TypeConvertTransform.To<float>("V");
        var schema = new DataSchema(new DataField("V", DataType.Int32));
        var outSchema = transform.GetOutputSchema(schema);
        Assert.Equal(DataType.Float32, outSchema.Find("V")!.Type);
    }
}
