namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Tests.Shared;

/// <summary>Folds that train at the same time give what folds give that train one after the other.</summary>
public class ParallelFoldTests
{
    private static readonly float[] Keys = [.. Enumerable.Range(0, 100).Select(i => (float)i)];
    private static readonly IDataHandle Train = Table.From(("Key", Keys), ("Label", Keys.Select(k => k % 7).ToArray()));
    private static readonly int Together = Math.Min(5, Environment.ProcessorCount);

    private static float[] Scores(ILearner step)
    {
        var result = ((IFitTransform)(step | (ITransform)new ColumnCopyTransform("Score", "Copy")))
            .FitTransform(new LearnerInput(Train));
        return [.. TestHelpers.CollectFloatColumn(result.TrainOutput, "Copy")];
    }

    [Fact]
    public void FoldsTrainTogether_AndGiveTheSameBitsAsOneAtATime()
    {
        var alone = new Slow();
        var together = new Slow { Meet = Together };
        CrossFitting.FreeMemoryInTests.Value = long.MaxValue;

        var expected = Scores(alone.CrossFit(atOnce: 1));
        var scores = Scores(together);

        Assert.Equal(expected.Select(BitConverter.SingleToInt32Bits), scores.Select(BitConverter.SingleToInt32Bits));
        Assert.Equal(1, alone.Peak);
        Assert.Equal(Together, together.Peak);
    }

    [Fact]
    public void TheNumberOfFoldsAtOnceCanBeLimited_AndALearnerThatDoesNotSayHasOne()
    {
        var two = new Slow { Meet = Math.Min(2, Together) };
        var silent = new Slow { Most = 1 };
        CrossFitting.FreeMemoryInTests.Value = long.MaxValue;

        Scores(two.CrossFit(atOnce: 2));
        Scores(silent);

        Assert.Equal(Math.Min(2, Together), two.Peak);
        Assert.Equal(1, silent.Peak);
        Assert.Throws<ArgumentOutOfRangeException>(() => two.CrossFit(atOnce: 0));
    }

    [Theory]
    [InlineData(5, 100, 8, 1_000, 1_000_000, 5)]
    [InlineData(5, 2, 8, 1_000, 1_000_000, 2)]
    [InlineData(10, 100, 4, 1_000, 1_000_000, 4)]
    [InlineData(5, 100, 8, 1_000, 6_000, 3)]
    [InlineData(5, 100, 8, 1_000, 10, 1)]
    [InlineData(5, 100, 8, 1_000, -10, 1)]
    public void FoldsAtOnce_AreBoundedByTheProcessorsAndTheMemory(
        int folds, int most, int processors, long bytes, long free, int expected)
        => Assert.Equal(expected, CrossFitting.AtOnce(folds, most, processors, bytes, free));

    [Fact]
    public void ProgressIsToldFoldByFold_AsWithOneAtATime()
    {
        List<string> Log(int? atOnce)
        {
            var learner = new Slow();
            var log = new Log();
            using (learner.Progress.Subscribe(log))
                Scores(learner.CrossFit(atOnce: atOnce));
            return log.Lines;
        }

        var expected = Log(1);

        Assert.Equal(expected, Log(null));
        Assert.Equal(6 * 4, expected.Count); // three reports and a completion of each of six fits
    }

