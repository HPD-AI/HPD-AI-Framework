namespace HPD.ML.NeuralNetworks;

/// <summary>
/// What kind of numbers a value in a recorded step holds, and how a weight is stored. What goes into and comes out of a
/// network is always <see cref="Float32"/>.
/// </summary>
internal enum ElementType : byte
{
    Float32,
    Float16,
    /// <summary>For a stored matrix: 8 bits each, with a scale for every 32. <see cref="SmallWeights"/> says how.</summary>
    Int8,

    /// <summary>Bytes in a layout that only its kernel reads.</summary>
    Packed,

    /// <summary>-1, 0 and 1 in 2 bits each, with one scale for all of them. <see cref="Ternary"/> says how.</summary>
    Ternary,

    /// <summary>4 bits each, with a scale and a zero point for every 32. <see cref="SmallWeights"/> says how.</summary>
    Int4
}
