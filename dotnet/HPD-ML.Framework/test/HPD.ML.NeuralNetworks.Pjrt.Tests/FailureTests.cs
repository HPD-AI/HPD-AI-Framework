namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// What a failure on a device, user code that refuses numbers, and the settings of XLA leave behind. Cases on 4 devices
/// need them, and are passed over with fewer.
/// </summary>
public sealed class FailureTests
{
    private readonly PjrtEngine _engine = new();

    private IEnumerable<int> Counts => new[] { 1, 2, 4 }.Where(n => n <= _engine.Devices);

    /// <summary>Fails at the nth time that this is about to happen, and then no more.</summary>
    private Func<bool> Fail(string what, int nth = 1)
    {
        int seen = 0;
        _engine.Before = now =>
        {
            if (now == what && ++seen == nth)
                throw new PjrtException($"Out of memory, says the test, at '{what}'.");
        };
        return () => seen >= nth;
    }

    public enum Table { OnTheDevices, ByColumns, InTheComputer }

    /// <summary>
    /// A word table of which only the used rows change, with what Adam remembers of it: three writes of rows. The one
    /// that fails may be any of them, and a step that keeps its weights on failure is then as if it had not run.
    /// </summary>
    [Theory]
    [InlineData(1, Table.OnTheDevices)]
    [InlineData(2, Table.OnTheDevices)]
    [InlineData(3, Table.OnTheDevices)]
    [InlineData(2, Table.ByColumns)]
    [InlineData(3, Table.InTheComputer)]
    public void AWriteOfRowsThatFails_ChangesNothing(int nth, Table kept)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Counts)
        {
            if (devices == 1 && kept == Table.ByColumns)
                continue;

            List<float> Train(bool failing)
            {
                var (words, dense) = (new Embedding(12, 8), new Dense(1));
                var network = new Together(words, dense);
                // The devices share the rows of the batch, or each has some columns of the table and all rows.
                int sharing = kept == Table.ByColumns ? 1 : devices;
                var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
                var placement = Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Rows(data);
                    if (kept == Table.ByColumns)
                        p.Split(words, Shard.Outputs, model);
                    if (kept == Table.InTheComputer)
                        p.Weights(words).Store(Memory.Host);
                }).Of(network);
                var adam = new Adam(0.1f) { OnlyUsedRows = true };
                var step = new Step(x =>
                {
                    var taken = words.Forward(x[0]);
                    var difference = dense.Forward(Reshape(taken, 4, 16)) - 1f;
                    var loss = Mean(difference * difference);
                    adam.Update(Gradients.Of(loss));
                    return [loss];
                }, seed: 3, placement: placement, keepOnFailure: true);
                var all = new List<float>();
                void Run(int first) => all.AddRange(step.Run(new Values([.. Enumerable.Range(first, 8).Select(i => (float)(i % 12))], 4, 2))[0].Data);
                Run(0);
                if (failing)
                {
                    var failed = Fail("rows", nth);
                    Assert.Throws<PjrtException>(() => Run(3));
                    Assert.True(failed());
                    _engine.Before = null;
                }
                // The step that follows, and one more, are those of a run that never failed.
                Run(3);
                Run(5);
                Run(1);
                all.AddRange(network.Numbers().SelectMany(n => n.Stored.Data!));
                return all;
            }

            Assert.Equal(Train(failing: false), Train(failing: true));
        }
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("compile")]
    public void WhatCouldNotBeMadeOnADevice_IsMadeAtTheNextRun(string what)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        Tensor x = new(Op.Input, [2, 2]), w = new(Op.Weight, [2, 2]);
        var graph = new Graph([x], [MatMul(x, w)], [w]);
        var frozen = new Weights();
        frozen.Add(w, new float[] { 1, 0, 0, 1 });
        var compiled = _engine.Compile(graph);
        Fail(what);
        Assert.Throws<PjrtException>(() => compiled.Prepare(frozen));
        Assert.Equal([1, 2, 3, 4], compiled.Prepare(frozen).Run([[1, 2, 3, 4]])[0]);
    }

    /// <summary>A write of rows is compiled when a program first needs it.</summary>
    [Fact]
    public void AWriterThatCouldNotBeCompiled_IsCompiledAtTheNextRun()
    {
        if (PjrtTests.Missing() is not null)
            return;
        Tensor lines = new(Op.Input, [2]), table = new(Op.Weight, [3, 2]);
        var graph = new Graph([lines], [], [table], [new(0, Take(table, lines) + 1f, Rows: lines)]);
        var compiled = _engine.Compile(graph);
        // The writer is compiled first, and the program after it.
        Fail("compile");
        Assert.Throws<PjrtException>(() => compiled.Prepare(Weights.None));
        compiled.Prepare(Weights.None);
    }

    /// <summary>Code of a user's own that refuses numbers that no row of the data holds.</summary>
    private static readonly TensorOperation Positive = new(
        "failure_positive", "r -> r",
        static (in OperationCall call) =>
        {
            for (int r = 0; r < call.Output.Length; r++)
                call.Output[r] = call.Input(0)[r] > 0
                    ? call.Input(0)[r]
                    : throw new ArgumentException($"Only numbers above 0, not {call.Input(0)[r]}.");
        },
        (_, _, gradient) => [gradient]);

    /// <summary>Rows that the devices cannot share evenly: your code sees the rows there are, and no others.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void YourOwnOperation_SeesNoMadeUpRows(bool afterOthers)
    {
        if (PjrtTests.Missing() is not null || !PjrtTests.OnCpu())
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Counts)
            foreach (int rows in new[] { 2, 3, 5 })
            {
                var step = new Step(x => [Positive.Apply(afterOthers ? Exp(Log(x[0])) : x[0])], placement: Together.Rows(devices));
                float[] numbers = [.. Enumerable.Range(1, rows).Select(i => (float)i)];
                Near.Check(numbers, step.Run(new Values(numbers, rows))[0].Data, 1e-6f, $"{devices} devices, {rows} rows");
            }
    }

    /// <summary>
    /// A number that your code refuses in the rows of one device: the others wait for that one among devices, and XLA ends
    /// the process if it never comes.
    /// </summary>
    [Fact]
    public void WhatYourCodeRefusesOnOneDevice_IsAnError_AndTheNextStepRuns()
    {
        if (PjrtTests.Missing() is not null || !PjrtTests.OnCpu())
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Counts)
        {
            var sum = new Weight(Start.Zeros);
            var step = new Step(x =>
            {
                var checkedRows = Positive.Apply(x[0]);
                // What needs every device, after what one of them refuses.
                return [Sum(checkedRows) + Sum(sum.Of(1))];
            }, placement: Together.Rows(devices));
            float[] numbers = [1, 2, 3, 4, 5, 6, 7, 8];
            Assert.Equal(36f, step.Run(new Values(numbers, 8))[0].Data[0]);
            var refused = Assert.ThrowsAny<InvalidOperationException>(() => step.Run(new Values([1, 2, 3, 4, 5, 6, 7, -8], 8)));
            Assert.Contains("Only numbers above 0, not -8", refused.Message);
            Assert.Equal(36f, step.Run(new Values(numbers, 8))[0].Data[0]);
        }
    }

    [Fact]
    public void ACompiledProgram_IsKeptByTheProcessor_TheFlagsOfXla_AndAllItsDevices()
    {
        if (PjrtTests.Missing() is not null)
            return;
        var library = PjrtLibrary.Load();
        if (Environment.GetEnvironmentVariable("XLA_FLAGS") is { Length: > 0 } flags)
            Assert.Contains(flags, library.Identity([0]));
        Assert.Contains(Processor.Description, library.Identity([0]));
        string Of(string processor, string? flags, params string[] devices) => PjrtLibrary.Identify("plugin", processor, flags, devices);
        Assert.NotEqual(Of("one processor", null, "a GPU"), Of("another", null, "a GPU"));
        Assert.NotEqual(Of("a processor", "--one", "a GPU"), Of("a processor", "--two", "a GPU"));
        Assert.NotEqual(Of("a processor", null, "a GPU", "a GPU"), Of("a processor", null, "a GPU", "another"));
    }
}
