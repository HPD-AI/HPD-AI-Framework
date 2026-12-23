namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;

/// <summary>The rules of ILearner.Pipeline, shown with small learners that record what they are given.</summary>
public class PipelineLearnerTests
{
    private static readonly IDataHandle Train = InMemoryDataHandle.FromColumns(("X", new[] { 1f, 2f, 3f }));
    private static readonly IDataHandle Validation = InMemoryDataHandle.FromColumns(("X", new[] { 100f, 200f }));

    // ── Composition ────────────────────────────────────────────

    [Fact]
    public void EachLearner_IsFittedOnTheOutputOfTheEarlierSteps()
    {
        var first = new ShiftByMax();
        var second = new ShiftByMax();

        var model = ILearner.Pipeline(first, Add(10), second).Fit(Train);

        Assert.Equal([1f, 2f, 3f], first.SeenTrain.Single());
        Assert.Equal([14f, 15f, 16f], second.SeenTrain.Single()); // + 3, + 10
        Assert.Equal([30f, 31f, 32f], Read(model.Apply(Train)));  // + 16
    }

    [Fact]
    public void Model_HasAComposedTransform_AndTheLearnersParameters()
    {
        var model = ILearner.Pipeline(new ShiftByMax(), Add(10), new ShiftByMax()).Fit(Train);

        Assert.Equal(3, Assert.IsType<ComposedTransform>(model.Transform).Transforms.Count);
        Assert.Equal([new Shift(3), new Shift(16)], Assert.IsType<PipelineParameters>(model.Parameters).Learners);
    }

    [Fact]
    public void ASingleStep_StillGivesAComposedTransform()
    {
        Assert.IsType<ComposedTransform>(ILearner.Pipeline(new ShiftByMax()).Fit(Train).Transform);

        var transformsOnly = ILearner.Pipeline(Add(10)).Fit(Train);
        Assert.Equal([11f, 12f, 13f], Read(transformsOnly.Apply(Train)));
        Assert.Empty(Assert.IsType<PipelineParameters>(transformsOnly.Parameters).Learners);
    }

    [Fact]
    public void NestedPipelines_GiveTheSameAsAFlatOne()
    {
        var flat = ILearner.Pipeline(new ShiftByMax(), Add(10), new ShiftByMax()).Fit(Train);
        var nested = ILearner.Pipeline(ILearner.Pipeline(new ShiftByMax(), Add(10)), new ShiftByMax()).Fit(Train);

        Assert.Equal(Read(flat.Apply(Train)), Read(nested.Apply(Train)));
        var parameters = Assert.IsType<PipelineParameters>(nested.Parameters).Learners;
        Assert.Equal([new Shift(3)], Assert.IsType<PipelineParameters>(parameters[0]).Learners);
        Assert.Equal(new Shift(16), parameters[1]);
    }

    [Fact]
    public void AnEmptyPipeline_OrANullStep_Throws()
    {
        Assert.Throws<ArgumentException>(() => ILearner.Pipeline());
        var error = Assert.Throws<ArgumentNullException>(() => ILearner.Pipeline(new ShiftByMax(), (ITransform)null!));
        Assert.Contains("step 2", error.Message);
        Assert.Throws<ArgumentNullException>(() => ILearner.Pipeline((ILearner)null!));
        Assert.Throws<ArgumentNullException>(() => ILearner.Pipeline((PipelineSteps)null!));
    }

    [Fact]
    public void InitialModel_IsRefused()
    {
        var step = new ShiftByMax();
        var input = new LearnerInput(Train, InitialModel: new ShiftByMax().Fit(Train));

        Assert.Throws<NotSupportedException>(() => ILearner.Pipeline(step).Fit(input));
        Assert.Empty(step.SeenTrain);
    }

    // ── Inputs of the steps ────────────────────────────────────

