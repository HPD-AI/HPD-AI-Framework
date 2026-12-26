namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The operations an engine must know, after the two that only stand for numbers from outside.
/// <see cref="PlainKernel"/> defines what each one means.
/// </summary>
internal enum Op
{
    Input, Weight,
    Fill, Constant, Add, Subtract, Multiply, Divide, Scale, Exp, Log, Sqrt, Sigmoid, Tanh, Relu, IsPositive, Cos,
    Sum, Max, Broadcast, Reshape, Permute, Slice, Pad,
    MatMul, Conv, ConvInput, ConvWeight, MaxPool, MaxPoolBack, Take, AddAt,
    Select, While,

    /// <summary>A copy with a slice along one axis replaced, from a position that may depend on the numbers.</summary>
    Put,

    /// <summary>For every number in a list, the place where that number first is in it. The numbers are whole.</summary>
    FirstAt
}
