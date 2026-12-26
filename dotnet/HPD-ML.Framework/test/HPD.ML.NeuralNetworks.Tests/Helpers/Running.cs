namespace HPD.ML.NeuralNetworks.Tests;

internal static class Running
{
    /// <summary>Compiled with no weight frozen.</summary>
    public static IPrepared Prepared(this IEngine engine, Graph graph) => engine.Compile(graph).Prepare(Weights.None);

    /// <summary>Gives the outputs in new arrays. For a graph with held values, give them.</summary>
    public static float[][] Run(this IPrepared program, IReadOnlyList<float[]> inputs, Held? held = null)
    {
        float[][] outputs = [.. program.Graph.Outputs.Select(o => new float[o.Length])];
        program.Run(inputs, held ?? program.Hold(), outputs);
        return outputs;
    }
}
