namespace HPD.ML.NeuralNetworks;

/// <summary>Turns each word number into a list of learned numbers.</summary>
/// <remarks>
/// Every training step goes through the whole table, so a very large one costs time and memory in each, unless the
/// optimizer has <see cref="Optimizer.OnlyUsedRows"/>.
/// </remarks>
/// <param name="words">How many different numbers there are, counting 0.</param>
/// <param name="size">How many learned numbers each one gets.</param>
public sealed partial class Embedding(int words, int size) : Module
{
    private readonly Weight table = new() { LookedUp = true };

    /// <summary>The learned numbers: words by size.</summary>
    public Weight Table => table;

    /// <summary>By <see cref="Shard.Outputs"/>: each device holds some of the learned numbers of every word.</summary>
    protected override void Splits(SplitRules splits)
    {
        splits.Along(Shard.Outputs, table, 1);
        splits.Refuse(Shard.Inputs, "A word table is split by Shard.Outputs or not at all.");
    }

    protected override Tensor Compute(Tensor x) => Tensor.Take(table.Of(words, size), x);
}
