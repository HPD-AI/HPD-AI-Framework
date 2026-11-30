#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace HPD.RealtimeMedia.Examples.Tests;

/// <summary>
/// Runs only with <c>HPD_EXAMPLES_TESTS=1</c>: every test builds or runs file-based apps with the .NET SDK, which takes
/// minutes, so the default test run skips them.
/// </summary>
public sealed class ExamplesFactAttribute : FactAttribute
{
    /// <summary>The environment variable that turns the example tests on.</summary>
    public const string Gate = "HPD_EXAMPLES_TESTS";

    /// <summary>The reason the tests are skipped without the gate.</summary>
    public const string SkipReason = "The example tests build and run every file in examples/ with the .NET SDK (several minutes); set HPD_EXAMPLES_TESTS=1 to run them.";

    public ExamplesFactAttribute()
    {
        if (!Enabled)
        {
            Skip = SkipReason;
        }
    }

    internal static bool Enabled => Environment.GetEnvironmentVariable(Gate) == "1";
}

/// <inheritdoc cref="ExamplesFactAttribute"/>
public sealed class ExamplesTheoryAttribute : TheoryAttribute
{
    public ExamplesTheoryAttribute()
    {
        if (!ExamplesFactAttribute.Enabled)
        {
            Skip = ExamplesFactAttribute.SkipReason;
        }
    }
}

/// <summary>Locates the examples and runs the .NET SDK on them.</summary>
internal static partial class Examples
{
    /// <summary>The repository root: the folder holding <c>dotnet/shared</c>, where the examples' headers run them from.</summary>
    public static string Repository { get; } = FindRepository();

    /// <summary>The examples folder.</summary>
    public static string Folder { get; } = Path.Combine(Repository, "dotnet", "shared", "src", "HPD-RealtimeMedia", "examples");

    /// <summary>Every example file name, such as <c>echo-call.cs</c>.</summary>
    public static IEnumerable<object[]> Files() =>
        Directory.GetFiles(Folder, "*.cs").Select(Path.GetFileName).Order(StringComparer.Ordinal).Select(name => new object[] { name! });

    public static string PathOf(string file) => Path.Combine(Folder, file);

    /// <summary>The warning lines of a build's output: <c>file(line,col): warning CS1234: ...</c>, <c>warning NU1603: ...</c>, and the like.</summary>
    public static IReadOnlyList<string> Warnings(string output) =>
        [.. output.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => WarningLine().IsMatch(line)).Distinct(StringComparer.Ordinal)];

    /// <summary>A loopback port free for both UDP and TCP, for an example's SIP listener.</summary>
    public static int FreeSipPort()
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            using var tcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            tcp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)tcp.LocalEndPoint!).Port;
            try
            {
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException)
            {
            }
        }

        throw new InvalidOperationException("No loopback port is free for both UDP and TCP.");
    }

    private static string FindRepository()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "examples")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the repository root holding dotnet/shared/src/HPD-RealtimeMedia/examples.");
    }

    // MSBuild's canonical warning format: an optional origin, then "warning", an optional code, and a colon.
    [GeneratedRegex(@"(^|[\s:)])warning(\s+[A-Za-z]+\d+)?\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex WarningLine();
}

/// <summary>A <c>dotnet</c> child process with its output collected line by line; disposing kills its process tree.</summary>
internal sealed class DotnetProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly ConcurrentQueue<string> lines = new();
    private readonly StringBuilder output = new();
    private readonly Lock gate = new();
    private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int outputStreams = 2;

    private DotnetProcess(Process process) => this.process = process;

    public event Action<string>? LineReceived;

    /// <summary>Everything the process wrote to standard output and standard error so far.</summary>
    public string Output
    {
        get
        {
            lock (gate)
            {
                return output.ToString();
            }
        }
    }

    public int ExitCode => process.ExitCode;

    /// <summary>Starts <c>dotnet</c> with <paramref name="arguments"/> in the repository root.</summary>
    public static DotnetProcess Start(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Examples.Repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["MSBUILDTERMINALLOGGER"] = "off";
        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                start.Environment[key] = value;
            }
        }

        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var running = new DotnetProcess(process);
        process.OutputDataReceived += (_, e) => running.Receive(e.Data);
        process.ErrorDataReceived += (_, e) => running.Receive(e.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return running;
    }

    /// <summary>Runs <c>dotnet</c> to completion and returns its exit code and output.</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> arguments, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment = null)
    {
        await using DotnetProcess running = Start(arguments, environment);
        await running.WaitForExitAsync(timeout);
        return (running.ExitCode, running.Output);
    }

    /// <summary>Waits for the process to exit and for all its output; throws <see cref="TimeoutException"/> with the output so far.</summary>
    public async Task WaitForExitAsync(TimeSpan timeout)
    {
        try
        {
            await exited.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"dotnet {string.Join(' ', process.StartInfo.ArgumentList)} did not exit within {timeout}. Output:\n{Output}");
        }
    }

    /// <summary>Waits for a line of output that contains <paramref name="text"/>.</summary>
    public async Task WaitForLineAsync(string text, TimeSpan timeout)
    {
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(string line)
        {
            if (line.Contains(text, StringComparison.Ordinal))
            {
                found.TrySetResult();
            }
        }

        LineReceived += Check;
        try
        {
            foreach (string line in lines)
            {
                Check(line);
            }

            Task first = await Task.WhenAny(found.Task, exited.Task, Task.Delay(timeout));
            if (first != found.Task)
            {
                string why = first == exited.Task ? $"exited with {process.ExitCode}" : $"did not print it within {timeout}";
                throw new InvalidOperationException($"Waiting for \"{text}\": dotnet {string.Join(' ', process.StartInfo.ArgumentList)} {why}. Output:\n{Output}");
            }
        }
        finally
        {
            LineReceived -= Check;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Exited meanwhile.
        }

        await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        process.Dispose();
    }

    private void Receive(string? line)
    {
        if (line is null)
        {
            // Each stream ends with a null line; the process has exited once both have and it has.
            if (Interlocked.Decrement(ref outputStreams) == 0)
            {
                _ = Task.Run(async () =>
                {
                    await process.WaitForExitAsync();
                    exited.TrySetResult();
                });
            }

            return;
        }

        lock (gate)
        {
            output.AppendLine(line);
        }

        lines.Enqueue(line);
        LineReceived?.Invoke(line);
    }
}
