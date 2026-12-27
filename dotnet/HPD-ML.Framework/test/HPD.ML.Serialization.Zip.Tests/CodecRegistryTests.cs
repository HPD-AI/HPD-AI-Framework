namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;

public class CodecRegistryTests
{
    private sealed class OtherParameters : ILearnedParameters;

    private sealed class OtherCodec(string typeId) : IModelCodec<OtherParameters>
    {
        public string TypeId => typeId;
        public int Version => 1;
        public void Write(OtherParameters value, ModelWriter writer) { }
        public OtherParameters Read(ModelReader reader) => new();
    }

    private static CodecRegistry<ILearnedParameters> Create()
    {
        var registry = new CodecRegistry<ILearnedParameters>("parameters", "RegisterParameterCodec");
        registry.Register(new TestParameterCodec());
        return registry;
    }

    [Fact]
    public void Register_ThenFindByValueAndById()
    {
        var registry = Create();
        Assert.Equal("test.parameters", registry.GetFor(new TestParameters()).TypeId);
        Assert.True(registry.TryGet("test.parameters", out var entry));
        Assert.Equal(typeof(TestParameters), entry.Type);
    }

    [Fact]
    public void Unregistered_IsNotFound()
    {
        var registry = Create();
        Assert.False(registry.TryGet("TestParameters", out _)); // CLR names mean nothing
        var ex = Assert.Throws<InvalidOperationException>(() => registry.GetFor(new OtherParameters()));
        Assert.Contains(nameof(OtherParameters), ex.Message);
        Assert.Contains("RegisterParameterCodec", ex.Message);
    }

    [Fact]
    public void DuplicateId_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Create().Register(new OtherCodec("test.parameters")));
        Assert.Contains("'test.parameters' is already registered", ex.Message);
    }

    [Fact]
    public void SecondCodecForTheSameType_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Create().Register(new TestParameterCodec("test.other")));
        Assert.Contains(nameof(TestParameters), ex.Message);
        Assert.Contains("already registered", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void BlankId_Throws(string id)
        => Assert.Throws<ArgumentException>(() => Create().Register(new OtherCodec(id)));
}
