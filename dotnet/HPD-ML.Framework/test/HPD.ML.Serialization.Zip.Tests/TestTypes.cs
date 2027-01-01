namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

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
internal sealed class TestTransform(string name = "") : ITransform, IRequiresColumns
{
    public IEnumerable<ColumnRequirement> RequiredColumns => [];
    public string Name => name;
    public TransformProperties Properties => new() { PreservesRowCount = true };
    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
    public IDataHandle Apply(IDataHandle input) => input;
}

internal sealed class TestTransformCodec : IModelCodec<TestTransform>
{
    public string TypeId => "test.transform";
    public int Version => 1;
    public void Write(TestTransform value, ModelWriter writer) => writer.Write(value.Name);
    public TestTransform Read(ModelReader reader) => new(reader.ReadString());
}

/// <summary>For a model that a test puts together by hand: a contract, so that it can be saved.</summary>
internal static class ByHand
{
    public static ModelContract Contract { get; }
        = new([new ModelOperation(ModelContract.Predict, new DataSchema(), new DataSchema(), [])]);
}

/// <summary>Data that fails the test if anything reads it.</summary>
internal sealed class Unreadable(DataSchema schema) : IDataHandle
{
    public DataSchema Schema => schema;
    public long? RowCount => null;
    public IBatchReader Read(ReadOptions options) => throw new InvalidOperationException("The data was read.");
}
