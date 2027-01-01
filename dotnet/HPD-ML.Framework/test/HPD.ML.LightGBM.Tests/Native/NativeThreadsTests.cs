namespace HPD.ML.LightGBM.Tests;

using HPD.ML.Abstractions;

/// <summary>
/// LightGBM has one thread count for the whole process, and a training whose count changes under it writes beyond
/// its buffers. Runs alone, since other trainings would take turns with the ones here.
/// </summary>
[CollectionDefinition(nameof(NativeThreadsTests), DisableParallelization = true)]
[Collection(nameof(NativeThreadsTests))]
public class NativeThreadsTests
{
    private static LightGbmLearner Learner(int threads)
        => new(options: TrainingData.Options(LightGbmObjective.Regression, 2) with { NumberOfThreads = threads });

    private static Thread Train(int threads)
    {
        var data = TrainingData.Create(LightGbmObjective.Regression);
        var thread = new Thread(() => Learner(threads).Fit(new LearnerInput(data))) { IsBackground = true };
        thread.Start();
        return thread;
    }

    /// <summary>Runs an action in the middle of a training with one thread.</summary>
    private static void DuringATraining(Action action)
    {
        var learner = Learner(1);
        bool ran = false;
        learner.Progress.Subscribe(new Observer(() =>
        {
            if (ran) return;
            ran = true;
            action();
        }));
        learner.Fit(new LearnerInput(TrainingData.Create(LightGbmObjective.Regression)));
        Assert.True(ran);
    }

    [NativeFact]
    public void AnotherThreadCount_Waits_UntilTheTrainingIsDone()
    {
        Thread? other = null;
        DuringATraining(() =>
        {
            other = Train(threads: 2);
            Assert.False(other.Join(TimeSpan.FromSeconds(1)), "Trained with 2 threads beside a training with 1.");
        });
        Assert.True(other!.Join(TimeSpan.FromSeconds(30)));
    }

    [NativeFact]
    public void TheSameThreadCount_TrainsAtTheSameTime()
        => DuringATraining(() => Assert.True(Train(threads: 1).Join(TimeSpan.FromSeconds(30))));

    [NativeFact]
    public void Waiting_CanBeCancelled()
        => DuringATraining(() =>
        {
            Exception? error = null;
            var other = new Thread(() =>
            {
                using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                error = Record.Exception(() => Learner(2).Fit(
                    new LearnerInput(TrainingData.Create(LightGbmObjective.Regression)), source.Token));
            }) { IsBackground = true };
            other.Start();
            Assert.True(other.Join(TimeSpan.FromSeconds(30)));
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        });

    private sealed class Observer(Action onNext) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => onNext();
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
