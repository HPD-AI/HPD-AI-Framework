using System.Collections.Concurrent;
using System.Diagnostics;

namespace HPD.Environment.HostProcess;

/// <summary>
/// Starts processes that die with this one. Linux ties that to the thread that started the child, not to the process
/// (PR_SET_PDEATHSIG, which Bubblewrap's --die-with-parent sets), and the runtime retires idle pool threads: a sandbox
/// started on one would be killed some seconds later, while in use. So on Linux every start runs on one thread that lives
/// as long as the process does.
/// </summary>
internal static class ProcessStarter
{
    private static readonly Lazy<BlockingCollection<Action>> Work = new(() =>
    {
        var work = new BlockingCollection<Action>();
        new Thread(() => { foreach (var start in work.GetConsumingEnumerable()) start(); }) { IsBackground = true, Name = "hpd-process-starter" }.Start();
        return work;
    });

    /// <summary><see cref="Process.Start()"/>, on the thread the child's life may depend on.</summary>
    public static bool Start(Process process)
    {
        if (!OperatingSystem.IsLinux()) return process.Start();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Work.Value.Add(() =>
        {
            try { done.SetResult(process.Start()); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task.GetAwaiter().GetResult();
    }
}
