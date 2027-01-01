namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// Layers that are tried together, as one network, so that a placement can name them. This project has no source
/// generator, so it says itself what a build would write.
/// </summary>
internal sealed class Together(params Module[] layers) : Module
{
    public override void Describe(ModuleParts parts)
    {
        for (int i = 0; i < layers.Length; i++)
            parts.Add($"layer{i}", layers[i]);
    }

    public static PlacementMap Rows(int devices) => Placement.Rows(Devices.First(devices));

    /// <summary>
    /// Weights split one way and rows shared the other: of 4 devices, 2 share the rows and 2 the weights; with 2 or 3,
    /// all split the weights and each has all rows. On one device, nothing is placed.
    /// </summary>
    public static PlacementMap Split(int devices, Module[] layers, Action<Placing, Direction> split)
    {
        if (devices == 1)
            return Placement.OneDevice;
        int sharing = devices == 4 ? 2 : 1;
        var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
        var network = new Together(layers);
        return Placement.For<Together>(mesh, (p, _) =>
        {
            p.Rows(data);
            split(p, model);
        }).Of(network);
    }
}
