namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The short way to declare a <see cref="TensorOperation"/>. The build writes the method and checks what goes with it:
/// <code>
/// static partial class MyOperations
/// {
///     [Operation("rk, rk -> r", Adds = "k")]
///     public static partial Tensor RowDot(Tensor a, Tensor b);
///
///     static void RowDotCpu(ReadOnlySpan&lt;float&gt; a, ReadOnlySpan&lt;float&gt; b, Span&lt;float&gt; result, int k) { ... }
///
///     static (Tensor?, Tensor?) RowDotGradient(Tensor a, Tensor b, Tensor output, Tensor gradient) =&gt; ...;
/// }
/// </code>
/// RowDotCpu takes each input, then the output, and then an int for each axis of which it wants the size, named by its
/// letter. RowDotGradient takes each input, the output and the gradient of the loss for that, and gives one gradient for
/// each input. <c>MyOperations.RowDotOperation</c> is the declared operation, to <see cref="TensorOperation.Check"/>.
/// </summary>
/// <param name="shape">A letter for each axis of each input and of the output, such as "rk, rk -> r".</param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OperationAttribute(string shape) : Attribute
{
    public string Shape => shape;

    /// <summary>The axes along which parts of the work add up. See <see cref="TensorOperation"/>.</summary>
    public string Adds { get; set; } = "";

    /// <summary>Said where there is no gradient, instead of writing one.</summary>
    public bool NoGradient { get; set; }

    /// <summary>
    /// Translates the processor code into CUDA and Metal, when the program is built. For work that one loop over the output
    /// does, each turn alone: each turn is a thread. What cannot be translated does not build. A <c>...Cuda</c> or
    /// <c>...Metal</c> constant that is written is used instead.
    /// </summary>
    public bool Gpu { get; set; }

    /// <summary>
    /// With a <c>const string RowDotCuda</c> or <c>RowDotMetal</c>: the axes whose sizes give how many threads it runs on. See <see cref="GpuCode"/>.
    /// </summary>
    public string Threads { get; set; } = "";

    /// <summary>How many threads are in a group of the GPU code.</summary>
    public int Group { get; set; } = 256;
}
