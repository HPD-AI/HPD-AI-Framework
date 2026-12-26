namespace HPD.ML.NeuralNetworks.Mkl;

using System.ComponentModel;

/// <summary>
/// Installs the kernel. Nothing has to call it: the HPD ML source generator writes a call into each program that
/// references this package.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MklPackage
{
    /// <summary>The built-in engine takes MKL for the matrix products it is faster at, from here on.</summary>
    public static void Install() => Kernels.Install(new MklKernel());
}
