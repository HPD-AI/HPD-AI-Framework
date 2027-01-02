namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Tests.Shared;

/// <summary>A later learner that reads a prediction does not train on what the predictor learned from the same row.</summary>
public class CrossFitTests
{
    // Every row has a key of its own and the labels are noise: a model knows the label of a row only if it saw the row.
    private static readonly float[] Keys = [.. Enumerable.Range(0, 60).Select(i => (float)i)];
    private static readonly float[] Labels = [.. Keys.Select(k => (float)((int)k * 7919 % 101))];
    private static readonly IDataHandle Train = Table.From(("Key", Keys), ("Label", Labels));

    [Fact]
    public void WithoutCrossFitting_TheNextLearnerSeesTheLabels()
    {
        var seen = new Recorder("Score");

        (new Memorizer().WithoutCrossFit() | (ILearner)seen).Fit(Train);

        Assert.Equal(Labels, seen.Read("Score"));
    }

    [Fact]
    public void APredictionThatALaterLearnerReads_ComesFromAModelThatDidNotSeeTheRow()
    {
        var predictor = new Memorizer();
        var seen = new Recorder("Score");

        var model = (predictor | (ILearner)seen).Fit(Train);

        var scores = seen.Read("Score");
        Assert.DoesNotContain(Enumerable.Range(0, 60), i => scores[i] == Labels[i]);
        Assert.Equal(Keys, seen.Read("Key")); // the rows are all there, in their order
        // The model that is kept is trained on all rows.
        Assert.Equal(Labels, Read(model.Apply(Train), "Score"));
        Assert.Equal([60, 48, 48, 48, 48, 48], predictor.Fits.Select(f => f.Length));
    }

    [Fact]
    public void APredictionThatNoLaterLearnerReads_CostsNothing()
    {
        var predictor = new Memorizer();

        (predictor | (ILearner)new Recorder("Key")).Fit(Train);
        (predictor | (ITransform)new ColumnCopyTransform("Score", "Copy")).Fit(Train);
        (predictor | (ITransform)new ColumnCopyTransform("Score", "Copy") | new Recorder("Key")).Fit(Train);
        predictor.Fit(Train);

        Assert.Equal(4, predictor.Fits.Count);
    }

    [Fact]
    public void WhatTransformsMakeOfAPrediction_CountsAsIt()
    {
        var seen = new Recorder("Again");

        (new Memorizer()
            | (ITransform)new ColumnCopyTransform("Score", "Copy")
            | new ColumnRenameTransform(new Dictionary<string, string> { ["Copy"] = "Again" })
            | (ILearner)seen).Fit(Train);

        var scores = seen.Read("Again");
        Assert.DoesNotContain(Enumerable.Range(0, 60), i => scores[i] == Labels[i]);
    }

    [Fact]
    public void ALearnerThatDoesNotSayWhatItReads_MayReadThePrediction()
    {
        var predictor = new Memorizer();

        (predictor | (ILearner)new Silent()).Fit(Train);

        Assert.Equal(6, predictor.Fits.Count);
    }

    [Fact]
    public void TheNumberOfFoldsCanBeSet_AndTheSameSeedGivesTheSameFolds()
    {
        float[] Scores(int? seed)
        {
            var seen = new Recorder("Score");
            var predictor = new Memorizer();
            (predictor.CrossFit(folds: 3, seed: seed) | (ILearner)seen).Fit(Train);
            Assert.Equal(4, predictor.Fits.Count);
            return seen.Read("Score");
        }

        Assert.Equal(Scores(7), Scores(7));
        Assert.Equal(Scores(null), Scores(null));
        Assert.NotEqual(Scores(7), Scores(8));
    }

    [Fact]
    public void FewRows_HaveFewerFolds()
    {
        var predictor = new Memorizer();

        (predictor | (ILearner)new Recorder("Score")).Fit(Table.From(("Key", new[] { 1f, 2f, 3f }), ("Label", new[] { 1f, 2f, 3f })));

        Assert.Equal(4, predictor.Fits.Count);
    }

    [Fact]
    public void RowsOfAGroup_AreHeldOutTogether()
    {
        var predictor = new Memorizer();
        var data = Table.From(("Key", Keys), ("Label", Labels), ("Group", Keys.Select(k => (float)((int)k / 10)).ToArray()));

        (predictor | (ILearner)new Recorder("Score", group: "Group")).Fit(data);

        Assert.Equal(6, predictor.Fits.Count);
        foreach (var trained in predictor.Fits.Skip(1))
            Assert.All(trained.GroupBy(key => (int)key / 10), group => Assert.Equal(10, group.Count()));
    }

