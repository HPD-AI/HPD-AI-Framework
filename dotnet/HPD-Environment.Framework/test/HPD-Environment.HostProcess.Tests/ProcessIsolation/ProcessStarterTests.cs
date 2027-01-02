namespace HPD.Environment.HostProcess.Tests.ProcessIsolation;

using System.Diagnostics;
using FluentAssertions;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

public sealed class ProcessStarterTests
{
    /// <summary>
    /// Linux ties a sandbox's life to the thread that started it, and the runtime retires idle pool threads: a sandbox must
    /// outlive the thread its start was asked on.
    /// </summary>
    [SkippableFact]
    public async Task A_sandbox_outlives_the_thread_that_asked_for_its_start()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap"), "Bubblewrap is Linux's sandbox.");
        using var sandbox = new Process { StartInfo = new ProcessStartInfo("/usr/bin/bwrap", ["--die-with-parent", "--ro-bind", "/", "/", "/bin/sh", "-c", "echo up; exec sleep 30"]) { RedirectStandardOutput = true } };
        var asking = new Thread(() => ProcessStarter.Start(sandbox));
        asking.Start();
        asking.Join();
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var up = await sandbox.StandardOutput.ReadLineAsync(limit.Token);
            Skip.If(up is null && sandbox.WaitForExit(1000) && sandbox.ExitCode == 1, "Bubblewrap cannot make its namespaces here.");
            up.Should().Be("up");
            sandbox.WaitForExit(500).Should().BeFalse("the thread that asked for it has ended, and the sandbox has not");
        }
        finally
        {
            if (!sandbox.HasExited) sandbox.KillTree();
        }
    }

    [Fact]
    public void A_start_that_fails_throws_to_the_caller()
    {
        using var missing = new Process { StartInfo = new ProcessStartInfo("/no/such/program") };
        FluentActions.Invoking(() => ProcessStarter.Start(missing)).Should().Throw<System.ComponentModel.Win32Exception>();
    }
}
