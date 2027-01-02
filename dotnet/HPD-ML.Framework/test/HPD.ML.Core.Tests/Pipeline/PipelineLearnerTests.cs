namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Tests.Shared;

/// <summary>The rules of pipelines, shown with small learners that record what they are given.</summary>
public class PipelineLearnerTests
{
    private static readonly IDataHandle Train = Table.From(("X", new[] { 1f, 2f, 3f }));
    private static readonly IDataHandle Validation = Table.From(("X", new[] { 100f, 200f }));

    // ── Composition ────────────────────────────────────────────

    [Fact]
    public void EachLearner_IsFittedOnTheOutputOfTheEarlierSteps()
    {
        var first = new ShiftByMax();
        var second = new ShiftByMax();

        var model = (first | Add(10) | second).Fit(Train);

        Assert.Equal([1f, 2f, 3f], first.SeenTrain.Single());
        Assert.Equal([14f, 15f, 16f], second.SeenTrain.Single()); // + 3, + 10
        Assert.Equal([30f, 31f, 32f], Read(model.Apply(Train)));  // + 16
    }

    [Fact]
    public void Model_HasAComposedTransform_AndTheLearnersParameters()
    {
        var model = (new ShiftByMax() | Add(10) | new ShiftByMax()).Fit(Train);

        Assert.Equal(3, Assert.IsType<ComposedTransform>(model.Transform).Transforms.Count);
        Assert.Equal([new Shift(3), new Shift(16)], Assert.IsType<PipelineParameters>(model.Parameters).Learners);
    }

    [Fact]
    public void Transforms_JoinIntoATransform()
    {
        ITransform added = Add(10) | Add(100) | Add(1000);

        Assert.Equal([1111f, 1112f, 1113f], Read(added.Apply(Train)));
        Assert.Equal(3, Assert.IsType<ComposedTransform>(added).Transforms.Count);
    }

    /// <summary>However the steps are grouped, they are the same steps in the same places.</summary>
    [Fact]
    public void Steps_AreFlat()
    {
        ILearner[] same =
        [
            new ShiftByMax() | Add(10) | Add(20) | new ShiftByMax() | Add(30),
            new ShiftByMax() | (Add(10) | (Add(20) | (new ShiftByMax() | Add(30)))),
            (new ShiftByMax() | Add(10)) | ((Add(20) | new ShiftByMax()) | Add(30)),
            new ShiftByMax() | (Add(10) | Add(20)) | (new ShiftByMax() | Add(30)),
            new ShiftByMax() | new ComposedTransform([new ComposedTransform([Add(10)]), Add(20)]) | new ShiftByMax() | Add(30),
        ];

        Assert.All(same, pipeline =>
        {
            var model = pipeline.Fit(Train);
            Assert.Equal([100f, 101f, 102f], Read(model.Apply(Train))); // + 3, + 10, + 20, + 36, + 30
            Assert.Equal(5, ((ComposedTransform)model.Transform).Transforms.Count);
            Assert.Equal([new Shift(3), new Shift(36)], ((PipelineParameters)model.Parameters).Learners);
        });
    }

    [Fact]
    public void AnErrorInAGroupedStep_GivesItsPlaceInTheWholePipeline()
    {
        var missing = new ColumnCopyTransform("Nope", "Copy");
        ILearner[] wrong =
        [
            new ShiftByMax() | missing | Add(1),
            new ShiftByMax() | (missing | Add(1)),
            new ShiftByMax() | (missing | new ShiftByMax()),
        ];

        Assert.All(wrong, pipeline => Assert.Contains("step 2 (ColumnCopyTransform)",
            Assert.Throws<InvalidOperationException>(() => pipeline.Fit(Train)).Message));
    }

