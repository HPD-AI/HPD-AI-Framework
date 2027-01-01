namespace HPD.ML.Core;

using System.Runtime.ExceptionServices;

internal static class Parallelism
{
    /// <summary>Runs all blocks. If some fail, the error is the one that a single thread would have met first.</summary>
    public static void InBlocks(int blocks, Action<int> run)
    {
        var gate = new Lock();
        (int Block, Exception Error)? first = null;
        Parallel.For(0, blocks, (block, state) =>
        {
            try
            {
                run(block);
            }
            catch (Exception error)
            {
                lock (gate)
                    if (first is null || block < first.Value.Block)
                        first = (block, error);
                state.Break(); // which still runs all blocks before this one
            }
        });
        if (first is { } failed)
            ExceptionDispatchInfo.Throw(failed.Error);
    }
}
