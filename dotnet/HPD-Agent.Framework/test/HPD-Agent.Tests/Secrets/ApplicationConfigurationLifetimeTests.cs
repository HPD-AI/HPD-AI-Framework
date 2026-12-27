using Xunit;

namespace HPD.Agent.Tests.Secrets;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ApplicationConfigurationLifetimeCollection
{
    public const string Name = "ApplicationConfigurationLifetime";
}

/// <summary>
/// The runtime builder reads the application's appsettings and user secrets as a fallback for secrets. That
/// configuration watches its files, and every watch holds an inotify instance on Linux, which a user has only 128
/// of by default: a runtime that did not release them starved every other file watcher of the process.
/// </summary>
[Collection(ApplicationConfigurationLifetimeCollection.Name)]
public sealed class ApplicationConfigurationLifetimeTests
{
    [Fact]
    public async Task DisposingTheRuntime_ReleasesTheFileWatchesOfItsSecretConfiguration()
    {
        var before = OpenInotifyInstances();

        for (var index = 0; index < 5; index++)
        {
            var runtime = await new AgentRuntimeBuilder()
                .WithHostAutoApproval()
                .AddAgent("lifetime-test", new AgentConfig { Name = "lifetime-test" })
                .BuildAsync();
            await runtime.DisposeAsync();
        }

        // A disposed watcher closes its instance on a thread of its own, a moment later. A leaked one never closes.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (OpenInotifyInstances() > before && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.True(OpenInotifyInstances() <= before,
            $"Disposed runtimes left inotify instances open (before: {before}, after: {OpenInotifyInstances()}).");
    }

    /// <summary>The inotify instances this process holds; zero where there is no procfs, as the leak is Linux-specific.</summary>
    private static int OpenInotifyInstances()
    {
        if (!Directory.Exists("/proc/self/fd"))
            return 0;
        var count = 0;
        foreach (var descriptor in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
        {
            try
            {
                if (new FileInfo(descriptor).LinkTarget == "anon_inode:inotify")
                    count++;
            }
            catch (IOException) { }
        }
        return count;
    }
}