    [Fact]
    public async Task ValidationData_GoesThroughTheFittedSteps_AndIsNotFittedOn()
    {
        foreach (bool async in new[] { false, true })
        {
            var first = new ShiftByMax();
            var last = new ShiftByMax();
            var pipeline = ILearner.Pipeline(first, Add(10), last);

            var input = new LearnerInput(Train, Validation);
            var model = async ? await pipeline.FitAsync(input) : pipeline.Fit(input);

            Assert.Equal([100f, 200f], first.SeenValidation.Single());
            Assert.Equal([113f, 213f], last.SeenValidation.Single());
            Assert.Equal([new Shift(3), new Shift(16)], ((PipelineParameters)model.Parameters).Learners);
        }
    }

    [Fact]
    public void Environment_ReachesEveryLearner()
    {
        var environment = new DefaultExecutionEnvironment(seed: 42);
        var first = new ShiftByMax();
        var inner = new ShiftByMax();

        ILearner.Pipeline(first, ILearner.Pipeline(inner)).Fit(new LearnerInput(Train, Environment: environment));

        Assert.Same(environment, first.Environment);
        Assert.Same(environment, inner.Environment);
    }

    [Fact]
    public void ALearnerThatReadsManyTimes_DoesNotRepeatTheEarlierSteps()
    {
        int mapped = 0;
        var counting = new LambdaTransform(row => { mapped++; return row; }, s => s);

        ILearner.Pipeline(counting, new ShiftByMax(passes: 20), new ShiftByMax(passes: 20)).Fit(Train);

        Assert.Equal(3, mapped);
    }

    [Fact]
    public void ValidationData_ThatNoLearnerReads_IsNotComputed()
    {
        int mapped = 0;
        var counting = new LambdaTransform(row => { mapped++; return row; }, s => s);
        var step = new ShiftByMax { IgnoresValidation = true };

        ILearner.Pipeline(counting, step, step).Fit(new LearnerInput(Train, Validation));

        Assert.Equal(3, mapped);
    }

    [Fact]
    public void Learners_SeeTheExactValues_OfTheEarlierSteps()
    {
        // The declared type of each column is not what Materialize() could hold: a missing int, and a vector.
        var schema = new SchemaBuilder().AddColumn<int>("Count").AddVectorColumn<float>("V", 2).Build();
        object?[] counts = [1, null, 3];
        var vectors = new[] { new[] { 1f, 2f }, [3f, 4f], [5f, 6f] };
        var data = new InMemoryDataHandle(schema, new() { ["Count"] = counts, ["V"] = vectors });
        var seen = new List<(object?, object?)>();
        var spy = new Spy(input =>
        {
            using var cursor = input.TrainData.GetCursor(["Count", "V"]);
            while (cursor.MoveNext())
                seen.Add((cursor.Current.GetValue<object?>("Count"), cursor.Current.GetValue<float[]>("V")));
        });

        ILearner.Pipeline(new LambdaTransform(r => r, s => s), spy).Fit(data);

        Assert.Equal([(1, vectors[0]), (null, vectors[1]), (3, vectors[2])], seen);
    }

    // ── Schema errors ──────────────────────────────────────────

    [Fact]
    public async Task AMissingColumn_FailsBeforeAnyStepIsFitted_AndNamesStepAndColumn()
    {
        var first = new ShiftByMax();
        var pipeline = ILearner.Pipeline(first, new ColumnRenameTransform("X", "Y"), new ShiftByMax());

        var errors = new[]
        {
            Assert.Throws<InvalidOperationException>(() => pipeline.Fit(Train)),
            await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.FitAsync(Train)),
            Assert.Throws<InvalidOperationException>(() => { pipeline.GetOutputSchema(Train.Schema); }),
        };

