namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The operations an engine must know, after the two that only stand for numbers from outside.
/// <see cref="SimpleEngine"/> defines what each one means.
/// </summary>
internal enum Op
{
    Input, Weight,
    Fill, Constant, Add, Subtract, Multiply, Divide, Scale, Exp, Log, Sqrt, Sigmoid, Tanh, IsPositive,
    Sum, Max, Broadcast, Reshape, Permute, Slice, Pad,
    MatMul, Conv, ConvInput, ConvWeight, Take, AddAt,
    Select, While
}
