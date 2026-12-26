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
    Packed,

    /// <summary>-1, 0 and 1 in 2 bits each, with one scale for all of them. <see cref="Ternary"/> says how.</summary>
    Ternary
}
