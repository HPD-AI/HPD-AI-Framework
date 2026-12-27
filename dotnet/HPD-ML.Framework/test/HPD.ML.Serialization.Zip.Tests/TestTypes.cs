namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;

/// <summary>Simple test parameters for round-trip testing.</summary>
internal sealed class TestParameters : ILearnedParameters
{
    public double[] Weights { get; init; } = [];
    public double Bias { get; init; }
}

/// <summary>What a user writes for parameters of their own.</summary>
internal sealed class TestParameterCodec(string typeId = "test.parameters", int version = 1) : IModelCodec<TestParameters>
{
    public string TypeId => typeId;
    public int Version => version;

    public void Write(TestParameters value, ModelWriter writer)
    {
        writer.WriteArray(value.Weights);
        writer.Write(value.Bias);
    }

    public TestParameters Read(ModelReader reader)
        => new() { Weights = reader.ReadDoubleArray(), Bias = reader.ReadDouble() };
}

/// <summary>Passthrough transform that carries a name, to tell instances apart.</summary>
internal sealed class TestTransform(string name = "") : ITransform
{
    public string Name => name;
    public TransformProperties Properties => new() { PreservesRowCount = true };
    public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
    public IDataHandle Apply(IDataHandle input) => input;
}

internal sealed class TestTransformCodec : IModelCodec<TestTransform>
{
    public string TypeId => "test.transform";
    public int Version => 1;
    public void Write(TestTransform value, ModelWriter writer) => writer.Write(value.Name);
    public TestTransform Read(ModelReader reader) => new(reader.ReadString());
}
