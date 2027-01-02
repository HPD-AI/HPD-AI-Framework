namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Tests.Shared;

/// <summary>A step whose output depends on the labels gives its own training output, and the pipeline uses it.</summary>
public class FitTransformTests
{
    // Every row has a key of its own and the labels are noise, so an encoding that is honest knows nothing of a row's label.
    private static readonly float[] Keys = [.. Enumerable.Range(0, 50).Select(i => (float)i)];
    private static readonly float[] Labels = [.. Keys.Select(k => (float)((int)k * 7919 % 101))];
    private static readonly IDataHandle Train = Table.From(("Key", Keys), ("Label", Labels));

    /// <summary>What the leak is: the model's own answer to a training row is that row's label.</summary>
    [Fact]
    public void AStepAppliedToItsTrainingRows_ShowsTheNextLearnerTheLabels()
    {
        var seen = new Recorder("Encoded");

        (new Plain(new TargetMean()).WithoutCrossFit() | (ILearner)seen).Fit(Train);

        Assert.Equal(Labels, seen.Seen!);

        // Left to itself, it says that it learns from labels, and is cross-fitted.
        (new Plain(new TargetMean()) | (ILearner)seen).Fit(Train);
        Assert.NotEqual(Labels, seen.Seen!);
    }

    [Fact]
    public void AStepThatGivesItsTrainingOutput_IsUsed_AndLaterStepsDoNotSeeTheLabels()
    {
        var seen = new Recorder("Encoded");
        var validation = Table.From(("Key", new[] { 3f }), ("Label", new[] { 0f }));

        var model = (new TargetMean() | (ILearner)seen).Fit(Train, validation);

        Assert.Equal(LeftOut(), seen.Seen);
        Assert.DoesNotContain(Enumerable.Range(0, 50), i => seen.Seen![i] == Labels[i]);
        // Rows that were not trained on, and rows predicted later, get what the model knows.
        Assert.Equal([Labels[3]], seen.SeenValidation);
        Assert.Equal(Labels, Read(model.Apply(Train), "Encoded"));
    }

    [Fact]
    public void TheTrainingOutput_GoesThroughTransformsAndFurtherLearners_AlsoInsideAnotherPipeline()
    {
        var seen = new Recorder("Copy");
        IFitTransform encode = (IFitTransform)(new TargetMean() | (ITransform)new ColumnCopyTransform("Encoded", "Copy"));

        (encode | new Recorder("Copy") | (ILearner)seen).Fit(Train);
        Assert.Equal(LeftOut(), seen.Seen);

        var result = encode.FitTransform(new LearnerInput(Train));
        Assert.Equal(LeftOut(), Read(result.TrainOutput, "Copy"));
        Assert.Equal(Labels, Read(result.Model.Apply(Train), "Copy"));
    }

    [Fact]
    public void CrossValidationFolds_UseItToo()
    {
        var seen = new Recorder("Encoded");
        var learner = new TargetMean() | (ILearner)seen;

        foreach (var (train, _) in Train.FoldsFor(learner, 5, by: null, seed: 1))
        {
            learner.Fit(train);
            var labels = Read(train, "Label");
            Assert.DoesNotContain(Enumerable.Range(0, labels.Length), i => seen.Seen![i] == labels[i]);
        }
    }

    [Fact]
    public void ATrainingOutputOfOtherRowsOrColumns_IsRefused()
    {
        var short_ = (new TargetMean(_ => Table.From(("Key", new[] { 1f }), ("Label", new[] { 1f }), ("Encoded", new[] { 1f })))
            | (ILearner)new Recorder("Encoded"));
        var other = (new TargetMean(rows => rows) | (ILearner)new Recorder("Encoded"));

        Assert.Contains("1 rows for 50", Assert.Throws<InvalidOperationException>(() => short_.Fit(Train)).Message);
        Assert.Contains("other columns", Assert.Throws<InvalidOperationException>(() => other.Fit(Train)).Message);
    }

    /// <summary>The mean label of the other rows.</summary>
    private static float[] LeftOut() => [.. Labels.Select(l => (float)((Labels.Sum(x => (double)x) - l) / (Labels.Length - 1)))];

    private static float[] Read(IDataHandle data, string column)
    {
        var values = new List<float>();
        foreach (var batch in data.Batches(new() { Columns = [column] }))
            using (batch)
                values.AddRange(batch.Column<float>(column).Values);
        return [.. values];
    }

    /// <summary>The mean label of a row's key; of its training rows, the mean of the other rows (all keys are unseen then).</summary>
    private sealed class TargetMean(Func<IDataHandle, IDataHandle>? trainOutput = null) : IFitTransform
    {
        public bool LearnsFromLabels => true;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Encoded", DataType.Float32));

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            var keys = Read(input.TrainData, "Key");
            var labels = Read(input.TrainData, "Label");
            var means = keys.Zip(labels).GroupBy(p => p.First).ToDictionary(g => g.Key, g => g.Average(p => p.Second));
            var transform = new Encode(means, labels.Average());
            return new Model(transform, new Nothing(), input.TrainData.Schema);
        }

        public FitTransformResult FitTransform(LearnerInput input, CancellationToken ct = default)
        {
            var model = Fit(input, ct);
            if (trainOutput is not null)
                return new(model, trainOutput(input.TrainData));
            var labels = Read(input.TrainData, "Label");
            double sum = labels.Sum(x => (double)x);
            var others = labels.Select(l => (float)((sum - l) / (labels.Length - 1))).ToArray();
            return new(model, Table.From(("Key", Read(input.TrainData, "Key")), ("Label", labels), ("Encoded", others)));
        }

        private sealed class Encode(Dictionary<float, float> means, float mean) : ITransform
        {
            public TransformProperties Properties => new() { PreservesRowCount = true };
            public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Encoded", DataType.Float32));

            public IDataHandle Apply(IDataHandle input) => input.Compute("Encoded", DataType.Float32, batch =>
            {
                var keys = batch.Column<float>("Key").Values;
                var encoded = new float[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                    encoded[i] = means.GetValueOrDefault(keys[i], mean);
                return ColumnData.From<float>(encoded);
            });
        }
    }

    /// <summary>The same learner, without its own training output.</summary>
    private sealed class Plain(ILearner inner) : ILearner
    {
        public bool LearnsFromLabels => inner.LearnsFromLabels;
        public IObservable<ProgressEvent> Progress => inner.Progress;
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inner.GetOutputSchema(inputSchema);
        public IModel Fit(LearnerInput input, CancellationToken ct = default) => inner.Fit(input, ct);
    }

    private sealed class Recorder(string column) : ILearner
    {
        public bool LearnsFromLabels => false;
        public float[]? Seen { get; private set; }
        public float[]? SeenValidation { get; private set; }
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Seen = Read(input.TrainData, column);
            SeenValidation = input.ValidationData is { } validation ? Read(validation, column) : null;
            return new Model(new ColumnCopyTransform(column, column + "Seen"), new Nothing(), input.TrainData.Schema);
        }
    }

    private sealed record Nothing : ILearnedParameters;
}
