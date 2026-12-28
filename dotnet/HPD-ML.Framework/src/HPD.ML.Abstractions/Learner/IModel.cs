namespace HPD.ML.Abstractions;

/// <summary>
/// Immutable bundle of a scoring transform and learned parameters. Several threads may predict with one model at once, so
/// a step of your own must not keep what differs from call to call in the step itself.
/// </summary>
public interface IModel
{
    ITransform Transform { get; }
    ILearnedParameters Parameters { get; }

    /// <summary>
    /// What the model takes and gives. Null if one of its steps does not say which columns it reads, as a step of your
    /// own may not; such a model cannot be saved.
    /// </summary>
    ModelContract? Contract { get; }
}
