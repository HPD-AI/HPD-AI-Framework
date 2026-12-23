namespace HPD.ML.NeuralNetworks;

/// <summary>Turns a recorded computation into something that runs. Users never see which one does it.</summary>
internal interface IEngine
{
    ICompiled Compile(Graph graph);
}

/// <summary>A compiled graph. Several threads may run it at once.</summary>
internal interface ICompiled
{
    /// <summary>
    /// Takes a value for each graph input, and gives one for each output. The outputs are new arrays that share
    /// nothing with the inputs or with each other.
    /// </summary>
    float[][] Run(IReadOnlyList<float[]> inputs);
}

internal static class Engine
{
    public static IEngine Current { get; } = new SimpleEngine();
}
