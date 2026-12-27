namespace HPD.ML.NeuralNetworks;

/// <summary>
/// In how many bits an engine may compute matrix products. What goes in and comes out is in 32 either way, and so are
/// the weights that a network holds and saves. Where an engine or a processor cannot do the asked for, it computes in 32.
/// </summary>
public enum Precision
{
    /// <summary>32 bits.</summary>
    Float32,

    /// <summary>16 bits where an engine has hardware for it, and 32 where it does not.</summary>
    Float16,

    /// <summary>
    /// 8 bits, for predicting only. The processor engine does this for every product whose right side is a weight, such
    /// as those of a <see cref="Dense"/> layer or the output of <see cref="Gpt2"/>: the weight is rounded once, to whole
    /// numbers from -127 to 127 with a scale for each 32 of them, and what it is multiplied with is rounded the same way
    /// in every run. Other products, and the other engines, compute in 32. It is faster and less exact, and takes about
    /// a quarter of the memory of the weight on top of it.
    /// </summary>
    Int8
}
