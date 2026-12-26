namespace HPD.ML.NeuralNetworks;

/// <summary>Where a run is saved as it goes.</summary>
/// <remarks>
/// <para>If the folder holds a checkpoint of the same run, the fit goes on from it, and ends with the same weights as a
/// fit that was never stopped, on the same machine. A finished run gives its model again without training. To train
/// again, delete the folder or name another one.</para>
/// <para>A checkpoint of another network, other columns, options, seed or data is an error. Not checked, because it
/// cannot be seen: the code of the network and of your own loop, and the settings of an optimizer of your own.</para>
/// </remarks>
/// <param name="Folder">A folder for this run alone. It is created if needed.</param>
public sealed record Checkpoints(string Folder)
{
    /// <summary>
    /// How long to wait between two checkpoints. 0 saves as often as possible: after every batch in the ordinary loop,
    /// and after every epoch in your own, which saves between epochs only.
    /// </summary>
    public double EveryMinutes { get; init; } = 5;

    internal void Check()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Folder, nameof(Folder));
        if (!(EveryMinutes >= 0))
            throw new ArgumentOutOfRangeException(nameof(EveryMinutes), EveryMinutes, "Use 0 or more minutes.");
    }
}
