namespace HPD.ML.NeuralNetworks.Pjrt;

using System.ComponentModel;

/// <summary>
/// Installs the engine. Nothing has to call it: the HPD ML source generator writes a call into each program that
/// references this package.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PjrtPackage
{
    /// <summary>
    /// Every step and prediction is run by XLA from here on. The plugin is loaded at the first one, which fails if there
    /// is none: it never goes back to the built-in engine.
    /// </summary>
    public static void Install() => Engine.Install(new PjrtEngine());
}
