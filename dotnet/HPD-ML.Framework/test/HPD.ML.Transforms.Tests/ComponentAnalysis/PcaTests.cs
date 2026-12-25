namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public class PcaTests
{
    // Expected values: scikit-learn 1.10.0, PCA(n_components, svd_solver="full").fit(X) and transform(X) with X in float64.
    private static readonly float[][] Tall =
    [
        [14, -3.75f, 2.75f, 5.25f], [9, -3.75f, -1, 4.25f], [8.25f, -0.75f, -3.25f, 5.5f], [9.25f, -4, 0, 4.25f],
        [10.75f, -3, 0.5f, 5.25f], [10, -1.5f, -1.5f, 5.5f], [9.5f, -2.75f, 0.25f, 5.25f], [9.5f, -2.25f, -1.5f, 4.75f]
    ];

    private static readonly float[][] Wide =
    [
        [1, 0.5f, 0, 0.5f, -3, 1], [-1, -1.5f, 0.5f, 0.5f, -0.5f, -1], [0, 0, 1.5f, 0.5f, 0, 1], [0, -1, 0.5f, 0.5f, 0, -1]
    ];

    private static IDataHandle Data(float[][] rows) => TestHelper.Data(("Features", rows));

    private static PcaParameters Learned(IModel model) => Assert.IsType<PcaParameters>(model.Parameters);

    private static PcaParameters Fit(float[][] rows, PcaOptions options) => Learned(ILearner.Pca(options: options).Fit(Data(rows)));

    private static void AssertClose(double[] expected, double[] actual, double tolerance = 1e-12)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i], tolerance);
    }

    private static void AssertClose(double[][] expected, IReadOnlyList<float[]> actual)
    {
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
            AssertClose(expected[i], [.. actual[i].Select(v => (double)v)], 2e-6);
    }

    /// <summary>Rows with a clear order of directions, each smaller than the one before.</summary>
    private static float[][] Random(int rows, int length, int seed, double shrink = 0.9, double offset = 0)
    {
        var random = new Random(seed);
        double Next() => random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5;
        double[][] mix = [.. Enumerable.Range(0, length).Select(i =>
            Enumerable.Range(0, length).Select(_ => Next() * Math.Pow(shrink, i)).ToArray())];
        return [.. Enumerable.Range(0, rows).Select(_ =>
        {
            var row = new double[length];
            foreach (var direction in mix)
            {
                double factor = Next();
                for (int i = 0; i < length; i++)
                    row[i] += factor * direction[i];
            }
            return row.Select(v => (float)(v + offset)).ToArray();
        })];
    }

    // ── Correctness ────────────────────────────────────────────

    [Fact]
    public void MoreRowsThanValues_GivesWhatScikitLearnGives()
    {
        var model = ILearner.Pca("Features", new() { Components = 3 }).Fit(Data(Tall));

        var learned = Learned(model);
        AssertClose([10.03125, -2.71875, -0.46875, 5.0], learned.Mean);
        AssertClose([0.6459223901268912, -0.3227063276280453, 0.6918342460108741, -0.0032043857679583013], learned.Components[0]);
        AssertClose([0.5381336196236339, 0.7151768593370766, -0.16691148844111048, 0.41361192236913924], learned.Components[1]);
        AssertClose([-0.5385184023763764, 0.2689708502961175, 0.6305120969508338, 0.49000725259085837], learned.Components[2]);
        AssertClose([6.402068198412249, 1.3016738504549077, 0.16924541128774448], learned.ExplainedVariance);
        AssertClose([0.8123853711623535, 0.16517487183226143, 0.02147626235856382], learned.ExplainedVarianceRatio);
        AssertClose(
            [
                [5.122336, 0.964348, -0.262658], [-0.69845, -1.514014, -0.424494], [-3.711644, 1.120482, -0.019836],
                [0.235541, -1.725186, 0.004146], [1.224431, 0.127348, 0.270602], [-1.12854, 1.233739, -0.060575],
                [0.163393, -0.324797, 0.853365], [-1.207068, 0.11808, -0.360549]
            ],
            TestHelper.CollectFloatArray(model.Apply(Data(Tall)), "Features"));
    }

    [Fact]
    public void FewerRowsThanValues_GivesWhatScikitLearnGives()
    {
        var model = ILearner.Pca("Features", new() { Components = 3 }).Fit(Data(Wide));

        var learned = Learned(model);
        AssertClose([-0.3727736942559436, -0.42865902347820256, 0.11816510644579681, 0, 0.6546334793960924, -0.48454435270046153], learned.Components[0]);
        AssertClose([0.05340638177591735, 0.31057264762843045, 0.5130252502603979, 0, 0.5614000424344536, 0.5677389134809432], learned.Components[1]);
        AssertClose([0.8029510910947539, 0.2166615882650086, -0.20176107019999748, 0, 0.36193228207290845, -0.36962791456473654], learned.Components[2]);
        AssertClose([3.8160958049901326, 1.2696557214689663, 0.20591514020756463], learned.ExplainedVariance);
        AssertClose([0.721151963147742, 0.2399349394901985, 0.03891309736205948], learned.ExplainedVarianceRatio);
        AssertClose(
            [
                [-2.750926, -0.581898, 0.006979], [1.516694, -0.785321, -0.48904],
                [-0.022675, 1.663147, -0.121147], [1.256908, -0.295928, 0.603208]
            ],
            TestHelper.CollectFloatArray(model.Apply(Data(Wide)), "Features"));
    }

    [Fact]
    public void Whiten_GivesWhatScikitLearnGives()
        => AssertClose(
            [
                [2.024454, 0.845245], [-0.276042, -1.327024], [-1.466919, 0.982096], [0.093091, -1.512115],
                [0.483921, 0.111619], [-0.446022, 1.081364], [0.064576, -0.284683], [-0.477058, 0.103497]
            ],
            TestHelper.CollectFloatArray(
                ILearner.Pca("Features", new() { Components = 2, Whiten = true }).Fit(Data(Tall)).Apply(Data(Tall)), "Features"));

    [Fact]
    public void PointsOnALine_HaveOneComponent()
    {
        // y = 2x, so the direction is (1, 2) / √5, and x = -1, 0, 1 vary by 1 · 5.
        var learned = Fit([[-1, -2], [0, 0], [1, 2]], new() { Components = 2 });

        AssertClose([1 / Math.Sqrt(5), 2 / Math.Sqrt(5)], learned.Components[0]);
        AssertClose([2 / Math.Sqrt(5), -1 / Math.Sqrt(5)], learned.Components[1]);
        AssertClose([5, 0], learned.ExplainedVariance);
        AssertClose([1, 0], learned.ExplainedVarianceRatio);
    }

    /// <summary>As after normalizing two columns: both weights are √½, so only rounding would choose the sign.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OfEquallyLargeWeights_TheFirstIsPositive(int seed)
    {
        var random = new Random(seed);
        float[][] rows = [.. Enumerable.Range(0, 40).Select(_ => new[] { random.NextSingle(), random.NextSingle() })];
        var model = (ILearner.MeanVarianceNormalize("Features") | ILearner.Pca(options: new() { Components = 2 })).Fit(Data(rows));

        var learned = Assert.IsType<PcaParameters>(((PipelineParameters)model.Parameters).Learners[1]);
        Assert.All(learned.Components, c => Assert.True(c[0] > 0));
        Assert.All(learned.Components, c => AssertClose([Math.Sqrt(0.5), Math.Sqrt(0.5)], [.. c.Select(Math.Abs)], 1e-6));
    }

    /// <summary>In float, the numbers of a row would lose all their digits before the mean is taken away.</summary>
    [Fact]
    public void LargeValuesCloseTogether_KeepTheirDigits()
    {
        float[][] near = [.. Random(300, 6, seed: 1).Select(r => r.Select(v => MathF.Round(v * 8)).ToArray())];
        float[][] far = [.. near.Select(r => r.Select(v => v + 4_000_000).ToArray())];
        var options = new PcaOptions { Components = 6 };

        Assert.Equal(
            TestHelper.CollectFloatArray(ILearner.Pca(options: options).Fit(Data(near)).Apply(Data(near)), "Features").SelectMany(r => r),
            TestHelper.CollectFloatArray(ILearner.Pca(options: options).Fit(Data(far)).Apply(Data(far)), "Features").SelectMany(r => r),
            (a, b) => Math.Abs(a - b) < 1e-4);
    }

    [Theory]
    [InlineData(500, 1)]
    [InlineData(20_000, 7)]
    [InlineData(1_000, 33)]
    [InlineData(1_500, 550)] // one matrix for all cores
    [InlineData(150, 700)]
    [InlineData(2, 5)]
    public void Components_AreAtRightAngles_AndHaveTheVarianceOfTheirOutput(int rows, int length)
    {
        var data = Data(Random(rows, length, seed: 2, shrink: 0.99, offset: 50));
        int count = Math.Min(20, Math.Min(rows, length));

        var model = ILearner.Pca(options: new() { Components = count }).Fit(data);

        var learned = Learned(model);
        for (int i = 0; i < count; i++)
            for (int j = 0; j <= i; j++)
                Assert.Equal(i == j ? 1 : 0, learned.Components[i].Zip(learned.Components[j], (a, b) => a * b).Sum(), 1e-10);

        var output = TestHelper.CollectFloatArray(model.Apply(data), "Features");
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(0, output.Average(r => r[i]), 1e-3);
            Assert.Equal(learned.ExplainedVariance[i], output.Sum(r => (double)r[i] * r[i]) / (rows - 1), 1e-5 * learned.ExplainedVariance[0]);
        }
        Assert.Equal(learned.ExplainedVariance.OrderDescending(), learned.ExplainedVariance);
    }

    [Theory]
    [InlineData(200, 60, 5)]
    [InlineData(60, 200, 5)]
    [InlineData(400, 150, 10)]
    public void Search_FindsWhatTheMatrixGives(int rows, int length, int count)
    {
        var data = FeatureRows.Read(Data(Random(rows, length, seed: 3, shrink: 0.98)), "Features", default);

        var exact = new PcaSolver(data, _ => { }, default).Solve(count, 0);
        var found = new PcaSolver(data, _ => { }, default).Search(count);

        AssertClose([.. exact.ExplainedVariance.Select(v => 1.0)], [.. found.ExplainedVariance.Zip(exact.ExplainedVariance, (a, b) => a / b)], 1e-9);
        AssertClose(exact.ExplainedVarianceRatio, found.ExplainedVarianceRatio, 1e-9);
        for (int i = 0; i < count; i++)
            AssertClose(exact.Components[i], found.Components[i], 1e-5);
    }

    [Fact]
    public void Search_WithFewerDirectionsThanWanted_FillsUp()
    {
        float[][] rows = [.. Random(100, 80, seed: 4).Select((r, i) => r.Select((_, j) => (float)(i % 5 * (j % 3) + i % 7)).ToArray())];
        var found = new PcaSolver(FeatureRows.Read(Data(rows), "Features", default), _ => { }, default).Search(6);

        AssertClose([0, 0, 0, 0], found.ExplainedVariance[2..]);
        Assert.Equal(1, found.ExplainedVarianceRatio.Sum(), 1e-12);
        for (int i = 0; i < 6; i++)
            for (int j = 0; j <= i; j++)
                Assert.Equal(i == j ? 1 : 0, found.Components[i].Zip(found.Components[j], (a, b) => a * b).Sum(), 1e-10);
    }

    [Theory]
    [InlineData(20_000, 9)]
    [InlineData(700, 600)]
    [InlineData(300, 600)]
    public void TheNumberOfCores_ChangesNothing(int rows, int length)
    {
        var data = FeatureRows.Read(Data(Random(rows, length, seed: 5, shrink: 0.99)), "Features", default);
        static IEnumerable<double> All(PcaParameters p) => p.Mean.Concat(p.ExplainedVariance).Concat(p.Components.SelectMany(c => c));

        var one = All(new PcaSolver(data, _ => { }, default, cores: 1).Solve(4, 0));
        Assert.Equal(one, All(new PcaSolver(data, _ => { }, default).Solve(4, 0)));
        Assert.Equal(one, All(new PcaSolver(data, _ => { }, default, cores: 3).Solve(4, 0)));
        Assert.Equal(
            All(new PcaSolver(data, _ => { }, default, cores: 1).Search(4)), All(new PcaSolver(data, _ => { }, default).Search(4)));
    }

    // ── How many components ────────────────────────────────────

    [Theory]
    [InlineData(0.8, 1)]
    [InlineData(0.95, 2)]
    [InlineData(0.999, 3)]
    [InlineData(1.0, 4)]
    public void VarianceToKeep_KeepsAsFewAsPossible(double share, int count)
    {
        var learned = Fit(Tall, new() { VarianceToKeep = share });
        Assert.Equal(count, learned.Components.Length);
        Assert.True(learned.ExplainedVarianceRatio.Sum() >= share - 1e-12);
    }

    [Fact]
    public void AShareThatIsMetExactly_IsEnough()
    {
        // Two directions with the same variance: one of them keeps exactly half.
        float[][] rows = [[1, 0], [-1, 0], [0, 1], [0, -1]];
        Assert.Single(Fit(rows, new() { VarianceToKeep = 0.5 }).Components);
        Assert.Equal(2, Fit(rows, new() { VarianceToKeep = 0.51 }).Components.Length);
    }

    [Fact]
    public void AllVariance_LeavesOutDirectionsWithoutAny()
        => Assert.Single(Fit([[-1, -2, 7], [0, 0, 7], [1, 2, 7]], new() { VarianceToKeep = 1 }).Components);

    [Fact]
    public void WithoutOptions_95PercentIsKept()
        => Assert.Equal(2, Learned(ILearner.Pca().Fit(Data(Tall))).Components.Length);

    // ── Columns and schema ─────────────────────────────────────

    [Fact]
    public void Schema_IsKnownBeforeFitting_IfTheCountIsGiven()
    {
        var data = TestHelper.Data(("Id", new int[8]), ("Features", Tall), ("Label", new bool[8]));
        var learner = ILearner.Pca("Features", new() { Components = 2 });
        var model = learner.Fit(data);

        var schema = learner.GetOutputSchema(data.Schema);
        Assert.Equal(["Id", "Features", "Label"], schema.Columns.Select(c => c.Name));
        Assert.Equal([2], schema.FindByName("Features")!.Type.Dimensions!);
        Assert.Equal([2], model.Apply(data).Schema.FindByName("Features")!.Type.Dimensions!);
        Assert.Equal(["Id", "Features", "Label"], model.Apply(data).Schema.Columns.Select(c => c.Name));
    }

    [Fact]
    public void Schema_IsAVectorOfUnknownLength_IfTheDataDecides()
    {
        var data = Data(Tall);
        var learner = ILearner.Pca("Features", new() { VarianceToKeep = 0.9 }, "Few");

        var before = learner.GetOutputSchema(data.Schema).FindByName("Few")!.Type;
        Assert.True(before.IsVector);
        Assert.Equal(typeof(float), before.ClrType);
        Assert.Null(before.Dimensions);

        var output = learner.Fit(data).Apply(data);
        Assert.Equal([2], output.Schema.FindByName("Few")!.Type.Dimensions!);
        Assert.Same(Tall[0], TestHelper.CollectFloatArray(output, "Features")[0]);
        Assert.Equal(2, TestHelper.CollectFloatArray(output, "Few")[0].Length);
    }

    [Fact]
    public void ANumberColumn_IsAVectorOfOne()
    {
        foreach (var column in new Array[] { new[] { 1.0, 3.0, 5.0 }, new[] { 1f, 3f, 5f }, new[] { 1, 3, 5 } })
        {
            var data = TestHelper.Data(("X", column));
            var learner = ILearner.Pca("X", new() { Components = 1 });
            var output = learner.Fit(data).Apply(data);

            Assert.Equal([1], learner.GetOutputSchema(data.Schema).FindByName("X")!.Type.Dimensions!);
            Assert.Equal<float[]>([[-2f], [0f], [2f]], TestHelper.CollectFloatArray(output, "X"));
        }
    }

    [Fact]
    public void ACursor_GivesWhatWholeColumnsGive()
    {
        var data = Data(Random(1_300, 37, seed: 6));
        var output = ILearner.Pca(options: new() { Components = 18 }).Fit(data).Apply(data);
        Assert.Equal<float[]>(
            TestHelper.CollectFloatArray(output, "Features"), TestHelper.CollectFloatArray(output.Materialize(), "Features"));
    }

    [Fact]
    public void Apply_IsTheProductWithTheComponents()
    {
        var rows = Random(50, 41, seed: 7, offset: 3);
        var model = ILearner.Pca(options: new() { Components = 35 }).Fit(Data(rows));
        var learned = Learned(model);
        var output = TestHelper.CollectFloatArray(model.Apply(Data(rows)), "Features");
        for (int r = 0; r < rows.Length; r++)
            AssertClose(
                [.. learned.Components.Select(c => c.Select((w, i) => w * (rows[r][i] - learned.Mean[i])).Sum())],
                [.. output[r].Select(v => (double)v)], 1e-5);
    }

    // ── Edges ──────────────────────────────────────────────────

    [Fact]
    public void ConstantColumns_GetNoWeight()
    {
        float[][] rows = [.. Tall.Select(r => new[] { 0.1f, r[0], r[1], 7f, r[2], r[3] })];
        var learned = Fit(rows, new() { Components = 3 });
        Assert.All(learned.Components, c => AssertClose([0, 0], [c[0], c[3]], 1e-15));
        AssertClose([6.402068198412249, 1.3016738504549077, 0.16924541128774448], learned.ExplainedVariance);
    }

    [Fact]
    public void Whitening_ADirectionWithoutVariance_GivesZero()
    {
        var model = ILearner.Pca(options: new() { Components = 2, Whiten = true }).Fit(Data([[-1, -2], [0, 0], [1, 2]]));
        var output = TestHelper.CollectFloatArray(model.Apply(Data([[1, 2], [5, -5]])), "Features");
        Assert.Equal(1f, output[0][0], 1e-6f);
        Assert.Equal([0f, 0f], output.Select(r => r[1]));
    }

    [Fact]
    public void DuplicateRows_ChangeOnlyTheVariance()
    {
        var once = Fit(Tall, new() { Components = 3 });
        var twice = Fit([.. Tall, .. Tall], new() { Components = 3 });
        for (int i = 0; i < 3; i++)
            AssertClose(once.Components[i], twice.Components[i], 1e-10);
        AssertClose([.. once.ExplainedVariance.Select(v => v * 7 * 2 / 15)], twice.ExplainedVariance);
    }

    private static string Error(float[][] rows, PcaOptions? options = null)
        => Assert.Throws<InvalidOperationException>(() => ILearner.Pca("Features", options).Fit(Data(rows))).Message;

    [Fact]
    public void DataThatCannotBeUsed_FailsClearly()
    {
        Assert.Contains("'Features': the training data has no rows", Error([]));
        Assert.Contains("one row", Error([[1, 2]]));
        Assert.Contains("the first row has no values", Error([[], []]));
        Assert.Contains("same values", Error([[0.1f, 2], [0.1f, 2], [0.1f, 2]], new() { Components = 1 }));
        Assert.Contains("same values", Error([[0.1f, 2, 5], [0.1f, 2, 5]]));

        string missing = Error([[1, 2], [3, 4], [5, float.NaN]]);
        Assert.Contains("'Features' has a missing number (NaN) in row 3, value 2", missing);
        Assert.Contains("ReplaceMissing", missing);
        Assert.Contains("infinite number in row 2, value 1", Error([[1, 2], [float.NegativeInfinity, 4], [5, 6]]));
        Assert.Contains("infinite number in row 1", Error([[1, 2, float.PositiveInfinity], [3, 4, float.NegativeInfinity]]));
        Assert.Contains("'Features' has 3 values in row 2 and 2 in the first", Error([[1, 2], [3, 4, 5], [5, 6]]));
    }

    /// <summary>The first bad row is named, whichever core finds one first.</summary>
    [Fact]
    public void AMissingNumberInManyRows_IsFound()
    {
        var rows = Random(30_000, 3, seed: 8);
        rows[29_000][0] = float.NaN;
        rows[17_000][2] = float.NaN;
        Assert.Contains("row 17001, value 3", Error(rows));
    }

    [Fact]
    public void TooManyComponents_FailClearly()
    {
        Assert.Contains("5 components of column 'Features', which has only 4 values in a row", Error(Tall, new() { Components = 5 }));
        Assert.Contains("5 components of column 'Features', which has only 4 rows", Error(Wide, new() { Components = 5 }));
        Assert.Equal(4, Fit(Wide, new() { Components = 4 }).Components.Length);

        // If the length is known, before any training.
        var schema = new Schema([new Column("Features", FieldType.Vector<float>(4))]);
        Assert.Contains("only 4 values", Assert.Throws<InvalidOperationException>(
            () => ILearner.Pca(options: new() { Components = 5 }).GetOutputSchema(schema)).Message);
    }

    [Fact]
    public void ImpossibleOptions_FailClearly()
    {
        static string Message(PcaOptions options) => Assert.Throws<ArgumentException>(() => ILearner.Pca(options: options)).Message;
        Assert.Contains("not both", Message(new() { Components = 2, VarianceToKeep = 0.9 }));
        Assert.Contains("at least 1", Message(new() { Components = 0 }));
        foreach (double share in new[] { 0, -1, 1.5, 95, double.NaN })
            Assert.Contains("such as 0.95", Message(new() { VarianceToKeep = share }));
    }

    [Fact]
    public void ARowOfAnotherLength_FailsWhenApplied()
    {
        var model = ILearner.Pca().Fit(Data(Tall));
        var error = Assert.Throws<InvalidOperationException>(() => model.Apply(Data([[1, 2]])).Materialize());
        Assert.Contains("'Features' has 2 values in a row, but its PCA was fitted on 4", error.Message);
        Assert.Contains("'Features' not found", Assert.Throws<InvalidOperationException>(
            () => model.Apply(TestHelper.Data(("X", new float[1])))).Message);
    }

    [Fact]
    public void AMissingNumber_GivesMissingNumbersWhenApplied()
        => Assert.All(
            TestHelper.CollectFloatArray(ILearner.Pca().Fit(Data(Tall)).Apply(Data([[1, 2, float.NaN, 4]])), "Features")[0],
            v => Assert.True(float.IsNaN(v)));

    [Fact]
    public void AnInitialModel_IsRefused()
    {
        var model = ILearner.Pca().Fit(Data(Tall));
        Assert.Throws<NotSupportedException>(() => ILearner.Pca().Fit(Data(Tall), from: model));
    }

    [Fact]
    public async Task FitAsync_GivesTheSame_AndCanBeCancelled()
    {
        var data = Data(Random(400, 300, seed: 9));
        Assert.Equal(
            Learned(ILearner.Pca().Fit(data)).Components.SelectMany(c => c),
            Learned(await ILearner.Pca().FitAsync(new LearnerInput(data))).Components.SelectMany(c => c));

        var learner = new PcaLearner();
        using var source = new CancellationTokenSource();
        var fitting = learner.FitAsync(new LearnerInput(new CancelsWhenRead(data, source)), source.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fitting);
        Assert.True(fitting.IsCanceled);
    }

    [Fact]
    public void Progress_IsReportedAndCompleted()
    {
        var learner = ILearner.Pca();
        var seen = new Observer();
        using (learner.Progress.Subscribe(seen))
            learner.Fit(Data(Tall));
        Assert.Equal("ExplainedVarianceRatio", Assert.Single(seen.Events).MetricName);
        Assert.True(seen.IsCompleted);
    }

    private sealed class Observer : IObserver<ProgressEvent>
    {
        public List<ProgressEvent> Events { get; } = [];
        public bool IsCompleted { get; private set; }
        public void OnNext(ProgressEvent value) => Events.Add(value);
        public void OnCompleted() => IsCompleted = true;
        public void OnError(Exception error) { }
    }

    private sealed class CancelsWhenRead(IDataHandle data, CancellationTokenSource source) : IDataHandle
    {
        public ISchema Schema => data.Schema;
        public long? RowCount => data.RowCount;
        public OrderingPolicy Ordering => data.Ordering;
        public MaterializationCapabilities Capabilities => MaterializationCapabilities.CursorOnly;
        public IDataHandle Materialize() => throw new NotSupportedException();
        public IAsyncEnumerable<IRow> StreamRows(CancellationToken ct = default) => data.StreamRows(ct);
        public IRowCursor GetCursor(IEnumerable<string> columnsNeeded)
        {
            source.Cancel();
            return data.GetCursor(columnsNeeded);
        }
        public bool TryGetColumnBatch<T>(string columnName, int startRow, int rowCount, out System.Numerics.Tensors.ReadOnlyTensorSpan<T> batch)
            where T : unmanaged, System.Numerics.INumber<T>
        {
            batch = default;
            return false;
        }
    }

    /// <summary>
    /// Most directions have next to no variance here, so that much of the matrix is rounding errors. The search for
    /// eigenvalues once never ended on some of these tables. It takes a few hundred columns to see that.
    /// </summary>
    [Theory]
    [InlineData("one value per row")]
    [InlineData("columns twice")]
    [InlineData("three directions")]
    [InlineData("very different sizes")]
    public void WideDataWithFewDirections_IsSolved(string kind)
    {
        var random = new Random(1);
        for (int table = 0; table < 8; table++)
        {
            int length = random.Next(190, 330), count = length + random.Next(1, 200);
            var directions = Enumerable.Range(0, 3).Select(_ => Enumerable.Range(0, length).Select(_ => random.NextDouble() - 0.5).ToArray()).ToArray();
            var sizes = Enumerable.Range(0, length).Select(_ => Math.Pow(10, random.Next(-12, 13))).ToArray();
            var rows = Enumerable.Range(0, count).Select(_ =>
            {
                int place = random.Next(length);
                double[] along = [random.NextDouble(), random.NextDouble(), random.NextDouble()];
                var row = new float[length];
                for (int i = 0; i < length; i++)
                    row[i] = (float)(kind switch
                    {
                        "one value per row" => i == place ? 1 : 0,
                        "columns twice" => i % 2 == 1 ? row[i - 1] : random.NextDouble(),
                        "three directions" => directions[0][i] * along[0] + directions[1][i] * along[1] + directions[2][i] * along[2],
                        _ => random.NextDouble() * sizes[i]
                    });
                return row;
            }).ToArray();

            var pca = (PcaParameters)new PcaLearner("F", new() { Components = length })
                .Fit(new LearnerInput(InMemoryDataHandle.FromColumns(("F", rows)))).Parameters;

            // Each component is an eigenvector: the covariance only makes it longer, by its variance.
            var centered = rows.Select(r => r.Select((v, i) => v - pca.Mean[i]).ToArray()).ToArray();
            for (int c = 0; c < length; c++)
            {
                var component = pca.Components[c];
                var moved = new double[length];
                foreach (var row in centered)
                {
                    double along = Dot(row, component) / (count - 1);
                    for (int i = 0; i < length; i++)
                        moved[i] += along * row[i];
                }
                double error = 0, angle = 0;
                for (int i = 0; i < length; i++)
                    error = Math.Max(error, Math.Abs(moved[i] - pca.ExplainedVariance[c] * component[i]));
                for (int other = c; other < length; other++)
                    angle = Math.Max(angle, Math.Abs(Dot(component, pca.Components[other]) - (c == other ? 1 : 0)));
                Assert.InRange(error / pca.ExplainedVariance[0], 0, 1e-12);
                Assert.InRange(angle, 0, 1e-12);
            }
        }

        static double Dot(double[] a, double[] b)
        {
            double sum = 0;
            for (int i = 0; i < a.Length; i++)
                sum += a[i] * b[i];
            return sum;
        }
    }
}
