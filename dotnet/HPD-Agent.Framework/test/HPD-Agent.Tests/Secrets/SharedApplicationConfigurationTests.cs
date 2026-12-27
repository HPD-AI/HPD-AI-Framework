using System.Collections.Concurrent;
using System.Net.Sockets;
using HPD.Agent.Secrets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HPD.Agent.Tests.Secrets;

/// <summary>
/// Runtimes that are open together share one application configuration. Each used to watch the files itself, so on
/// Linux the runtimes past the user's 128 inotify instances silently had no key from appsettings.json.
/// </summary>
[Collection(ApplicationConfigurationLifetimeCollection.Name)]
public sealed class SharedApplicationConfigurationTests : IDisposable
{
    private readonly string _previous = Directory.GetCurrentDirectory();
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-appsettings-").FullName;

    public SharedApplicationConfigurationTests() => Directory.SetCurrentDirectory(_directory);

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_previous);
        Directory.Delete(_directory, recursive: true);
    }

    private string Settings => Path.Combine(_directory, "appsettings.json");

    private void WriteKey(string value) => File.WriteAllText(Settings, $$"""{ "shared-config-test": { "ApiKey": "{{value}}" } }""");

    private static AgentRuntimeBuilder Builder() => new AgentRuntimeBuilder()
        .WithHostAutoApproval()
        .AddAgent("shared-config-test", new AgentConfig { Name = "shared-config-test" });

    private static async Task<string?> KeyAsync(AgentRuntime runtime) =>
        (await runtime.SecretResolver.ResolveAsync("shared-config-test:ApiKey"))?.Value;

    [Fact]
    public async Task ManyOpenRuntimes_AllReadAKeyFromAppSettings()
    {
        WriteKey("from-file");
        var runtimes = new List<AgentRuntime>();
        try
        {
            for (var index = 0; index < 200; index++)
                runtimes.Add(await Builder().BuildAsync());

            var missing = 0;
            foreach (var runtime in runtimes)
                if (await KeyAsync(runtime) != "from-file")
                    missing++;
            Assert.Equal(0, missing);
        }
        finally
        {
            foreach (var runtime in runtimes)
                await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClosingOneRuntime_LeavesTheOthersTheirKeyAndTheFilesChanges()
    {
        WriteKey("first");
        await using var kept = await Builder().BuildAsync();
        var closed = await Builder().BuildAsync();
        await closed.DisposeAsync();
        await closed.DisposeAsync(); // releases its share once

        Assert.Equal("first", await KeyAsync(kept));
        WriteKey("second");
        for (var attempt = 0; attempt < 100 && await KeyAsync(kept) != "second"; attempt++)
            await Task.Delay(100);
        Assert.Equal("second", await KeyAsync(kept));
    }

    [Fact]
    public async Task ARuntimeOpenedAfterTheLastOneClosed_ReadsTheFilesAgain()
    {
        await (await Builder().BuildAsync()).DisposeAsync();
        WriteKey("added-later");

        await using var runtime = await Builder().BuildAsync();

        Assert.Equal("added-later", await KeyAsync(runtime));
    }

    [Fact]
    public async Task AFileThatCannotBeRead_IsLoggedByNameOncePerLoggerFactory()
    {
        File.WriteAllText(Settings, "{ not json");
        var log = new RecordingLoggerFactory();

        await using var first = await Builder().WithLogging(log).BuildAsync();
        await using var second = await Builder().WithLogging(log).BuildAsync();
        var later = new RecordingLoggerFactory();
        await using var third = await Builder().WithLogging(later).BuildAsync();

        Assert.Null(await KeyAsync(first));
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains(Settings, StringComparison.Ordinal));
        Assert.Single(later.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains(Settings, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "Enabled": tru, "ApiKey": "MARKER" }""", "line 1")]
    [InlineData("{\n \"ApiKey\": nMARKER }", "line 2")]
    [InlineData("""{ "MARKER": 1, "MARKER": 2 }""", "twice")]
    public async Task AFileThatCannotBeRead_IsLoggedWithoutItsText(string json, string reason)
    {
        File.WriteAllText(Settings, json);
        var log = new RecordingLoggerFactory();

        await using var runtime = await Builder().WithLogging(log).BuildAsync();

        Assert.Contains(log.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains(reason, StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, entry => $"{entry.Message} {entry.Exception}".Contains("MARKER", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFileThatBreaksWhileItIsWatched_IsLoggedWithoutItsText()
    {
        WriteKey("fine");
        var log = new RecordingLoggerFactory();
        await using var runtime = await Builder().WithLogging(log).BuildAsync();

        File.WriteAllText(Settings, """{ "Enabled": tru, "ApiKey": "MARKER" }""");
        for (var attempt = 0; attempt < 100 && !log.Entries.Any(entry => entry.Message.Contains("line 1", StringComparison.Ordinal)); attempt++)
            await Task.Delay(100);

        Assert.Contains(log.Entries, entry => entry.Message.Contains("line 1", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, entry => $"{entry.Message} {entry.Exception}".Contains("MARKER", StringComparison.Ordinal));
        // Still broken for the next runtime, which is told so.
        var later = new RecordingLoggerFactory();
        await using var second = await Builder().WithLogging(later).BuildAsync();
        Assert.Single(later.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains(Settings, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFileThatCouldNotBeOpened_IsReadByARuntimeOpenedLater()
    {
        var log = new RecordingLoggerFactory();
        AgentRuntime first;
        using (CannotBeOpened())
        {
            first = await Builder().WithLogging(log).BuildAsync();
            Assert.Contains(log.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains(Settings, StringComparison.Ordinal));
        }
        await using var _ = first;
        File.Delete(Settings);
        WriteKey("repaired");
        var later = new RecordingLoggerFactory();

        await using var second = await Builder().WithLogging(later).BuildAsync();

        Assert.Equal("repaired", await KeyAsync(second));
        Assert.DoesNotContain(later.Entries, entry => entry.Level >= LogLevel.Warning && entry.Message.Contains(Settings, StringComparison.Ordinal));
    }

    [Fact]
    public void AFileThatCanNeitherBeWatchedNorRead_IsNotReportedOnceItIsRepaired()
    {
        File.WriteAllText(Settings, """{ "Enabled": tru, "ApiKey": "MARKER" }""");
        var log = new RecordingLoggerFactory();
        using var first = Acquire(log);
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains("line 1", StringComparison.Ordinal));
        Assert.Single(log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("cannot be watched", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, entry => $"{entry.Message} {entry.Exception}".Contains("MARKER", StringComparison.Ordinal));

        var stillBroken = new RecordingLoggerFactory();
        using var second = Acquire(stillBroken);
        Assert.Single(stillBroken.Entries, entry => entry.Level == LogLevel.Error);

        WriteKey("repaired");
        var later = new RecordingLoggerFactory();
        using var third = Acquire(later);

        Assert.Equal("repaired", third.Configuration["shared-config-test:ApiKey"]);
        Assert.Equal("repaired", first.Configuration["shared-config-test:ApiKey"]);
        Assert.DoesNotContain(later.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Single(later.Entries, entry => entry.Level == LogLevel.Warning); // still not watched

        SharedApplicationConfiguration.Lease Acquire(ILoggerFactory factory) => SharedApplicationConfiguration.Acquire(
            factory, _directory, null, static _ => throw new IOException("No more inotify instances."));
    }

    /// <summary>Permissions would not stop a test that runs as root. A locked file on Windows, a socket elsewhere, stops everyone.</summary>
    private IDisposable CannotBeOpened()
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(Settings, FileMode.Create, FileAccess.Write, FileShare.None);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint("appsettings.json"));
        return socket;
    }

    [Fact]
    public void ANullInTheCurrentDirectorysFile_HidesTheValueOfTheOutputDirectorys()
    {
        var output = Directory.CreateDirectory(Path.Combine(_directory, "output")).FullName;
        File.WriteAllText(Path.Combine(output, "appsettings.json"), """{ "shared-config-test": { "ApiKey": "lower", "Other": "kept" } }""");
        File.WriteAllText(Settings, """{ "shared-config-test": { "ApiKey": null } }""");

        using var lease = SharedApplicationConfiguration.Acquire(null, output, _directory);

        Assert.True(string.IsNullOrEmpty(lease.Configuration["shared-config-test:ApiKey"]));
        Assert.Equal("kept", lease.Configuration["shared-config-test:Other"]);
        Assert.Equal(["ApiKey", "Other"], lease.Configuration.GetSection("shared-config-test").GetChildren().Select(section => section.Key));

        // Also after a reload, in both directions.
        WriteKey("higher");
        Assert.True(SpinWait.SpinUntil(() => lease.Configuration["shared-config-test:ApiKey"] == "higher", TimeSpan.FromSeconds(10)));
        File.WriteAllText(Settings, """{ "shared-config-test": { "ApiKey": null } }""");
        Assert.True(SpinWait.SpinUntil(() => lease.Configuration["shared-config-test:ApiKey"] is null or "", TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TheApplicationsOwnConfiguration_IsAskedFirst_AndTheFilesStayAFallback()
    {
        File.WriteAllText(Settings, """{ "shared-config-test": { "ApiKey": "from-file", "Other": "only-in-file" } }""");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["shared-config-test:ApiKey"] = "from-application" }).Build();
        await using var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).BuildServiceProvider();

        await using var runtime = await Builder().WithServiceProvider(services).BuildAsync();

        Assert.Equal("from-application", await KeyAsync(runtime));
        Assert.Equal("only-in-file", (await runtime.SecretResolver.ResolveAsync("shared-config-test:Other"))?.Value);
    }

    [Fact]
    public async Task ARuntimeOpenedLater_SeesTheEnvironmentAsItIsThen()
    {
        const string variable = "shared-config-test__FromEnvironment";
        WriteKey("from-file");
        await using var first = await Builder().BuildAsync();
        System.Environment.SetEnvironmentVariable(variable, "set-later");
        try
        {
            await using var second = await Builder().BuildAsync();

            Assert.Equal("set-later", (await second.SecretResolver.ResolveAsync("shared-config-test:FromEnvironment"))?.Value);
            Assert.Equal("from-file", await KeyAsync(second));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task AFileThatWasRepaired_IsNotReportedToARuntimeOpenedLater()
    {
        File.WriteAllText(Settings, "{ not json");
        var log = new RecordingLoggerFactory();
        await using var first = await Builder().WithLogging(log).BuildAsync();
        Assert.Contains(log.Entries, entry => entry.Level == LogLevel.Error);
        WriteKey("repaired");
        for (var attempt = 0; attempt < 100 && await KeyAsync(first) != "repaired"; attempt++)
            await Task.Delay(100);
        Assert.Equal("repaired", await KeyAsync(first));

        var later = new RecordingLoggerFactory();
        await using var second = await Builder().WithLogging(later).BuildAsync();

        Assert.DoesNotContain(later.Entries, entry => entry.Level >= LogLevel.Warning && entry.Message.Contains(Settings, StringComparison.Ordinal));
    }

    [Fact]
    public void ALoggerFactoryThatFails_DoesNotKeepTheConfigurationOpen()
    {
        Assert.Throws<ObjectDisposedException>(() => SharedApplicationConfiguration.Acquire(new DisposedLoggerFactory()));
        WriteKey("added-later");

        // Loaded again, at once: a configuration left open would only see the file when its watch reports it.
        using var lease = SharedApplicationConfiguration.Acquire(null);

        Assert.Equal("added-later", lease.Configuration["shared-config-test:ApiKey"]);
    }

    private sealed class DisposedLoggerFactory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => throw new ObjectDisposedException(nameof(DisposedLoggerFactory));
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}
