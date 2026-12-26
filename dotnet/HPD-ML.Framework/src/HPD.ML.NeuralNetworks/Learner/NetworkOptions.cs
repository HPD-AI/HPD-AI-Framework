namespace HPD.ML.NeuralNetworks;

/// <summary>How a network is trained.</summary>
public sealed record NetworkOptions
{
    /// <summary>How many times to go through all rows, at most.</summary>
    public int Epochs { get; init; } = 60;

    /// <summary>How many rows to train on together.</summary>
    public int BatchSize { get; init; } = 32;

    /// <summary>The size of the steps. An <see cref="Optimizer"/> of your own brings its own.</summary>
    public float LearningRate { get; init; } = 0.01f;

    /// <summary>
    /// The same seed and data give the same model. Without one, the seed of the execution environment is used, and
    /// without that, every fit is different.
    /// </summary>
    public int? Seed { get; init; }

    /// <summary>
    /// Stops when the validation loss has not improved for this many epochs, and keeps the weights of the best epoch,
    /// also when it never stopped early. With <c>from:</c>, the weights it starts from may be the best. If null, that is 10 when there is validation data. 0 trains all epochs and
    /// keeps the last weights: the validation loss is then only reported.
    /// </summary>
    public int? EarlyStoppingRounds { get; init; }

    /// <summary>Another way to change the weights than <see cref="Adam"/>.</summary>
    public Func<Optimizer>? Optimizer { get; init; }

    /// <summary>
    /// Saves the run as it goes, so that a fit that was stopped goes on when it is run again. Null saves nothing.
    /// </summary>
    public Checkpoints? Checkpoints { get; init; }

    internal void Check()
    {
        Checkpoints?.Check();
        ArgumentOutOfRangeException.ThrowIfLessThan(Epochs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchSize, 1);
        if (EarlyStoppingRounds < 0)
            throw new ArgumentOutOfRangeException(
                nameof(EarlyStoppingRounds), EarlyStoppingRounds, "Use 0 to never stop early, or leave it out for 10.");
        if (!(LearningRate > 0 && float.IsFinite(LearningRate)))
            throw new ArgumentOutOfRangeException(nameof(LearningRate), LearningRate, "The learning rate must be above 0.");
    }
}
