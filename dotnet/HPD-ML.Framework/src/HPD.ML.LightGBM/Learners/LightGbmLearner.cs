namespace HPD.ML.LightGBM;

using System.Runtime.InteropServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.LightGBM.Native;

/// <summary>
/// LightGBM gradient boosted decision tree learner.
/// Supports binary classification, multiclass, regression, and ranking
/// via a single class with configurable objective.
/// </summary>
public sealed class LightGbmLearner : IFoldAware, IRequiresColumns, IHasGroups
{
    string? IFoldAware.ClassColumn(DataSchema inputSchema) => _options.Objective is LightGbmObjective.Binary or LightGbmObjective.Multiclass ? _labelColumn : null;

    private readonly string _labelColumn;
    private readonly string _featureColumn;
    private readonly LightGbmOptions _options;
    private readonly ProgressSubject _progress = new();

    public LightGbmLearner(
        string labelColumn = "Label",
        string featureColumn = "Features",
        LightGbmOptions? options = null)
    {
        _labelColumn = labelColumn;
        _featureColumn = featureColumn;
        _options = options ?? new LightGbmOptions();
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => true;

    /// <summary>
    /// With one thread of its own, as many as there are processors. With more, or with LightGBM's default of all of them,
    /// one: together they would ask for many times the processors, and LightGBM with several threads chooses how it adds
    /// up by what it times, which other work changes. One also inside a LightGBM training, which holds the thread count.
    /// </summary>
    int IFoldAware.MostFoldsAtOnce => _options.NumberOfThreads == 1 && !NativeThreads.IsHeld ? int.MaxValue : 1;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
    {
        get
        {
            yield return new(_featureColumn, ColumnKind.Features);
            yield return new(_labelColumn, ColumnKind.Number);
            if (_options.WeightColumn is { } weight)
                yield return new(weight, ColumnKind.Number);
            if (GroupColumn is { } group)
                yield return new(group);
        }
    }

    IReadOnlyList<string> IHasGroups.GroupColumns => GroupColumn is { } group ? [group] : [];

    private string? GroupColumn => _options.Objective == LightGbmObjective.Ranking ? _options.GroupColumn : null;

    public DataSchema GetOutputSchema(DataSchema inputSchema)
    {
        // Create a dummy ensemble to get the output schema shape
        var mode = ObjectiveToOutputMode(_options.Objective);
        var dummy = new TreeEnsembleParameters(new TreeEnsemble([], 0, _options.NumberOfClasses ?? 1));
        var transform = new TreeEnsembleScoringTransform(
            dummy, _featureColumn, mode, _options.NumberOfClasses ?? 2);
        return transform.GetOutputSchema(inputSchema);
    }

    /// <summary>
    /// Trains with the native library. With validation data, training stops early and the model is the one of
    /// the round with the best validation metric. <see cref="LightGbmOptions.EarlyStoppingRounds"/> changes this.
    /// </summary>
    /// <exception cref="NotSupportedException">There is an InitialModel.</exception>
    /// <exception cref="InvalidOperationException">EarlyStoppingRounds is negative, or above 0 without validation data.</exception>
    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _labelColumn);
        if (_options.EarlyStoppingRounds < 0)
            throw new InvalidOperationException(
                $"EarlyStoppingRounds is {_options.EarlyStoppingRounds}, but it cannot be negative. Use 0 to never stop early.");
        if (_options.EarlyStoppingRounds > 0 && input.ValidationData is null)
            throw new InvalidOperationException(
                $"EarlyStoppingRounds is {_options.EarlyStoppingRounds}, but there is no ValidationData to decide when to stop. " +
                "Pass some with Fit(train, validation: ...), or leave EarlyStoppingRounds unset.");

        NativeHelper.EnsureLibraryLoads();

        var paramString = _options.ToParameterString();

        // Until the booster is freed, LightGBM's thread count must stay this one.
        using var threads = NativeThreads.Use(_options.NumberOfThreads, ct);

        // ── Build native datasets ──
        using var trainDataset = DatasetBuilder.Build(
            input.TrainData, _featureColumn, _labelColumn,
            _options.WeightColumn, GroupColumn, _options.CategoricalFeatureIndices, _options.Objective, paramString,
            ct: ct);