    [Fact]
    public void TheErrorIsThatOfTheFirstFoldThatFails_AndNothingOfLaterFoldsIsTold()
    {
        // Fold 4 (the later one) fails at once, fold 2 only after its work.
        (string Message, List<string> Log) Run(int? atOnce)
        {
            var learner = new Slow { Fails = fold => fold is 2 or 4 };
            var log = new Log();
            using var subscription = learner.Progress.Subscribe(log);
            var error = Assert.Throws<InvalidOperationException>(() => Scores(learner.CrossFit(atOnce: atOnce)));
            return (error.Message, log.Lines);
        }

        var (message, log) = Run(1);
        var (parallel, parallelLog) = Run(null);

        Assert.Contains("fold 2 of 5", message);
        Assert.Equal(message, parallel);
        Assert.Equal(log, parallelLog);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void CancellingStopsAllFolds(int? atOnce)
    {
        using var stop = new CancellationTokenSource();
        var learner = new Slow { OnFold = fold => { if (fold == 1) stop.Cancel(); } };

        Assert.ThrowsAny<OperationCanceledException>(
            () => ((IFitTransform)(learner.CrossFit(atOnce: atOnce) | (ITransform)new ColumnCopyTransform("Score", "Copy")))
                .FitTransform(new LearnerInput(Train), stop.Token));

        Assert.Equal(0, learner.Running);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(null)]
    public void WhatAnObserverThrows_FailsTheFit(int? atOnce)
    {
        var learner = new Slow();
        int told = 0;
        using var subscription = learner.Progress.Subscribe(new Throws(() => ++told == 11)); // in the third fold

        var error = Assert.Throws<InvalidOperationException>(() => Scores(learner.CrossFit(atOnce: atOnce)));

        Assert.Contains("fold 3 of 5 failed: The observer broke.", error.Message);
    }

    [Fact]
    public void ALearnerThatGivesItsOwnTrainingOutput_IsNotCrossFittedUnlessAsked()
    {
        var own = new Own();
        var asked = new Own();

        Assert.All(Scores(own), score => Assert.Equal(-1f, score));
        Assert.All(Scores(asked.CrossFit()), score => Assert.Equal(1f, score));
        Assert.Equal((1, 6), (own.Fits, asked.Fits));
    }

    private sealed class Own : IFitTransform
    {
        public int Fits;
        public bool LearnsFromLabels => true;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float32));

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Fits++;
            return new Model(new Constant(1), new Nothing(), input.TrainData.Schema);
        }

        public FitTransformResult FitTransform(LearnerInput input, CancellationToken ct = default)
            => new(Fit(input, ct), new Constant(-1).Apply(input.TrainData));
    }

    /// <summary>Scores every row with the mean of the labels it saw, after folds have had time to overlap.</summary>
    private sealed class Slow : IFoldAware
    {
        private readonly ProgressSubject _progress = new();
        private readonly Lock _gate = new();
        private readonly Dictionary<float, int> _folds = [];

        public int Running, Peak;
        public int Most { get; init; } = int.MaxValue;
        /// <summary>No fold goes on before this many have been running at once, however late their threads start.</summary>
        public int Meet { get; init; } = 1;
        private readonly ManualResetEventSlim _met = new();
        public Func<int, bool> Fails { get; init; } = _ => false;
        public Action<int> OnFold { get; init; } = _ => { };

        public bool LearnsFromLabels => true;
        public int MostFoldsAtOnce => Most;
        public IObservable<ProgressEvent> Progress => _progress;
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float32));

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            var keys = TestHelpers.CollectFloatColumn(input.TrainData, "Key").ToArray();
            var labels = TestHelpers.CollectFloatColumn(input.TrainData, "Label").ToArray();
            int fold = keys.Length == Keys.Length ? 0 : FoldOf(keys);
            if (fold > 0)
            {
                lock (_gate)
                {
                    Peak = Math.Max(Peak, ++Running);
                    if (Running >= Meet)
                        _met.Set();
                }
            }
            try
            {
                if (fold > 0)
                {
                    // If they never meet, Peak shows it; the wait only keeps the test from hanging.
                    if (!_met.Wait(TimeSpan.FromSeconds(30), ct))
                        _met.Set();
                    OnFold(fold);
                }
                // Later folds finish sooner.
                for (int step = 0; step < 3; step++)
                {
                    if (fold == 4 && Fails(fold))
                        throw new InvalidOperationException("Fold 4 broke.");
                    if (fold > 0)
                        ct.WaitHandle.WaitOne(20 * (6 - fold));
                    ct.ThrowIfCancellationRequested();
                    _progress.OnNext(new ProgressEvent { Epoch = step, MetricValue = keys.Sum() });
                }
                if (Fails(fold))
                    throw new InvalidOperationException($"Fold {fold} broke.");
                _progress.OnCompleted();
                return new Model(new Constant(labels.Average()), new Nothing(), input.TrainData.Schema);
            }
            finally
            {
                if (fold > 0)
                {
                    lock (_gate)
                        Running--;
                }
            }
        }

        // The folds are told apart by the first row that they do not see, and numbered as that row's fold is.
        private int FoldOf(float[] keys)
        {
            var folds = Train.Folds(5, seed: 0, by: null).ToList();
            var seen = keys.ToHashSet();
            return 1 + folds.FindIndex(f => TestHelpers.CollectFloatColumn(f.Test, "Key").All(k => !seen.Contains(k)));
        }
    }

    private sealed class Constant(float value) : ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = true };
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float32));

        public IDataHandle Apply(IDataHandle input) => input.Compute("Score", DataType.Float32, batch =>
        {
            var scores = new float[batch.Column<float>("Key").Values.Length];
            Array.Fill(scores, value);
            return ColumnData.From<float>(scores);
        });
    }

    private sealed class Log : IObserver<ProgressEvent>
    {
        public List<string> Lines { get; } = [];
        public void OnNext(ProgressEvent value) => Lines.Add($"{value.MetricValue} {value.Epoch}");
        public void OnCompleted() => Lines.Add("done");
        public void OnError(Exception error) => Lines.Add(error.Message);
    }

    private sealed class Throws(Func<bool> now) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value)
        {
            if (now())
                throw new InvalidOperationException("The observer broke.");
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private sealed record Nothing : ILearnedParameters;
}
