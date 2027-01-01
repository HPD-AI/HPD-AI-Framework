namespace HPD.ML.NeuralNetworks.Tests;

using System.Buffers.Binary;
using System.Text;
using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What something that fails leaves behind: nothing, or emptiness that everything agrees on.</summary>
public sealed class FailedStepTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-failed-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>
    /// A count of what was read is a cache too, and is not written in place. Were it left as it was while the numbers it
    /// counts are zeroed, the next run would go on behind zeros.
    /// </summary>
    [Fact]
    public void ARunThatFails_EmptiesTheCounts_WithWhatTheyCount()
    {
        var (numbers, count) = (new Cache(), new Cache());
        var step = new Step(x =>
        {
            numbers.Of(1, 4);
            var read = count.Of();
            var all = numbers.Write(x[0], 1, read);
            count.Set(read + x[0].Shape[1]);
            return [all];
        }, training: false);
        step.Run(new Values([1, 2, 3], 1, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(new Values([4, 5], 1, 2)));
        Assert.Equal([9, 0, 0, 0], step.Run(new Values([9], 1, 1))[0].Data);
    }

    [Fact]
    public void AnAttentionThatFails_ForgetsAll_AlsoHowMuchItRead()
    {
        var layer = new MultiHeadAttention(heads: 2, causal: true, remember: 4);
        var step = new Step(x => [layer.Forward(x[0])], training: false);
        Values Part(int length) => new([.. Enumerable.Range(0, length * 8).Select(i => MathF.Sin(i * 0.7f))], 1, length, 8);
        var fresh = step.Run(Part(1))[0].Data;
        step.ClearCaches();
        step.Run(Part(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(Part(2)));
        Assert.Equal(fresh, step.Run(Part(1))[0].Data);
    }

    /// <summary>Fails the first time that a program is made ready, as a device without memory would.</summary>
    private sealed class FailsOnce : IEngine
    {
        private readonly CpuEngine _engine = new();
        private int _times;

        public int Devices => 1;
        public ICompiled Compile(Plan plan) => new Compiled(this, _engine.Compile(plan));
        public IHeldValue Hold(ElementType type, int length) => _engine.Hold(type, length);

        private sealed class Compiled(FailsOnce of, ICompiled inner) : ICompiled
        {
            public Graph Graph => inner.Graph;

            public IPrepared Prepare(Weights frozen)
                => of._times++ == 0 ? throw new OutOfMemoryException("Once.") : inner.Prepare(frozen);
        }
    }

    [Fact]
    public void AModelWhoseProgramCouldNotBeMade_MakesItAtTheNextCall()
    {
        var model = ILearner.NeuralNetwork("Amount", () => new ChurnNet(4), options: new() { Epochs = 1, Seed = 1 })
            .Fit(Made.Amounts(16, 1));
        var rows = Made.Amounts(4, 2);
        using var used = Engine.Use(new FailsOnce());
        Assert.ThrowsAny<Exception>(() => Made.Bits(model.Apply(rows)));
        Assert.NotEmpty(Made.Bits(model.Apply(rows)));
    }

    private sealed class Preparing : IKernelPlan
    {
        private int _times;

        public KernelSizes Sizes => new(16, 0, 1);
        public object? Layout => "layout";
        public void Prepare(StoredWeight weight, Span<byte> into)
        {
            if (_times++ == 0)
                throw new OutOfMemoryException("Once.");
        }
        public void Run(in KernelCall call, int tile) { }
    }

    [Fact]
    public void AWeightThatCouldNotBePrepared_IsPreparedAtTheNextCall()
    {
        var weights = new Weights();
        Tensor w = new(Op.Weight, [2, 2]);
        weights.Add(w, new float[4]);
        var plan = new Preparing();
        var kernel = Kernels.All[0];
        Assert.Throws<OutOfMemoryException>(() => weights.Prepared(w, kernel, plan));
        Assert.Equal(16, weights.Prepared(w, kernel, plan).Length);
    }

    private SafeTensorsFile Write(string header, int bytes)
    {
        string path = Path.Combine(_folder, "w.safetensors");
        byte[] text = Encoding.UTF8.GetBytes(header), length = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(length, text.Length);
        File.WriteAllBytes(path, [.. length, .. text, .. new byte[bytes]]);
        return SafeTensorsFile.Open(path);
    }

    /// <summary>The second tensor does not fit a network that has run: the first one is not loaded either.</summary>
    [Fact]
    public void WeightsThatDoNotFit_ChangeNothing()
    {
        var norm = new LayerNorm();
        new Step(x => [norm.Forward(x[0])]).Run(new Values([1, 2], 1, 2));
        var before = norm.Numbers().Select(n => n.Stored.Data!.ToArray()).ToArray();
        var file = Write(
            """{"scale":{"dtype":"F32","shape":[2],"data_offsets":[0,8]},"shift":{"dtype":"F32","shape":[3],"data_offsets":[8,20]}}""",
            20);
        Assert.Throws<InvalidDataException>(() => norm.Load(file, name => new(name)));
        Assert.Equal(before, norm.Numbers().Select(n => n.Stored.Data!.ToArray()).ToArray());
    }
}