    [Fact]
    public void Joining_ChangesNoOperand()
    {
        var p = new ShiftByMax() | Add(10);
        var q = p | Add(100);
        var r = p | new ShiftByMax();
        ITransform t = Add(1) | Add(2), u = t | Add(3);

        Assert.Equal([14f, 15f, 16f], Read(p.Fit(Train).Apply(Train)));
        Assert.Equal([114f, 115f, 116f], Read(q.Fit(Train).Apply(Train)));
        Assert.Equal([30f, 31f, 32f], Read(r.Fit(Train).Apply(Train)));
        Assert.Equal([4f, 5f, 6f], Read(t.Apply(Train)));
        Assert.Equal([7f, 8f, 9f], Read(u.Apply(Train)));
    }

    [Fact]
    public void CollectedSteps_AreJoinedWithAggregate()
    {
        List<ILearner> learners = [new ShiftByMax(), Add(10) | new ShiftByMax(), new ShiftByMax()];
        List<ITransform> transforms = [Add(1), Add(2), Add(3)];

        var model = learners.Aggregate((a, b) => a | b).Fit(Train);

        Assert.Equal([new Shift(3), new Shift(16), new Shift(32)], ((PipelineParameters)model.Parameters).Learners);
        Assert.Equal([7f, 8f, 9f], Read(transforms.Aggregate((a, b) => a | b).Apply(Train)));
        Assert.Same(learners[0], learners.Take(1).Aggregate((a, b) => a | b));
    }

    [Fact]
    public void ANullStep_Throws_AndIsLocated()
    {
        ILearner learner = new ShiftByMax();
        var joins = new (int Step, Action Join)[]
        {
            (1, () => _ = (ILearner)null! | learner), (1, () => _ = (ITransform)null! | learner),
            (1, () => _ = (ILearner)null! | Add(1)), (1, () => _ = (ITransform)null! | Add(1)),
            (2, () => _ = learner | (ILearner)null!), (2, () => _ = learner | (ITransform)null!),
            (2, () => _ = Add(1) | (ILearner)null!), (2, () => _ = Add(1) | (ITransform)null!),
            (4, () => _ = learner | (Add(1) | Add(1)) | (ITransform)null!),
        };

        Assert.All(joins, j => Assert.Contains(
            $"Pipeline step {j.Step} is null", Assert.Throws<ArgumentNullException>(j.Join).Message));
    }

    // ── Continued training ─────────────────────────────────────

    [Fact]
    public async Task From_KeepsTheEarlierSteps_AndContinuesTheLastLearner()
    {
        foreach (bool async in new[] { false, true })
        {
            var first = new ShiftByMax("first");
            var last = new ShiftByMax("last");
            var pipeline = first | Add(10) | last | Add(1);
            var old = pipeline.Fit(Train); // + 3, + 10, + 16, + 1
            var observer = new Recorder();
            using var _ = pipeline.Progress.Subscribe(observer);

            var model = async
                ? await pipeline.FitAsync(Validation, validation: Train, from: old)
                : pipeline.Fit(Validation, validation: Train, from: old);

            Assert.Single(first.SeenTrain); // the first time only
            Assert.Equal([113f, 213f], last.SeenTrain[1]);
            Assert.Equal([14f, 15f, 16f], last.SeenValidation.Single());
            Assert.Equal(new Shift(16), last.Initial!.Parameters);
            Assert.Same(((ComposedTransform)old.Transform).Transforms[2], last.Initial.Transform);
            Assert.Same(((ComposedTransform)old.Transform).Transforms[0], ((ComposedTransform)model.Transform).Transforms[0]);
            Assert.Equal([new Shift(3), new Shift(213)], ((PipelineParameters)model.Parameters).Learners);
            Assert.Equal([228f, 229f, 230f], Read(model.Apply(Train))); // + 3, + 10, + 213, + 1
            Assert.Equal(["last", "completed"], observer.Log);
        }
    }

