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
    FirstAt,

    /// <summary>The nearest whole number, and of two as near, the even one.</summary>
    Round,

    /// <summary>
    /// MatMul of a table and a matrix, where each row of the table is first rounded to signed bytes. Its step is its
    /// largest size / 127, or 1 if that is below the smallest normal float; its numbers are multiplied by 1 / step and
    /// rounded to whole numbers from -127 to 127. The products are added up,
    /// multiplied by that divisor, and then by the scale of the matrix, if it is stored as
    /// <see cref="ElementType.Ternary"/>. A row with a number that is not finite gives NaN. It has no gradient.
    /// </summary>
    ByteMatMul,

    /// <summary>The sine of each number.</summary>
    Sin,

    /// <summary>Each number to the power of its partner.</summary>
    Power,

    /// <summary>1 where a number equals its partner and 0 elsewhere. NaN equals nothing. It has no gradient.</summary>
    IsEqual,

    /// <summary>
    /// For every line of the last axis, the positions of its numbers from smallest to largest. Equal numbers stay in their
    /// order, and NaN comes after all. It has no gradient.
    /// </summary>
    Order,

    /// <summary>
    /// Attention of queries, keys and values: Softmax(q x k^T / Sqrt(width)) x v. Args are whether a query may only look at
    /// the keys up to its own place, and whether the engine may compute in 16 bits.
    /// </summary>
    Attend,

    /// <summary>
    /// For every line of the first, its product with every line of the second, a matrix: a x b^T, without turning b over.
    /// Args are as those of MatMul.
    /// </summary>
    MatMulTransposed,

    /// <summary>
    /// Along one axis, each number added to all before it, or to all after it. Args are the axis, and 1 for those after.
    /// The sums are kept exact enough that a long one loses little, and the first number is given as it is.
    /// </summary>
    CumSum,

    /// <summary>
    /// The floats that a stored matrix in 8 or 4 bits stands for (<see cref="SmallWeights"/>), and of floats the floats
    /// themselves. The built-in engine lets MatMul, MatMulTransposed and Take read a stored matrix as it is.
    /// </summary>
    Widen,

    /// <summary>
    /// The class loss of every place of the class numbers, which are the second input: LogSumExp of the line of scores of
    /// the first input at that place, less the score of the class. A class number of -1 marks a place without an answer,
    /// which gives 0; one that is not whole, below -1 or not below the number of classes fails the run.
    /// </summary>
    ClassLoss,

    /// <summary>
    /// The gradient of <see cref="ClassLoss"/> for the scores: at each place, the third input times Softmax of the line,
    /// less 1 at the class. A place without an answer gives a line of 0.
    /// </summary>
    ClassLossBack,

    /// <summary>One that a <see cref="TensorOperation"/> declares. What it means is in its <see cref="UserOperation"/>.</summary>
    User,

    // Only in what <see cref="Planner"/> makes for several devices that run one program together.

    /// <summary>
    /// The same value spread over the devices in another way, as <see cref="Tensor.Moving"/> says. How the numbers get
    /// there, the engine chooses.
    /// </summary>
    Move,

    /// <summary>The value with 0 in the places of padding, which are part of no value, so that it can be added up.</summary>
    Clear
}

internal static class Ops
{
    /// <summary>
    /// What moves numbers between devices. <see cref="Planner"/> puts these into what each device runs, after gradients are
    /// found: no step records them, no engine for one device computes them, and they have no gradient.
    /// </summary>
    public static readonly Op[] BetweenDevices = [Op.Move, Op.Clear];
}
