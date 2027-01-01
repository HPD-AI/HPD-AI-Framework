using HPDOS.ToolHarnesses.Middleware;
using Xunit;

namespace HPD.Agent.ToolHarness.Coding.Tests;

public sealed class LanguageServerWorkTests
{
    /// <summary>Otherwise a server that just finished looks like one that has been idle for long, and its old answer like its last.</summary>
    [Fact]
    public void WorkThatIsNotOpenAnyMore_IsAlwaysAmongWhatIsDone()
    {
        var work = new LanguageServerWork();
        long began = 0;
        var over = false;
        var writer = new System.Threading.Thread(() =>
        {
            for (var piece = 0; piece < 300_000; piece++)
            {
                work.Begin("load");
                Volatile.Write(ref began, DateTimeOffset.UtcNow.UtcTicks);
                work.End("load");
                Volatile.Write(ref began, 0);
            }
            Volatile.Write(ref over, true);
        });
        writer.Start();

        var missed = 0;
        while (!Volatile.Read(ref over))
        {
            var since = Volatile.Read(ref began);
            if (since == 0 || work.Open.Any())
                continue;
            var ended = work.Done is [.., var last] ? last.Ended.UtcTicks : 0;
            if (ended < since)
                missed++;
        }
        writer.Join();

        Assert.Equal(0, missed);
    }
}