    /// <summary>Nothing in a transform step was fitted, so a changed one is used and not dropped without a word.</summary>
    [Fact]
    public void From_TakesTransformSteps_FromThePipeline()
    {
        var last = new ShiftByMax();
        var old = (new ShiftByMax() | Add(10) | new ShiftByMax() | Add(1)).Fit(Train);

        var model = (new ShiftByMax() | Add(20) | last | Add(2)).Fit(Train, from: old);

        Assert.Equal([24f, 25f, 26f], last.SeenTrain.Single());  // + 3, + 20
        Assert.Equal([52f, 53f, 54f], Read(model.Apply(Train))); // + 26, + 2
    }

    [Fact]
    public void From_ReusesAFittedTransform_ThatIsAlsoALearner()
    {
        var both = new TransformAndLearner();
        int fits = 0;
        var first = new Spy(_ => fits++) { Gives = both };
        var pipeline = first | new ShiftByMax();

        var model = pipeline.Fit(Validation, from: pipeline.Fit(Train));

        Assert.Equal(1, fits);
        Assert.Same(both, ((ComposedTransform)model.Transform).Transforms[0]);
        Assert.Equal([new Shift(0), new Shift(200)], ((PipelineParameters)model.Parameters).Learners);
    }

    [Fact]
    public void From_AModelThatNoPipelineGave_IsRefused()
    {
        var step = new ShiftByMax();

        var error = Assert.Throws<NotSupportedException>(() => (step | Add(1)).Fit(Train, from: new ShiftByMax().Fit(Train)));

        Assert.Contains("LambdaTransform and Shift", error.Message);
        Assert.Empty(step.SeenTrain);
    }

    [Fact]
    public void From_AModelOfOtherSteps_NamesTheFirstDifference()
    {
        var old = (new ShiftByMax() | new ColumnCopyTransform("X", "Y") | new ShiftByMax()).Fit(Train);
        var last = new ShiftByMax();

        void AssertDifferent(ILearner pipeline, IModel model, string difference)
        {
            var error = Assert.Throws<InvalidOperationException>(() => pipeline.Fit(Train, from: model));
            Assert.Contains($"same steps as this pipeline: {difference}. Use the steps", error.Message);
        }

        AssertDifferent(new ShiftByMax() | last, old, "the pipeline has 2 steps, but the model has 3");
        AssertDifferent(new ShiftByMax() | Add(1) | last, old, "step 2 is LambdaTransform, but ColumnCopyTransform in the model");
        AssertDifferent(new ShiftByMax() | new ColumnCopyTransform("Z", "Y") | last, old,
            "step 2 (ColumnCopyTransform) reads Z, but X in the model");
        AssertDifferent(new ShiftByMax() | new ColumnCopyTransform("X", "Y") | last,
            new Model(old.Transform, new PipelineParameters([new Shift(1)]), Contract: null),
            "the pipeline has 2 learners, but the model has the parameters of 1");
        Assert.Empty(last.SeenTrain);
    }

    // ── Inputs of the steps ────────────────────────────────────

