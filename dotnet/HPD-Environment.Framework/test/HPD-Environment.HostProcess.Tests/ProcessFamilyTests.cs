using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HPD.Environment.Runtime;
using Xunit;

namespace HPD.Environment.HostProcess.Tests;

public sealed class ProcessFamilyTests
{
    /// <summary>A shell that starts another one, and a program below each.</summary>
    private static async Task<(Process Root, List<Process> Below)> StartAsync()
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("sleep 60 & echo $!; /bin/sh -c 'echo $$; sleep 60 & echo $!; wait' & wait");
        var root = Process.Start(start)!;
        List<Process> below = [];
        for (int i = 0; i < 3; i++)
            below.Add(Process.GetProcessById(int.Parse((await root.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)))!)));
        return (root, below);
    }

    private static async Task EndsAsync(Process process)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(limit.Token);
        process.Dispose();
    }

    [Fact]
    public async Task KillTree_EndsAllBelow()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, below) = await StartAsync();

        root.KillTree();

        await EndsAsync(root);
        foreach (var process in below)
            await EndsAsync(process);
    }

    [Fact]
    public async Task KillTree_OfOneThatHasEnded_DoesNothing()
    {
        if (OperatingSystem.IsWindows()) return;
        using var process = Process.Start("/bin/sh", ["-c", "exit 0"]);
        await process.WaitForExitAsync();

        process.KillTree();
    }

    /// <summary>On macOS .NET's own way tells everything in the process group of the caller to end as well, one time in some.</summary>
    [Fact]
    public async Task KillTree_TellsNothingToTheCallersOwnGroup()
    {
        if (OperatingSystem.IsWindows()) return;
        var told = new ConcurrentQueue<PosixSignal>();
        void Note(PosixSignalContext context)
        {
            told.Enqueue(context.Signal);
            context.Cancel = true;
        }

        using var hangUp = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Note);
        using var end = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Note);
        for (int i = 0; i < 60; i++)
        {
            var (root, below) = await StartAsync();
            root.KillTree();
            await EndsAsync(root);
            foreach (var process in below)
                await EndsAsync(process);
        }

        // What is told arrives a moment later.
        await Task.Delay(200);
        Assert.Empty(told);
    }
}