    [Fact]
    public void EachFoldHasItsShareOfEachClass()
    {
        var classes = Keys.Select(k => k < 10 ? 1f : 0f).ToArray();
        var predictor = new Memorizer(classes: true);

        (predictor | (ILearner)new Recorder("Score")).Fit(Table.From(("Key", Keys), ("Label", classes)));

        Assert.All(predictor.Fits.Skip(1), trained => Assert.Equal(8, trained.Count(key => key < 10)));
    }

    [Fact]
    public void InTheOrderOfTime_NoFoldLearnsFromLaterRows_AndTheFirstRowsAreLeftOut()
    {
        var predictor = new Memorizer();
        var seen = new Recorder("Score");

        (predictor.CrossFit(by: SplitBy.Time("Key")) | (ILearner)seen).Fit(Train);

        Assert.Equal(Keys[10..], seen.Read("Key"));
        Assert.Equal([10, 20, 30, 40, 50], predictor.Fits.Skip(1).Select(f => f.Length));
        Assert.All(predictor.Fits.Skip(1), trained => Assert.Equal(Keys[..trained.Length], trained));
    }

    [Fact]
    public void ValidationData_GoesThroughTheModelOfAllRows()
    {
        var seen = new Recorder("Score");
        var validation = Table.From(("Key", new[] { 3f, 100f }), ("Label", new[] { 0f, 0f }));

        (new Memorizer() | (ILearner)seen).Fit(Train, validation);

        Assert.Equal([Labels[3], Labels.Average()], seen.SeenValidation!);
    }

    [Fact]
    public void ContinuingFromAModel_AppliesItsEarlierSteps()
    {
        var predictor = new Memorizer();
        var pipeline = predictor | (ILearner)new Recorder("Score");
        var model = pipeline.Fit(Train);
        predictor.Fits.Clear();

        pipeline.Fit(Train, from: model);

        Assert.Empty(predictor.Fits);
    }

    /// <summary>A step with its own settings is the learner it holds: it continues, or refuses to, as that one does.</summary>
    [Fact]
    public void SettingTheFolds_DoesNotChangeWhatAStepContinuesFrom()
    {
        var pipeline = new Memorizer().CrossFit(folds: 3) | (ILearner)new Recorder("Score").CrossFit(folds: 3);
        var silent = new Silent().CrossFit() | (ILearner)new Resumes();
        var initial = new Resumes();
        var continued = new Silent().CrossFit() | (ILearner)initial;

        pipeline.Fit(Train);
        continued.Fit(Train, from: silent.Fit(Train));

        Assert.IsAssignableFrom<ITransform>(initial.From!.Transform);
    }

