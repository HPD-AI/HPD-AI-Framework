namespace HPD.ML.NeuralNetworks;

/// <summary>In how many bits an engine may compute matrix products. What goes in and comes out is in 32 either way.</summary>
public enum Precision
{
    /// <summary>32 bits.</summary>
    Float32,

    /// <summary>16 bits where an engine has hardware for it, and 32 where it does not.</summary>
    Float16
}
