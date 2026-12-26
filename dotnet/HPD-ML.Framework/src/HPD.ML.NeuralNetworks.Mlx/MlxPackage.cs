namespace HPD.ML.NeuralNetworks.Mlx;

using System.ComponentModel;

/// <summary>
/// Installs the engine. Nothing has to call it: the HPD ML source generator writes a call into each program that
/// references this package.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class MlxPackage
{
    /// <summary>
    /// Every step and prediction is run by MLX from here on. The library is loaded at the first one, which fails if it
    /// cannot be, or finds no graphics processor: it never goes back to the built-in engine.
    /// </summary>
    public static void Install() => Engine.Install(new MlxEngine());
}
