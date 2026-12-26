namespace HPD.ML.NeuralNetworks;

/// <summary>
/// What kind of numbers a value in a recorded step holds, and how a weight is stored. What goes into and comes out of a
/// network is always <see cref="Float32"/>.
/// </summary>
internal enum ElementType : byte
{
    Float32,
    Float16,
    Int8,

    /// <summary>Bytes in a layout that only its kernel reads.</summary>
    Packed
}
