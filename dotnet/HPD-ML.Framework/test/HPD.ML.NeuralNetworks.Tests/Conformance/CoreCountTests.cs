namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// Changes the number of cores, which is one setting for the whole program. So no other test runs beside these.
/// </summary>
[CollectionDefinition(nameof(CoreCountTests), DisableParallelization = true)]
[Collection(nameof(CoreCountTests))]
public class CoreCountTests
{
    [Theory]
    [EveryEngine(everyOperation: true)]
    [MissingEngine(everyOperation: true)]
    public void TheNumberOfCores_ChangesNoBit(string engine, string operation)
    {
        var tested = Engines.Named(engine).Make();
        int before = Cores.Count;
        try
        {
            foreach (var made in Cases.Every(Enum.Parse<Op>(operation)))
            {
                var graph = made.WithGradients;
                var numbers = made.Numbers();
                float[][]? one = null;
                foreach (int cores in new[] { 1, 2, 3, 7, 64 })
                {
                    Cores.Count = cores;
                    var results = tested.Prepared(graph).Run(numbers);
                    one ??= results;
                    for (int i = 0; i < one.Length; i++)
                        Near.Check(one[i], results[i], Engines.Named(engine).OwnDistance, $"{made.Name}, {cores} cores, output {i}");
                }
            }
        }
        finally
        {
            Cores.Count = before;
        }
    }
}