    [Fact]
    public async Task ValidationData_GoesThroughTheFittedSteps_AndIsNotFittedOn()
    {
        foreach (bool async in new[] { false, true })
        {
            var first = new ShiftByMax();
            var last = new ShiftByMax();
            var pipeline = first | Add(10) | last;

            var model = async
                ? await pipeline.FitAsync(Train, validation: Validation)
                : pipeline.Fit(Train, validation: Validation);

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

        (first | (Add(1) | inner)).Fit(new LearnerInput(Train, Environment: environment));

        Assert.Same(environment, first.Environment);
        Assert.Same(environment, inner.Environment);
    }

    [Fact]
    public void ALearnerThatReadsManyTimes_DoesNotRepeatTheEarlierSteps()
    {
        int mapped = 0;
        var counting = new LambdaTransform(batch => { mapped += batch.Rows; return batch.Retain(); }, s => s);

        (counting | new ShiftByMax(passes: 20) | new ShiftByMax(passes: 20)).Fit(Train);

        Assert.Equal(3, mapped);
    }

    [Fact]
    public void ValidationData_ThatNoLearnerReads_IsNotComputed()
    {
        int mapped = 0;
        var counting = new LambdaTransform(batch => { mapped += batch.Rows; return batch.Retain(); }, s => s);
        var step = new ShiftByMax { IgnoresValidation = true };

        (counting | step | step).Fit(Train, Validation);

        Assert.Equal(3, mapped);
    }

    [Fact]
    public void Learners_SeeTheExactValues_OfTheEarlierSteps()
    {
        // A missing whole number, and a vector.
        int?[] counts = [1, null, 3];
        var vectors = new[] { new[] { 1f, 2f }, [3f, 4f], [5f, 6f] };
        var data = Table.From(("Count", counts), ("V", vectors));
        var seen = new List<object?[]>();
        var spy = new Spy(input => seen = input.TrainData.AllRows());

        (new LambdaTransform(b => b.Retain(), s => s) | spy).Fit(data);

        Assert.Equal([[1, vectors[0]], [null, vectors[1]], [3, vectors[2]]], seen);
    }

    // ── Schema errors ──────────────────────────────────────────

    [Fact]
    public async Task AMissingColumn_FailsBeforeAnyStepIsFitted_AndNamesStepAndColumn()
    {
        var first = new ShiftByMax();
        var pipeline = first | new ColumnRenameTransform("X", "Y") | new ShiftByMax();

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
        var data = Table.From(("X", new[] { 1f }), ("Name", new[] { "a" }));

        var error = Assert.Throws<InvalidOperationException>(() => (
            first | ColumnSelectTransform.Keep("Name") | new ColumnRenameTransform("Name", "X") | new ShiftByMax()).Fit(data));

        Assert.Contains("step 4 (ShiftByMax)", error.Message);
        Assert.Contains("'X' holds Text, but a number is needed", error.Message);
        Assert.Empty(first.SeenTrain);
    }

    [Fact]
    public void AStepWithoutDeclaredColumns_IsCheckedByItsOwnSchemaCheck()
    {
        var own = new LambdaTransform(r => r.Retain(), _ => throw new ArgumentException("no such thing"));

        var error = Assert.Throws<InvalidOperationException>(() => (new ShiftByMax() | own).Fit(Train));

        Assert.Contains("step 2 (LambdaTransform)", error.Message);
        Assert.Contains("no such thing", error.Message);
        Assert.IsType<ArgumentException>(error.InnerException);
    }

    [Fact]
    public void ValidationData_IsCheckedBeforeAnyStepIsFitted()
    {
        var first = new ShiftByMax();
        var other = Table.From(("Z", new[] { 1f }));

        var error = Assert.Throws<InvalidOperationException>(
            () => (first | Add(1)).Fit(Train, validation: other));

        Assert.Contains("validation data", error.Message);
        Assert.Empty(first.SeenTrain);
    }

    public static TheoryData<DataKind, ColumnKind, bool> Kinds => new()
    {
        { DataKind.Float32, ColumnKind.Number, true }, { DataKind.Decimal, ColumnKind.Number, true },
        { DataKind.Bool, ColumnKind.Number, true }, { DataKind.Text, ColumnKind.Number, false },
        { DataKind.Timestamp, ColumnKind.Number, false }, { DataKind.Vector, ColumnKind.Number, false },
        { DataKind.Vector, ColumnKind.Features, true }, { DataKind.List, ColumnKind.Features, true },
        { DataKind.Float64, ColumnKind.Features, true }, { DataKind.Sparse, ColumnKind.Features, false },
        { DataKind.Sparse, ColumnKind.SparseFeatures, true }, { DataKind.Text, ColumnKind.Text, true },
        { DataKind.Categorical, ColumnKind.Text, true }, { DataKind.Int32, ColumnKind.Text, false },
        { DataKind.Categorical, ColumnKind.Id, true }, { DataKind.Int64, ColumnKind.Id, true },
        { DataKind.Float32, ColumnKind.Id, false }, { DataKind.Bytes, ColumnKind.File, true },
        { DataKind.Large, ColumnKind.File, true }, { DataKind.Text, ColumnKind.File, true },
        { DataKind.UInt8, ColumnKind.File, false }, { DataKind.Uuid, ColumnKind.Any, true },
    };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ColumnKinds_FollowWhatCanBeRead(DataKind held, ColumnKind kind, bool accepted)
    {
        var type = held switch
        {
            DataKind.Float32 => DataType.Float32,
            DataKind.Float64 => DataType.Float64,
            DataKind.Int32 => DataType.Int32,
            DataKind.Int64 => DataType.Int64,
            DataKind.UInt8 => DataType.UInt8,
            DataKind.Bool => DataType.Bool,
            DataKind.Text => DataType.Text,
            DataKind.Bytes => DataType.Bytes,
            DataKind.Uuid => DataType.Uuid,
            DataKind.Decimal => DataType.Decimal(10, 2),
            DataKind.Timestamp => DataType.Timestamp(TimeUnit.Second),
            DataKind.Vector => DataType.Vector(DataType.Float32, 3),
            DataKind.List => DataType.List(DataType.Float32),
            DataKind.Sparse => DataType.Sparse(DataType.Float32, 3),
            DataKind.Categorical => DataType.Categorical(new("a")),
            _ => DataType.Large(DataType.Bytes)
        };
        var schema = new DataSchema(new DataField("C", type));

        var problem = new ColumnRequirement("C", kind).FindProblem(schema);

        Assert.Equal(accepted, problem is null);
        if (problem is not null)
            Assert.Contains($"'C' holds {type}", problem);
    }

    // ── Progress ───────────────────────────────────────────────

    [Fact]
    public async Task Progress_CarriesEveryLearnersEvents_AndCompletesOnce()
    {
        foreach (bool async in new[] { false, true })
        {
            var pipeline = new ShiftByMax("a") | new NewSubjectEachTime() | (new ShiftByMax("b") | new ShiftByMax("c"));
            var observer = new Recorder();
            using var _ = pipeline.Progress.Subscribe(observer);

            if (async) await pipeline.FitAsync(Train); else pipeline.Fit(Train);

            Assert.Equal(["a", "b", "c", "completed"], observer.Log);
        }
    }

    [Fact]
    public void Progress_OfAJoinedPipeline_IsReportedByTheWholeOne()
    {
        var part = new ShiftByMax("a") | Add(1);
        var whole = part | new ShiftByMax("b");
        Recorder ofPart = new(), ofWhole = new();
        using var _ = part.Progress.Subscribe(ofPart);
        using var __ = whole.Progress.Subscribe(ofWhole);

        whole.Fit(Train);

        Assert.Empty(ofPart.Log);
        Assert.Equal(["a", "b", "completed"], ofWhole.Log);
    }

    [Fact]
    public void RepeatedFits_AreIndependent()
    {
        var step = new ShiftByMax("a");
        var pipeline = step | Add(1);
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
            var pipeline = step | new Spy(_ => throw new FormatException("bad")) | never;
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
        var pipeline = new Spy(_ => cancel.Cancel()) | next;
        var observer = new Recorder();
        using var _ = pipeline.Progress.Subscribe(observer);

        var fit = pipeline.FitAsync(Train, ct: cancel.Token);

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

        var fit = (Add(1) | waiting).FitAsync(Train, ct: cancel.Token);
        await waiting.Started.Task;
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fit);
    }

