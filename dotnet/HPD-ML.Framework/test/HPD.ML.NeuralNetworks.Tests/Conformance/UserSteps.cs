namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// A step of a user's operation, for the tests of what kernels there are: no built-in operation is one. It is here because
/// the engine packages' tests are made of this folder.
/// </summary>
internal static class UserSteps
{
    private static readonly TensorOperation Copy = new("copy", "rk -> rk",
        (in OperationCall call) => call.Input(0).CopyTo(call.Output), TensorOperation.NoGradient);

    public static Tensor[] All => [Copy.Apply(new Tensor(Op.Weight, [3, 4]))];
}
