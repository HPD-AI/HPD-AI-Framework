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

    /// <summary>
    /// With <see cref="NeuralNetworks.Shard.Outputs"/>, each of the devices that train together holds some of the learned
    /// numbers of every word. The table cannot be split by <see cref="NeuralNetworks.Shard.Inputs"/>.
    /// </summary>
    public Shard Split
    {
        get => table.Home.Split == 1 ? Shard.Outputs : Shard.None;
        init => table.Home = table.Home with
        {
            Split = value switch
            {
                Shard.None => null,
                Shard.Outputs => 1,
                _ => throw new ArgumentException("A word table is split by Outputs or not at all.", nameof(value))
            }
        };
    }

    protected override Tensor Compute(Tensor x) => Tensor.Take(table.Of(words, size), x);
}