    [Fact]
    public async Task Cancellation_StopsTheEarlierStepsWhileTheyAreRead()
    {
        using var cancel = new CancellationTokenSource();
        int mapped = 0;
        var cancelling = new LambdaTransform(batch => { if (++mapped == 2) cancel.Cancel(); return batch.Retain(); }, s => s);
        // Three batches of a row each.
        var rows = Table.From(("X", new[] { 1f })).Concat(Table.From(("X", new[] { 2f }))).Concat(Table.From(("X", new[] { 3f })));
        // One thread: with more, the third batch may be in the making already when the second cancels.
        // The reader has no token of its own, so only the pipeline's can stop it.
        var reads = new Spy(input =>
        {
            foreach (var batch in input.TrainData.Batches(new() { Threads = 1 }))
                batch.Dispose();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => (cancelling | reads).FitAsync(rows, ct: cancel.Token));
        Assert.Equal(2, mapped);
    }

    [Fact]
    public void Cancellation_StopsAPlainFit()
    {
        using var cancel = new CancellationTokenSource();
        var next = new ShiftByMax();

        Assert.ThrowsAny<OperationCanceledException>(() => (new Spy(_ => cancel.Cancel()) | next)
            .Fit(Train, ct: cancel.Token));
        Assert.Empty(next.SeenTrain);
    }

    // ── Helpers ────────────────────────────────────────────────

    private static ITransform Add(float amount) => new LambdaTransform(
        batch => new(batch.Schema, [ColumnData.From<float>([.. batch.ReadSingles("X").Select(x => x + amount)])]), s => s);

    private static float[] Read(IDataHandle data) => [.. TestHelpers.CollectFloatColumn(data, "X")];

    private sealed record Shift(float Amount) : ILearnedParameters;

    /// <summary>Adds the largest training value to X. Its fitted transform depends on nothing but the training data.</summary>
    private sealed class ShiftByMax(string? reports = null, int passes = 1) : ILearner, IRequiresColumns, IObservable<ProgressEvent>
    {
        public bool LearnsFromLabels => false;
        private readonly ProgressSubject _progress = new();

        public List<float[]> SeenTrain { get; } = [];
        public List<float[]> SeenValidation { get; } = [];
        public IExecutionEnvironment? Environment { get; private set; }
        public IModel? Initial { get; private set; }
        public bool IgnoresValidation { get; init; }
        public int Subscribers { get; private set; }

        public IObservable<ProgressEvent> Progress => this;
        public IEnumerable<ColumnRequirement> RequiredColumns => [new("X", ColumnKind.Number)];
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            float[] train = [];
            for (int i = 0; i < passes; i++)
                train = Read(input.TrainData);
            SeenTrain.Add(train);
            if (input.ValidationData is not null && !IgnoresValidation)
                SeenValidation.Add(Read(input.ValidationData));
            Environment = input.Environment;
            Initial = input.InitialModel;

            if (reports is not null)
                _progress.OnNext(new ProgressEvent { MetricName = reports });
            _progress.OnCompleted();
            return new Model(PipelineLearnerTests.Add(train.Max()), new Shift(train.Max()), Contract: null);
        }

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
        public bool LearnsFromLabels => false;
        public ITransform Gives { get; init; } = PipelineLearnerTests.Add(0);
        public virtual IObservable<ProgressEvent> Progress { get; } = new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            onFit(input);
            return new Model(Gives, new Shift(0), Contract: null);
        }
    }

    private sealed class TransformAndLearner() : Spy(_ => throw new InvalidOperationException("Fitted again.")), ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = true };
        public IDataHandle Apply(IDataHandle input) => input;
    }

    private sealed class NewSubjectEachTime() : Spy(_ => { })
    {
        public override IObservable<ProgressEvent> Progress => new ProgressSubject();
    }

    private sealed class WaitsForCancellation : ILearner
    {
        public bool LearnsFromLabels => false;
        public TaskCompletionSource Started { get; } = new();
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Started.SetResult();
            ct.WaitHandle.WaitOne();
            ct.ThrowIfCancellationRequested();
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