        Assert.All(errors, e =>
        {
            Assert.Contains("step 3 (ShiftByMax)", e.Message);
            Assert.Contains("'X' is missing", e.Message);
        });
        Assert.Empty(first.SeenTrain);
    }

    [Fact]
    public void AMistypedColumn_FailsBeforeAnyStepIsFitted()
    {
        var first = new ShiftByMax();
        var data = InMemoryDataHandle.FromColumns(("X", new[] { 1f }), ("Name", new[] { "a" }));

        var error = Assert.Throws<InvalidOperationException>(() => ILearner.Pipeline(
            first, ColumnSelectTransform.Keep("Name"), new ColumnRenameTransform("Name", "X"), new ShiftByMax()).Fit(data));

        Assert.Contains("step 4 (ShiftByMax)", error.Message);
        Assert.Contains("'X' holds String, but a number is needed", error.Message);
        Assert.Empty(first.SeenTrain);
    }

    [Fact]
    public void AnErrorInsideANestedStep_IsLocated()
    {
        var first = new ShiftByMax();
        var composed = new ComposedTransform([Add(1), new ColumnCopyTransform("Nope", "Copy")]);

        var inPipeline = Assert.Throws<InvalidOperationException>(() => ILearner.Pipeline(
            first, ILearner.Pipeline(Add(1), Add(1), new ColumnCopyTransform("Nope", "Copy"))).Fit(Train));
        var inComposed = Assert.Throws<InvalidOperationException>(() => ILearner.Pipeline(first, composed).Fit(Train));

        Assert.Contains("step 2.3 (ColumnCopyTransform)", inPipeline.Message);
        Assert.Contains("step 2.2 (ColumnCopyTransform)", inComposed.Message);
        Assert.Empty(first.SeenTrain);
    }

    [Fact]
    public void AStepWithoutDeclaredColumns_IsCheckedByItsOwnSchemaCheck()
    {
        var own = new LambdaTransform(r => r, _ => throw new ArgumentException("no such thing"));

        var error = Assert.Throws<InvalidOperationException>(() => ILearner.Pipeline(new ShiftByMax(), own).Fit(Train));

        Assert.Contains("step 2 (LambdaTransform)", error.Message);
        Assert.Contains("no such thing", error.Message);
        Assert.IsType<ArgumentException>(error.InnerException);
    }

    [Fact]
    public void ValidationData_IsCheckedBeforeAnyStepIsFitted()
    {
        var first = new ShiftByMax();
        var other = InMemoryDataHandle.FromColumns(("Z", new[] { 1f }));

        var error = Assert.Throws<InvalidOperationException>(
            () => ILearner.Pipeline(first).Fit(new LearnerInput(Train, other)));

        Assert.Contains("validation data", error.Message);
        Assert.Empty(first.SeenTrain);
    }

    [Theory]
    [InlineData(typeof(float), ColumnKind.Number, true)]
    [InlineData(typeof(int?), ColumnKind.Number, true)]
    [InlineData(typeof(decimal), ColumnKind.Number, true)]
    [InlineData(typeof(bool), ColumnKind.Number, true)]
    [InlineData(typeof(object), ColumnKind.Number, true)]
    [InlineData(typeof(string), ColumnKind.Number, false)]
    [InlineData(typeof(char), ColumnKind.Number, false)]
    [InlineData(typeof(DateTime), ColumnKind.Number, false)]
    [InlineData(typeof(DayOfWeek), ColumnKind.Number, false)]
    [InlineData(typeof(float[]), ColumnKind.Number, false)]
    [InlineData(typeof(float[]), ColumnKind.Features, true)]
    [InlineData(typeof(double[]), ColumnKind.Features, false)]
    [InlineData(typeof(double), ColumnKind.Features, true)]
    [InlineData(typeof(string), ColumnKind.Text, true)]
    [InlineData(typeof(int), ColumnKind.Text, false)]
    [InlineData(typeof(byte[]), ColumnKind.Bytes, true)]
    [InlineData(typeof(byte), ColumnKind.Bytes, false)]
    [InlineData(typeof(Guid), ColumnKind.Any, true)]
    public void ColumnKinds_FollowWhatRowsCanRead(Type type, ColumnKind kind, bool accepted)
    {
        var schema = new Schema([new Column("C", new FieldType(type))]);
        Assert.Equal(accepted, new ColumnRequirement("C", kind).FindProblem(schema) is null);
    }

    [Fact]
    public void AVectorDeclaredByItsElementType_IsFeaturesAndNotANumber()
    {
        var schema = new Schema([new Column("C", FieldType.Vector<float>(3))]);
        Assert.Null(new ColumnRequirement("C", ColumnKind.Features).FindProblem(schema));
        Assert.Contains("Single[]", new ColumnRequirement("C", ColumnKind.Number).FindProblem(schema));
    }

    // ── Progress ───────────────────────────────────────────────

    [Fact]
    public async Task Progress_CarriesEveryLearnersEvents_AndCompletesOnce()
    {
        foreach (bool async in new[] { false, true })
        {
            var pipeline = ILearner.Pipeline(
                new ShiftByMax("a"), new NewSubjectEachTime(), ILearner.Pipeline(new ShiftByMax("b")), new ShiftByMax("c"));
            var observer = new Recorder();
            using var _ = pipeline.Progress.Subscribe(observer);

            if (async) await pipeline.FitAsync(Train); else pipeline.Fit(Train);

            Assert.Equal(["a", "b", "c", "completed"], observer.Log);
        }
    }

    [Fact]
    public void RepeatedFits_AreIndependent()
    {
        var step = new ShiftByMax("a");
        var pipeline = ILearner.Pipeline(step);
        var observer = new Recorder();
        using (pipeline.Progress.Subscribe(observer))
        {
            Assert.Equal([new Shift(3)], ((PipelineParameters)pipeline.Fit(Train).Parameters).Learners);
            Assert.Equal([new Shift(200)], ((PipelineParameters)pipeline.Fit(Validation).Parameters).Learners);
        }
        pipeline.Fit(Train);
        step.Fit(Train); // outside the pipeline

        Assert.Equal(["a", "completed", "a", "completed"], observer.Log);
        Assert.Equal(0, step.Subscribers);
    }

    [Fact]
    public async Task AFailingStep_ReportsAnError_AndLeavesNoSubscription()
    {
        foreach (bool async in new[] { false, true })
        {
            var step = new ShiftByMax("a");
            var never = new ShiftByMax("never");
            var pipeline = ILearner.Pipeline(step, new Spy(_ => throw new FormatException("bad")), never);
            var observer = new Recorder();
            using var _ = pipeline.Progress.Subscribe(observer);

            if (async) await Assert.ThrowsAsync<FormatException>(() => pipeline.FitAsync(Train));
            else Assert.Throws<FormatException>(() => pipeline.Fit(Train));

            Assert.Equal(["a", "FormatException"], observer.Log);
            Assert.Equal(0, step.Subscribers);
            Assert.Empty(never.SeenTrain);
        }
    }

    // ── Cancellation ───────────────────────────────────────────

    [Fact]
    public async Task Cancellation_BetweenSteps_StopsBeforeTheNextStep()
    {
        using var cancel = new CancellationTokenSource();
        var next = new ShiftByMax();
        var pipeline = ILearner.Pipeline(new Spy(_ => cancel.Cancel()), next);
        var observer = new Recorder();
        using var _ = pipeline.Progress.Subscribe(observer);

        var fit = pipeline.FitAsync(Train, cancel.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fit);
        Assert.True(fit.IsCanceled);
        Assert.Empty(next.SeenTrain);
        Assert.Equal(["OperationCanceledException"], observer.Log);
    }

    [Fact]
    public async Task Cancellation_ReachesTheRunningStep()
    {
        using var cancel = new CancellationTokenSource();
        var waiting = new WaitsForCancellation();

        var fit = ILearner.Pipeline(Add(1), waiting).FitAsync(Train, cancel.Token);
        await waiting.Started.Task;
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fit);
    }

    [Fact]
    public async Task Cancellation_StopsTheEarlierStepsWhileTheyAreRead()
    {
        using var cancel = new CancellationTokenSource();
        int mapped = 0;
        var cancelling = new LambdaTransform(row => { if (++mapped == 2) cancel.Cancel(); return row; }, s => s);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ILearner.Pipeline(cancelling, new ShiftByMax()).FitAsync(Train, cancel.Token));
        Assert.Equal(2, mapped);
    }

    [Fact]
    public void Cancellation_OfTheEnvironment_StopsAPlainFit()
    {
        using var cancel = new CancellationTokenSource();
        var environment = new DefaultExecutionEnvironment(cancellationToken: cancel.Token);
        var next = new ShiftByMax();

        Assert.ThrowsAny<OperationCanceledException>(() => ILearner
            .Pipeline(new Spy(_ => cancel.Cancel()), next).Fit(new LearnerInput(Train, Environment: environment)));
        Assert.Empty(next.SeenTrain);
    }

    // ── Helpers ────────────────────────────────────────────────

    private static ITransform Add(float amount) => new LambdaTransform(
        row => new DictionaryRow(row.Schema, new() { ["X"] = row.GetValue<float>("X") + amount }), s => s);

    private static float[] Read(IDataHandle data) => [.. TestHelpers.CollectFloatColumn(data, "X")];

    private sealed record Shift(float Amount) : ILearnedParameters;

    /// <summary>Adds the largest training value to X. Its fitted transform depends on nothing but the training data.</summary>
    private sealed class ShiftByMax(string? reports = null, int passes = 1) : ILearner, IRequiresColumns, IObservable<ProgressEvent>
    {
        private readonly ProgressSubject _progress = new();

        public List<float[]> SeenTrain { get; } = [];
        public List<float[]> SeenValidation { get; } = [];
        public IExecutionEnvironment? Environment { get; private set; }
        public bool IgnoresValidation { get; init; }
        public int Subscribers { get; private set; }

        public IObservable<ProgressEvent> Progress => this;
        public IEnumerable<ColumnRequirement> RequiredColumns => [new("X", ColumnKind.Number)];
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input)
        {
            float[] train = [];
            for (int i = 0; i < passes; i++)
                train = Read(input.TrainData);
            SeenTrain.Add(train);
            if (input.ValidationData is not null && !IgnoresValidation)
                SeenValidation.Add(Read(input.ValidationData));
            Environment = input.Environment;

            if (reports is not null)
                _progress.OnNext(new ProgressEvent { MetricName = reports });
            _progress.OnCompleted();
            return new Model(PipelineLearnerTests.Add(train.Max()), new Shift(train.Max()));
        }

        public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default) => Task.FromResult(Fit(input));

        public IDisposable Subscribe(IObserver<ProgressEvent> observer)
        {
            Subscribers++;
            return new Subscription(_progress.Subscribe(observer), () => Subscribers--);
        }

        private sealed class Subscription(IDisposable inner, Action ended) : IDisposable
        {
            public void Dispose() { inner.Dispose(); ended(); }
        }
    }

    private class Spy(Action<LearnerInput> onFit) : ILearner
    {
        public virtual IObservable<ProgressEvent> Progress { get; } = new ProgressSubject();
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input)
        {
            onFit(input);
            return new Model(PipelineLearnerTests.Add(0), new Shift(0));
        }
        public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default) => Task.Run(() => Fit(input));
    }

    private sealed class NewSubjectEachTime() : Spy(_ => { })
    {
        public override IObservable<ProgressEvent> Progress => new ProgressSubject();
    }

    private sealed class WaitsForCancellation : ILearner
    {
        public TaskCompletionSource Started { get; } = new();
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input) => throw new InvalidOperationException("FitAsync must be used.");
        public async Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        {
            Started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Not reached.");
        }
    }

    private sealed class Recorder : IObserver<ProgressEvent>
    {
        public List<string> Log { get; } = [];
        public void OnNext(ProgressEvent value) => Log.Add(value.MetricName!);
        public void OnCompleted() => Log.Add("completed");
        public void OnError(Exception error) => Log.Add(error.GetType().Name);
    }
}
