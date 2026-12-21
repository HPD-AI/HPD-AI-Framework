using System.Diagnostics;
using HPD.Agent.ToolHarness.Computer.Linux;
using HPD.Agent.ToolHarness.Computer.LiveSmoke;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// Census mode (TreeDistillation.Proposal.md section 6): starts a real app in the accessible session, waits for its window
/// to settle, walks it whole and saves the walk as a tree capture for replay tests. Prints the size the model would see
/// today, so a change to the presentation can be measured against the same trees.
///   hpd-computer-linux-smoke --census &lt;app&gt; &lt;toolkit&gt; &lt;out-dir&gt; -- &lt;command...&gt;
/// </summary>
internal static class Census
{
    public static async Task<int> RunAsync(string app, string toolkit, string outDir, IReadOnlyList<string> command, bool openbox)
    {
        using var wm = openbox ? Process.Start(new ProcessStartInfo("openbox", ["--sm-disable"]) { UseShellExecute = false }) : null;
        if (wm is not null) await Task.Delay(1500);
        await using var backend = await AtspiBackend.ConnectAsync(Deadline.After(TimeSpan.FromSeconds(10)));
        try
        {
            return await CensusRun.RunAsync(backend, "linux census, Xvfb" + (openbox ? " + openbox" : ""), app, toolkit, outDir, command);
        }
        finally
        {
            try { wm?.Kill(); } catch (InvalidOperationException) { }
        }
    }
}
