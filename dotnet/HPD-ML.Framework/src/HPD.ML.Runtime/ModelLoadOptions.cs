namespace HPD.ML.Runtime;

/// <summary>
/// How a model is loaded. With neither <see cref="Share"/> nor <see cref="Shadow"/>, it serves every call of its name
/// from then on, and the other versions are dropped.
/// </summary>
public sealed record ModelLoadOptions
{
    /// <summary>
    /// The share of calls that this version answers beside the one that serves, over 0 and at most 1. The shares of a
    /// name add up to at most 1.
    /// </summary>
    public double? Share { get; init; }

    /// <summary>
    /// True to have it answer copies of the calls of the serving version and compare. Its answers reach no caller.
    /// </summary>
    public bool Shadow { get; init; }

    /// <summary>
    /// Has the name learn from the true answers to what it is asked. It goes with the version that serves. A later file
    /// of the same inputs and outputs learns on as this says.
    /// </summary>
    public LearningOptions? Learning { get; init; }

    /// <summary>
    /// Whether rows of calls that wait at the same time may run together. Null for yes if every step of the model says
    /// that its rows are independent (<see cref="HPD.ML.Abstractions.TransformProperties.RowsIndependent"/>), as the
    /// built-in ones do, and a call takes long enough to compute (<see cref="ModelRuntimeOptions.GroupAbove"/>). True to
    /// group from the first call, also with steps of your own whose rows you know are independent; false to never.
    /// </summary>
    public bool? Group { get; init; }

    /// <summary>True to never unload it on its own.</summary>
    public bool Pinned { get; init; }

    /// <summary>
    /// True to load a version that does not take the same inputs, or give the same outputs, as the one that serves.
    /// </summary>
    public bool AllowContractChange { get; init; }
}
