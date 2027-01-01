namespace HPD.ML.LightGBM;

using System.Globalization;
using System.Text;

/// <summary>
/// LightGBM training objective.
/// </summary>
public enum LightGbmObjective
{
    Binary,
    Multiclass,
    Regression,
    RegressionMae,
    Huber,
    Poisson,
    Tweedie,
    Ranking
}

/// <summary>
/// Tree growth / boosting strategy.
/// </summary>
public enum BoostingType
{
    Gbdt,
    RandomForest,
    Dart,
    Goss
}

/// <summary>
/// All LightGBM hyperparameters. Sensible defaults for most use cases.
/// </summary>
public sealed record LightGbmOptions
{
    // ── Task ──
    public LightGbmObjective Objective { get; init; } = LightGbmObjective.Regression;
    public int? NumberOfClasses { get; init; }

    // ── Columns ──
    /// <summary>
    /// How much each row counts, in training and in the validation metric. Weights must be finite and not
    /// negative, and not all 0. Default: null, where every row counts the same.
    /// </summary>
    public string? WeightColumn { get; init; }

    /// <summary>
    /// The query each row belongs to. Only ranking uses it, and the rows of a group must follow each other.
    /// </summary>
    public string GroupColumn { get; init; } = "GroupId";

    // ── Boosting ──
    public BoostingType Boosting { get; init; } = BoostingType.Gbdt;
    public int NumberOfIterations { get; init; } = 100;
    public double LearningRate { get; init; } = 0.1;

    // ── Tree structure ──
    public int NumberOfLeaves { get; init; } = 31;
    public int MaxDepth { get; init; } = -1;
    public int MinDataInLeaf { get; init; } = 20;
    public double MinSumHessianInLeaf { get; init; } = 1e-3;

    // ── Regularization ──
    public double L1Regularization { get; init; } = 0;
    public double L2Regularization { get; init; } = 0;
    public double MaxDeltaStep { get; init; } = 0;

    // ── Feature & data sampling ──
    public double FeatureFraction { get; init; } = 1.0;
    public double BaggingFraction { get; init; } = 1.0;
    public int BaggingFrequency { get; init; } = 0;
    public int MaxBin { get; init; } = 255;

    // ── Categorical ──
    /// <summary>
    /// The positions in the feature vector, from 0, that hold a category and not an amount. Each value must be
    /// a whole number up to 16,777,216. NaN and negative numbers, such as the -1 that ValueToKey gives an unknown
    /// value, are missing. Default: null, which means none; the other categorical options then do nothing.
    /// </summary>
    public IReadOnlyList<int>? CategoricalFeatureIndices { get; init; }
    public int MaxCategoricalThreshold { get; init; } = 32;
    public double CategoricalSmoothing { get; init; } = 10;
    /// <summary>
    /// A split on a feature with more than 4 categories needs this many rows per group of categories, so
    /// such a feature may go unused in a small data set unless this is lowered.
    /// </summary>
    public int MinDataPerCategoricalGroup { get; init; } = 100;
    public double CategoricalL2Regularization { get; init; } = 10;

    // ── Missing values ──
    public bool HandleMissingValue { get; init; } = true;
    public bool UseZeroAsMissing { get; init; } = false;

    // ── Early stopping ──
    /// <summary>
    /// Stops after this many rounds without a better validation metric, and keeps the model of the best round,
    /// also when nothing stopped early. It needs validation data. 0 never stops and keeps every round.
    /// Default: null, which means 10 with validation data and 0 without.
    /// </summary>
    public int? EarlyStoppingRounds { get; init; }

    // ── Tweedie specific ──
    public double TweedieVariancePower { get; init; } = 1.5;

    // ── Misc ──
    public int? Seed { get; init; }
    /// <summary>
    /// The threads LightGBM trains with; 0, the default, lets it choose. LightGBM has one such number for the whole
    /// process, so a training waits until none with another number runs.
    /// </summary>
    public int NumberOfThreads { get; init; } = 0;
    public int Verbosity { get; init; } = -1;

    /// <summary>
    /// Convert to LightGBM parameter string for native API.
    /// All numeric values use InvariantCulture to avoid locale issues.
    /// </summary>
    internal string ToParameterString()
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();

        sb.Append(ci, $"objective={ObjectiveToString()} ");
        sb.Append(ci, $"boosting_type={BoostingToString()} ");
        sb.Append(ci, $"num_iterations={NumberOfIterations} ");
        sb.Append(ci, $"learning_rate={LearningRate} ");
        sb.Append(ci, $"num_leaves={NumberOfLeaves} ");
        sb.Append(ci, $"max_depth={MaxDepth} ");
        sb.Append(ci, $"min_data_in_leaf={MinDataInLeaf} ");
        sb.Append(ci, $"min_sum_hessian_in_leaf={MinSumHessianInLeaf} ");
        sb.Append(ci, $"lambda_l1={L1Regularization} ");
        sb.Append(ci, $"lambda_l2={L2Regularization} ");
        sb.Append(ci, $"max_delta_step={MaxDeltaStep} ");
        sb.Append(ci, $"feature_fraction={FeatureFraction} ");
        sb.Append(ci, $"bagging_fraction={BaggingFraction} ");
        sb.Append(ci, $"bagging_freq={BaggingFrequency} ");
        sb.Append(ci, $"max_bin={MaxBin} ");
        sb.Append(ci, $"max_cat_threshold={MaxCategoricalThreshold} ");
        sb.Append(ci, $"cat_smooth={CategoricalSmoothing} ");
        sb.Append(ci, $"min_data_per_group={MinDataPerCategoricalGroup} ");
        sb.Append(ci, $"cat_l2={CategoricalL2Regularization} ");
        sb.Append(ci, $"use_missing={HandleMissingValue.ToString().ToLowerInvariant()} ");
        sb.Append(ci, $"zero_as_missing={UseZeroAsMissing.ToString().ToLowerInvariant()} ");
        sb.Append(ci, $"seed={Seed ?? 0} ");
        sb.Append(ci, $"num_threads={NumberOfThreads} ");
        sb.Append(ci, $"verbosity={Verbosity} ");

        if (Objective == LightGbmObjective.Multiclass && NumberOfClasses.HasValue)
            sb.Append(ci, $"num_class={NumberOfClasses.Value} ");

        if (CategoricalFeatureIndices is { Count: > 0 } categorical)
            sb.Append(ci, $"categorical_feature={string.Join(',', categorical)} ");

        if (Objective == LightGbmObjective.Tweedie)
            sb.Append(ci, $"tweedie_variance_power={TweedieVariancePower} ");

        if (Objective == LightGbmObjective.Ranking)
            sb.Append("metric=ndcg ");

        return sb.ToString().TrimEnd();
    }

    private string ObjectiveToString() => Objective switch
    {
        LightGbmObjective.Binary => "binary",
        LightGbmObjective.Multiclass => "multiclass",
        LightGbmObjective.Regression => "regression",
        LightGbmObjective.RegressionMae => "regression_l1",
        LightGbmObjective.Huber => "huber",
        LightGbmObjective.Poisson => "poisson",
        LightGbmObjective.Tweedie => "tweedie",
        LightGbmObjective.Ranking => "lambdarank",
        _ => "regression"
    };

    private string BoostingToString() => Boosting switch
    {
        BoostingType.Gbdt => "gbdt",
        BoostingType.RandomForest => "rf",
        BoostingType.Dart => "dart",
        BoostingType.Goss => "goss",
        _ => "gbdt"
    };
}
