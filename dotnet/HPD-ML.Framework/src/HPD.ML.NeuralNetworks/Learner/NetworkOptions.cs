namespace HPD.ML.NeuralNetworks;

/// <summary>How a network is trained.</summary>
public sealed record NetworkOptions
{
    /// <summary>How many times to go through all rows, at most.</summary>
    public int Epochs { get; init; } = 60;

    /// <summary>How many rows to train on together.</summary>
    public int BatchSize { get; init; } = 32;

    /// <summary>
    /// The size of the steps of <see cref="Adam"/>: a number, or warmup followed by a schedule such as
    /// <see cref="NeuralNetworks.Rate.Cosine"/>, which needs no number of steps here. An <see cref="Optimizer"/> of your
    /// own brings its own.
    /// </summary>
    public Rate Rate { get; init; } = 0.01f;

    /// <summary>
    /// If the size of all gradients of an update together is above this, they are made smaller by one factor, so that it
    /// is this. Null leaves them as they are.
    /// </summary>
    public float? ClipTotal { get; init; }

    /// <summary>
    /// How many batches make one update: their gradients are added up and used once, as from one batch of BatchSize ×
    /// BatchParts rows, at the memory cost of one of BatchSize. The last update of an epoch may be made of fewer. Layers
    /// that look at a batch as a whole, such as <see cref="BatchNorm"/>, still see one part at a time, and
    /// <see cref="Dropout"/> drops other numbers than it would in one large batch.
    /// </summary>
    public int BatchParts { get; init; } = 1;

    /// <summary>
    /// Which of the engine's devices train together, and where the weights go: see <see cref="NeuralNetworks.Placement"/>.
    /// Without one, all devices share each batch and each holds all weights, so use a BatchSize that their number
    /// divides. An engine for the processor or for a Mac has one. Your own training loop gives its steps a placement
    /// itself. It does not change the model.
    /// </summary>
    public Placement? Placement { get; init; }

    /// <summary>
    /// Told before the first batch is trained on what a training step takes on each device, such as
    /// <c>Console.WriteLine</c>. Throwing from it stops the fit before anything has been trained.
    /// </summary>
    public Action<PlacementReport>? OnPlacement { get; init; }

    /// <summary>
    /// In how many bits an engine may compute matrix products while training. With <see cref="NeuralNetworks.Precision.Float16"/>,
    /// an engine that has hardware for it, such as one for NVIDIA cards, computes them in 16 bits, which is faster for large
    /// layers and less exact. Weights and sums stay in 32 bits. The processor engine computes in 32 bits either way.
    /// </summary>
    public Precision Precision { get; init; } = Precision.Float32;

    /// <summary>
    /// Whether two fits of the same rows with the same seed must give the same model to the last bit, as they do unless
    /// you say false. False lets an engine train faster: on a GPU, the PJRT engine then lets XLA add up in any order, see
    /// <see cref="Step"/>. What the fitted model predicts is computed repeatably either way.
    /// </summary>
    public bool Repeatable { get; init; } = true;

    /// <summary>
    /// After how many updates the progress tells the loss, the size of the gradient, the rate and the rows a second.
    /// 0 tells nothing between epochs. It does not change the model.
    /// </summary>
    public int ReportEverySteps { get; init; } = 100;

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

    /// <summary>
    /// Another way to change the weights than <see cref="Adam"/>. Make a new one in every call. For parts of the network
    /// that are changed differently or not at all, give <c>() => Optimizer.For&lt;MyNetwork&gt;(...)</c>: the fit looks the
    /// rules up in its network by itself.
    /// </summary>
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
        ArgumentNullException.ThrowIfNull(Rate);
        if (!(Rate.Peak > 0))
            throw new ArgumentOutOfRangeException(nameof(Rate), Rate, "The rate must be above 0.");
        if (ClipTotal is { } limit && !(limit > 0 && float.IsFinite(limit)))
            throw new ArgumentOutOfRangeException(nameof(ClipTotal), limit, "ClipTotal must be above 0. Leave it out to cut nothing.");
        ArgumentOutOfRangeException.ThrowIfLessThan(BatchParts, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(ReportEverySteps);
    }
}
