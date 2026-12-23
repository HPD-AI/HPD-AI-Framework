namespace HPD.ML.NeuralNetworks;

/// <summary>Turns a recorded computation into something that runs. Users never see which one does it.</summary>
internal interface IEngine
{
    ICompiled Compile(Graph graph);
}

/// <summary>A compiled graph. Several threads may run it at once.</summary>
internal interface ICompiled
{
    Graph Graph { get; }

    /// <summary>
    /// Takes an array for each graph input, and fills one for each output. The arrays of the outputs must be other ones
    /// than those of the inputs. If it fails, they may be half filled.
    /// </summary>
    /// <remarks>It makes no arrays that grow with the size of the numbers: training would leave them behind at every step.</remarks>
    void Run(IReadOnlyList<float[]> inputs, float[][] outputs);
}

internal static class Engine
{
    public static IEngine Current { get; } = new SimpleEngine();

    /// <summary>Gives the outputs in new arrays.</summary>
    public static float[][] Run(this ICompiled program, IReadOnlyList<float[]> inputs)
    {
        float[][] outputs = [.. program.Graph.Outputs.Select(o => new float[o.Length])];
        program.Run(inputs, outputs);
        return outputs;
    }
}
