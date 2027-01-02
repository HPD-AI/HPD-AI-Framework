namespace HPD.ML.Abstractions;

/// <summary>A function (DataHandle, Model?) -> Model that learns parameters from data.</summary>
/// <remarks>
/// The Learner does NOT own inference state. If inference requires mutable state
/// (sliding windows, KV cache), that belongs to a ScanTransform or GeneratorTransform.
/// Discovery uses C# 14 extension members.
/// </remarks>
public interface ILearner
{
    DataSchema GetOutputSchema(DataSchema inputSchema);

    /// <summary>
    /// Whether the model learns from what it is meant to predict, such as the label or the rating of a row. What such a
    /// model says about a row that it was trained on is better than what it will say about a new one, so a pipeline in
    /// which a later learner reads that cross-fits the step.
    /// </summary>
    /// <remarks>
    /// There is no default, on purpose: a wrong false leaks labels into the later steps and nothing shows it. Answer false
    /// only if training reads no label, as in a scaler or a clustering; if you are not sure, answer true. A learner that
    /// wraps other learners answers true if any of them does.
    /// </remarks>
    bool LearnsFromLabels { get; }

    /// <summary>Trains, and returns when it is done. FitAsync, for every learner, does this in the background.</summary>
    /// <param name="input">The rows to learn from, and what else training may use.</param>
    /// <param name="ct">
    /// Stops the training. A learner looks at it all the time: while it reads rows and in each pass over them, not only
    /// between passes. It then throws an <see cref="OperationCanceledException"/>.
    /// </param>
    IModel Fit(LearnerInput input, CancellationToken ct = default);

    /// <summary>Observable training progress. Subscribe before calling Fit.</summary>
    IObservable<ProgressEvent> Progress { get; }
}