        SafeDatasetHandle? validDataset = null;
        if (input.ValidationData is not null)
        {
            validDataset = DatasetBuilder.Build(
                input.ValidationData, _featureColumn, _labelColumn,
                _options.WeightColumn, GroupColumn, _options.CategoricalFeatureIndices, _options.Objective, paramString,
                reference: trainDataset,
                ct: ct);
        }

        try
        {
            // ── Create booster ──
            NativeHelper.Check(LightGbmApi.BoosterCreate(
                trainDataset.Handle, paramString, out var boosterHandle));

            using var booster = new SafeBoosterHandle(boosterHandle);

            if (validDataset is not null)
                NativeHelper.Check(LightGbmApi.BoosterAddValidData(booster.Handle, validDataset.Handle));

            // ── Training loop ──
            int patience = _options.EarlyStoppingRounds ?? (validDataset is null ? 0 : 10);
            // Ranking is measured by NDCG, every other objective by its loss.
            bool higherIsBetter = _options.Objective == LightGbmObjective.Ranking;
            double bestScore = higherIsBetter ? double.NegativeInfinity : double.PositiveInfinity;
            int noImprovementCount = 0;
            TreeEnsembleParameters? best = null;
            int bestIterations = 0;

            for (int iter = 0; iter < _options.NumberOfIterations; iter++)
            {
                ct.ThrowIfCancellationRequested();
                NativeHelper.Check(LightGbmApi.BoosterUpdateOneIter(booster.Handle, out int isFinished));

                // Get eval metrics
                double evalScore = GetEvalScore(booster, validDataset is not null ? 1 : 0);

                _progress.OnNext(new ProgressEvent
                {
                    Epoch = iter,
                    MetricValue = evalScore,
                    MetricName = "Eval"
                });

                // Early stopping
                if (patience > 0)
                {
                    if (higherIsBetter ? evalScore > bestScore : evalScore < bestScore)
                    {
                        bestScore = evalScore;
                        bestIterations = iter + 1;
                        // DART goes on to change the trees it has, so this round must be exported now.
                        if (_options.Boosting == BoostingType.Dart)
                            best = Export(booster);
                        noImprovementCount = 0;
                    }
                    else
                    {
                        noImprovementCount++;
                        if (noImprovementCount >= patience)
                            break;
                    }
                }

                if (isFinished != 0)
                    break;
            }

            // ── Export model ──
            var parameters = best ?? Export(booster, bestIterations);
            var mode = ObjectiveToOutputMode(_options.Objective);
            var transform = new TreeEnsembleScoringTransform(
                parameters, _featureColumn, mode, _options.NumberOfClasses ?? 2);

            _progress.OnCompleted();
            return new Model(transform, parameters, input.TrainData.Schema);
        }
        finally
        {
            validDataset?.Dispose();
        }
    }

    /// <summary>The first iterations of the booster as managed trees. 0 means all of them.</summary>
    private static TreeEnsembleParameters Export(SafeBoosterHandle booster, int iterations = 0)
        => new(
            TreeModelParser.Parse(NativeHelper.GetModelString(booster, iterations)),
            NativeHelper.GetFeatureImportance(booster, iterations));

    private static double GetEvalScore(SafeBoosterHandle booster, int dataIdx)
    {
        NativeHelper.Check(LightGbmApi.BoosterGetEvalCounts(booster.Handle, out int evalCount));
        if (evalCount == 0) return 0;

        var results = new double[evalCount];
        var pinned = GCHandle.Alloc(results, GCHandleType.Pinned);
        try
        {
            NativeHelper.Check(LightGbmApi.BoosterGetEval(
                booster.Handle, dataIdx, out _, pinned.AddrOfPinnedObject()));
            return results[0];
        }
        finally { pinned.Free(); }
    }

    private static TreeEnsembleScoringTransform.OutputMode ObjectiveToOutputMode(LightGbmObjective objective)
        => objective switch
        {
            LightGbmObjective.Binary => TreeEnsembleScoringTransform.OutputMode.BinaryClassification,
            LightGbmObjective.Multiclass => TreeEnsembleScoringTransform.OutputMode.Multiclass,
            LightGbmObjective.Poisson or LightGbmObjective.Tweedie => TreeEnsembleScoringTransform.OutputMode.LogLinkRegression,
            _ => TreeEnsembleScoringTransform.OutputMode.Regression
        };
}
