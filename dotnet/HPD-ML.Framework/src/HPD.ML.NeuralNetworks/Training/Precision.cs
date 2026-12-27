namespace HPD.ML.NeuralNetworks;

/// <summary>
/// In how many bits an engine may compute matrix products of floats. What goes in and comes out is in 32 either way, and
/// so are the weights. To predict with weights in 8 or 4 bits, see <see cref="WeightFormat"/>.
/// </summary>
public enum Precision
{
    /// <summary>32 bits.</summary>
    Float32,

    /// <summary>16 bits where an engine has hardware for it, and 32 where it does not.</summary>
    Float16
}
