namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;

/// <summary>
/// Every layout of a small value, moved to every other one. The padding of what goes in holds NaN, so that any of it that
/// gets into a number shows.
/// </summary>
public class MoveTests
{
    private const string Meshes = "2, 4, 2x2";

    [Theory]
    [InlineData("2", 5, 7)]
    [InlineData("4", 5, 7)]
    [InlineData("2x2", 5, 7)]
    [InlineData("2x2", 8, 8)]
    [InlineData("2x2", 3, 13)]
    [InlineData("2x2", 1, 2)]
    public void FromEveryLayout_ToEveryOther(string shape, int rows, int columns)
    {
        Assert.Contains(shape, Meshes);
        if (PjrtTests.Missing() is not null)
            return;
        var mesh = new Mesh([.. shape.Split('x').Select(int.Parse)]);
        var library = PjrtLibrary.Load();
        if (library.Devices < mesh.Devices)
            return;
        int[] sizes = [rows, columns];
        var layouts = Layouts(mesh, sizes);
        float[] numbers = [.. Enumerable.Range(1, rows * columns).Select(i => (float)i)];

        var inputs = layouts.Select(l => new Tensor(Op.Input, l.Sizes(sizes))).ToArray();
        var moves = (
            from i in Enumerable.Range(0, layouts.Count)
            from to in layouts
            select (From: i, Node: new Tensor(Op.Move, to.Sizes(sizes), [inputs[i]]) { Moving = new(sizes, layouts[i], to) }, To: to)).ToArray();
        var module = StableHlo.Write(
            [.. inputs.Select(x => new StableHlo.Parameter(x))], [.. moves.Select(m => (m.Node, true))],
            [.. moves.Select(m => m.Node)], [], new Dictionary<Tensor, Tensor>(), mesh);
        var results = Run(library, mesh, module.Text,
            device => [.. layouts.Select(l => Given(mesh, l, device, sizes, numbers))], moves.Length,
            [.. moves.Select(m => Tensor.Count(m.To.Sizes(sizes)))]);

        for (int m = 0; m < moves.Length; m++)
        {
            var to = moves[m].To;
            // Those that hold the same, each group on its own: its parts side by side, and its sums added up.
            var whole = Enumerable.Range(0, mesh.Rank).Where(d => to[d].Holds == Holds.Whole).ToArray();
            foreach (var group in Enumerable.Range(0, mesh.Devices).GroupBy(device => string.Join(',', whole.Select(d => mesh.At(device, d)))))
            {
                var sum = new float[numbers.Length];
                foreach (int device in group)
                {
                    var one = new float[numbers.Length];
                    to.Put(mesh, device, sizes, results[device][m], one);
                    for (int i = 0; i < one.Length; i++)
                        sum[i] += one[i];
                }
                for (int i = 0; i < numbers.Length; i++)
                    Assert.True(Math.Abs(sum[i] - numbers[i]) < 1e-3f,
                        $"From {layouts[moves[m].From]} to {to} on {mesh}, group {group.Key}: number {i} is {sum[i]}, not {numbers[i]}.");
            }
        }
    }

    /// <summary>What a device has of a value in a layout: of parts of a sum, its share of every number.</summary>
    private static float[] Given(Mesh mesh, Layout layout, int device, int[] sizes, float[] numbers)
    {
        float share = 1;
        for (int d = 0; d < mesh.Rank; d++)
            if (layout[d].Holds == Holds.Partial)
                share *= (mesh.At(device, d) + 1f) / (mesh.Size(d) * (mesh.Size(d) + 1) / 2);
        var part = layout.Part(mesh, device, sizes, [.. numbers.Select(n => n * share)]);
        int[] held = layout.Sizes(sizes);
        int[][] places = [.. Enumerable.Range(0, sizes.Length).Select(axis => layout.Places(mesh, device, axis, sizes[axis]))];
        for (int i = 0; i < part.Length; i++)
            if (places[0][i / held[1]] < 0 || places[1][i % held[1]] < 0)
                part[i] = float.NaN;
        return part;
    }

    /// <summary>Whole, split along either axis, parts of a sum, and a cut at multiples of 4, for each direction.</summary>
    private static List<Layout> Layouts(Mesh mesh, int[] sizes)
    {
        List<Layout> layouts = [Layout.Whole(mesh)];
        for (int d = 0; d < mesh.Rank; d++)
            layouts = [.. layouts.SelectMany(layout =>
            {
                int[] held = layout.Sizes(sizes);
                Layout With(Entry entry) => layout.With(d, entry);
                return new[]
                {
                    layout, With(Entry.Split(0, Cut.Of(held[0], mesh.Size(d)))), With(Entry.Split(1, Cut.Of(held[1], mesh.Size(d)))),
                    With(Entry.Split(1, Cut.Of(held[1], mesh.Size(d), 4))), With(Entry.Partial)
                }.Distinct();
            })];
        return layouts;
    }

    private static unsafe float[][][] Run(PjrtLibrary library, Mesh mesh, string module, Func<int, float[][]> given, int made, int[] lengths)
    {
        using var executable = library.Compile(module, [.. Enumerable.Range(0, mesh.Devices)]);
        float[][][] inputs = [.. Enumerable.Range(0, mesh.Devices).Select(given)];
        int count = inputs[0].Length;
        var arguments = new nint[mesh.Devices * count];
        var results = new nint[mesh.Devices * made];
        for (int d = 0; d < mesh.Devices; d++)
            for (int i = 0; i < count; i++)
                arguments[d * count + i] = library.Send(inputs[d][i], [inputs[d][i].Length], d);
        fixed (nint* a = arguments, r = results)
            library.Execute(executable, mesh.Devices, a, count, r, made);
        var outputs = Enumerable.Range(0, mesh.Devices).Select(d => Enumerable.Range(0, made).Select(m =>
        {
            var into = new float[lengths[m]];
            library.Read<float>(results[d * made + m], into);
            return into;
        }).ToArray()).ToArray();
        foreach (nint buffer in arguments.Concat(results))
            library.Destroy(buffer);
        return outputs;
    }
}
