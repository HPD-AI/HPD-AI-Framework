namespace HPD.ML.Serialization.Zip.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>What a codec writes comes back bit for bit, through a real archive.</summary>
public class ModelWriterReaderTests
{
    private sealed class Probe(Action<ModelWriter> write, Action<ModelReader> read) : ILearnedParameters, IModelCodec<Probe>
    {
        public string TypeId => "test.probe";
        public int Version => 1;
        public void Write(Probe value, ModelWriter writer) => write(writer);
        public Probe Read(ModelReader reader) { read(reader); return this; }
    }

    private static void RoundTrip(Action<ModelWriter> write, Action<ModelReader> read)
    {
        var probe = new Probe(write, read);
        var serializer = new ZipSerializer();
        serializer.RegisterParameterCodec(probe);
        using var stream = new MemoryStream();
        serializer.Save(new Model(new ColumnCopyTransform("a", "b"), probe, Contract: ByHand.Contract), SaveContent.LearnedParameters, new ZipFormat(), stream);
        stream.Position = 0;
        serializer.LoadParameters(new ZipFormat(), stream);
    }

    [Fact]
    public void Doubles_KeepTheirBits()
    {
        double[] values =
        [
            0.1, -0.0, double.Epsilon, double.MaxValue, double.PositiveInfinity, double.NegativeInfinity,
            double.NaN, BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_1234)
        ];
        RoundTrip(w => w.WriteArray(values), r =>
            Assert.Equal(values.Select(BitConverter.DoubleToInt64Bits), r.ReadDoubleArray().Select(BitConverter.DoubleToInt64Bits)));
    }

    [Fact]
    public void Floats_KeepTheirBits()
    {
        float[] values =
        [
            0.1f, -0f, float.Epsilon, float.MaxValue, float.PositiveInfinity, float.NegativeInfinity,
            float.NaN, BitConverter.Int32BitsToSingle(0x7FC0_1234)
        ];
        RoundTrip(w => w.WriteArray(values), r =>
            Assert.Equal(values.Select(BitConverter.SingleToInt32Bits), r.ReadSingleArray().Select(BitConverter.SingleToInt32Bits)));
    }

    [Fact]
    public void Strings_KeepTheirUnits()
    {
        string[] values = ["", "plain", "déjà vu", "\U0001F600", "\0\r\n", "broken \uD83D surrogate"];
        RoundTrip(
            w => { w.WriteArray(values); w.WriteOptional(null); w.WriteOptional(""); },
            r =>
            {
                var loaded = r.ReadStringArray();
                Assert.Equal(values.Length, loaded.Length);
                for (int i = 0; i < values.Length; i++)
                    Assert.True(string.Equals(values[i], loaded[i], StringComparison.Ordinal), $"String {i} changed.");
                Assert.Null(r.ReadOptionalString());
                Assert.Equal("", r.ReadOptionalString());
            });
    }

    [Theory]
    [InlineData(1_000_000)]
    [InlineData(-1)]
    public void ImpossibleCount_IsAClearError(int count)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RoundTrip(w => w.Write(count), r => r.ReadDoubleArray()));
        Assert.Contains("test.probe", ex.Message);
        Assert.Contains("too short", ex.Message);
    }

    [Fact]
    public void ReadingLessThanWasWritten_IsAClearError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RoundTrip(w => { w.Write(1); w.Write(2); }, r => r.ReadInt32()));
        Assert.Contains("unread data", ex.Message);
    }

    [Fact]
    public void ReadingMoreThanWasWritten_IsAClearError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RoundTrip(w => w.Write(1), r => r.ReadInt64()));
        Assert.Contains("test.probe", ex.Message);
    }

    [Fact]
    public void ReferenceToALaterComponent_IsAClearError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RoundTrip(w => w.Write(0), r => r.ReadParameters<ILearnedParameters>()));
        Assert.Contains("Invalid reference", ex.Message);
    }
}
