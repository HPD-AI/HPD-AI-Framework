namespace HPD.ML.NeuralNetworks;

/// <summary>
/// How the weights of a layer are shared among the devices that train together, for a model that does not fit one.
/// </summary>
public enum Shard
{
    /// <summary>Every device holds all of them.</summary>
    None,

    /// <summary>Each device holds the weights of some of the numbers that come out.</summary>
    Outputs,

    /// <summary>
    /// Each device holds the weights of some of the numbers that go in. After a layer that is split by
    /// <see cref="Outputs"/> it takes what that layer left on each device, so nothing has to move between them.
    /// </summary>
    Inputs
}