    private sealed class Resumes : IContinuableLearner
    {
        public bool LearnsFromLabels => false;
        public IModel? From { get; private set; }
        public bool CanContinue => true;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            From = input.InitialModel;
            return new Model(new ColumnCopyTransform("Key", "Again"), new Nothing(), input.TrainData.Schema);
        }
    }

    [Fact]
    public void APipelinesTrainingOutput_IsCrossFitted()
    {
        var pipeline = (IFitTransform)(new Memorizer() | (ITransform)new ColumnCopyTransform("Score", "Copy"));

        var result = pipeline.FitTransform(new LearnerInput(Train));

        var scores = Read(result.TrainOutput, "Copy");
        Assert.DoesNotContain(Enumerable.Range(0, 60), i => scores[i] == Labels[i]);
    }

    [Fact]
    public void AStepThatCannotBeCrossFitted_SaysHowToTurnItOff()
    {
        var one = Table.From(("Key", new[] { 1f }), ("Label", new[] { 1f }));

        var error = Assert.Throws<InvalidOperationException>(
            () => (new Memorizer() | (ILearner)new Recorder("Score")).Fit(one));

        Assert.Contains("Pipeline step 1 (Memorizer)", error.Message);
        Assert.Contains("WithoutCrossFit", error.Message);
    }

    [Fact]
    public void AChoiceByTheLabels_IsMadeAgainOnlyWhereAPredictionIsReadAfterIt()
    {
        int Choices(Func<Chooser, ILearner> pipeline)
        {
            var chooser = new Chooser();
            pipeline(chooser).Fit(Train);
            return chooser.Fits;
        }

        // A final model trains on the chosen columns as it would on any: measuring the whole pipeline shows what that is worth.
        Assert.Equal(1, Choices(c => c | (ILearner)new Memorizer()));
        Assert.Equal(1, Choices(c => c | (ILearner)new Recorder("Key")));
        Assert.Equal(1, Choices(c => c | (ILearner)new Memorizer() | new Recorder("Key")));
        // Once for the model that is kept, and once for each fold.
        Assert.Equal(6, Choices(c => c | (ILearner)new Memorizer() | new Recorder("Score")));
        Assert.Equal(1, Choices(c => c.WithoutCrossFit() | (ILearner)new Memorizer() | new Recorder("Score")));
        Assert.Equal(1, Choices(c => c | (ILearner)new Memorizer().WithoutCrossFit() | new Recorder("Score")));
    }

    [Fact]
    public void WhereAChoiceIsMadeAgain_TheRowsStillLineUp_AndInTimeTheFirstAreLeftOut()
    {
        var seen = new Recorder("Score");

        (new Chooser() | (ILearner)new Memorizer().CrossFit(by: SplitBy.Time("Key")) | seen).Fit(Train);

        Assert.Equal(Keys[10..], seen.Read("Key"));
        Assert.Equal(Labels[10..], seen.Read("Label"));
        var scores = seen.Read("Score");
        Assert.DoesNotContain(Enumerable.Range(0, 50), i => scores[i] == Labels[10 + i]);
    }

    /// <summary>Stands in for a feature selection: it learns from the labels, and its columns differ between models.</summary>
    private sealed class Chooser : IFoldAware
    {
        public int Fits { get; private set; }
        public bool LearnsFromLabels => true;
        public bool SameMeaningInEveryFold => false;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Fits++;
            return new Model(new ColumnCopyTransform("Key", "Chosen"), new Nothing(), input.TrainData.Schema);
        }
    }

    private static float[] Read(IDataHandle data, string column)
    {
        var values = new List<float>();
        foreach (var batch in data.Batches(new() { Columns = [column] }))
            using (batch)
                values.AddRange(batch.Column<float>(column).Values);
        return [.. values];
    }

    /// <summary>Answers a key that it saw with its label, and any other with the mean.</summary>
    private sealed class Memorizer(bool classes = false) : IFoldAware, IRequiresColumns
    {
        public bool LearnsFromLabels => true;
        public List<float[]> Fits { get; } = [];
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public IEnumerable<ColumnRequirement> RequiredColumns => [new("Key"), new("Label")];
        public string? ClassColumn(DataSchema inputSchema) => classes ? "Label" : null;
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float32));

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            var keys = Read(input.TrainData, "Key");
            var labels = Read(input.TrainData, "Label");
            Fits.Add(keys);
            var known = keys.Zip(labels).ToDictionary(p => p.First, p => p.Second);
            return new Model(new Answer(known, labels.Average()), new Nothing(), input.TrainData.Schema);
        }

        private sealed class Answer(Dictionary<float, float> known, float mean) : ITransform
        {
            public TransformProperties Properties => new() { PreservesRowCount = true };
            public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Score", DataType.Float32));

            public IDataHandle Apply(IDataHandle input) => input.Compute("Score", DataType.Float32, batch =>
            {
                var keys = batch.Column<float>("Key").Values;
                var answers = new float[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                    answers[i] = known.GetValueOrDefault(keys[i], mean);
                return ColumnData.From<float>(answers);
            });
        }
    }

    /// <summary>A later learner that keeps what it was trained on.</summary>
    private sealed class Recorder(string column, string? group = null) : ILearner, IRequiresColumns, IHasGroups
    {
        public bool LearnsFromLabels => false;
        private IDataHandle? _seen;

        public float[]? SeenValidation { get; private set; }
        public float[] Read(string name) => CrossFitTests.Read(_seen!, name);
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public IEnumerable<ColumnRequirement> RequiredColumns => [new(column)];
        public IReadOnlyList<string> GroupColumns => group is null ? [] : [group];
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            _seen = input.TrainData.ToTable();
            SeenValidation = input.ValidationData is { } validation ? CrossFitTests.Read(validation, column) : null;
            return new Model(new ColumnCopyTransform(column, "Seen"), new Nothing(), input.TrainData.Schema);
        }
    }

    private sealed class Silent : ILearner
    {
        public bool LearnsFromLabels => false;
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IModel Fit(LearnerInput input, CancellationToken ct = default)
            => new Model(new ColumnCopyTransform("Key", "Seen"), new Nothing(), input.TrainData.Schema);
    }

    private sealed record Nothing : ILearnedParameters;
}
