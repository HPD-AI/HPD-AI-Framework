using HPD.TUI.Core;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;

namespace HPD.TUI.Tests;

public sealed class AllocationTests
{
    [Fact]
    public void TerminalGrid_WriteAndAnsiOutput_DoNotAllocateAfterWarmup()
    {
        using var grid = new TerminalGrid(20, 4);
        using var output = new AnsiFrameWriter();

        // What writing itself allocates, it allocates every time. The runtime may add something of its own once.
        var allocated = new long[5];
        for (var round = 0; round < allocated.Length; round++)
        {
            output.Clear();
            grid.Clear();

            var before = GC.GetAllocatedBytesForCurrentThread();

            grid.Write("Hello 😀", Style.Default);
            grid.WriteLineBreak();
            grid.Write("World", Style.Default);
            AnsiGridRenderer.WriteFull(grid, output);

            allocated[round] = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // The first round is the warm-up.
        Assert.True(allocated.Skip(1).Count(static bytes => bytes != 0) <= 1, $"Bytes per round: {string.Join(", ", allocated)}");
    }
}
