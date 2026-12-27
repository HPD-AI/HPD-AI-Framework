namespace HPD.ML.Abstractions;

/// <summary>A function (DataHandle, Model?) -> Model that learns parameters from data.</summary>
/// <remarks>
/// The Learner does NOT own inference state. If inference requires mutable state
/// (sliding windows, KV cache), that belongs to a ScanTransform or GeneratorTransform.
/// Discovery uses C# 14 extension members.
/// </remarks>
public interface ILearner
{
    ISchema GetOutputSchema(ISchema inputSchema);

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
