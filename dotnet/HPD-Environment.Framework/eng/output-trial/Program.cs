// A trial: does a short program's output get lost while other programs keep quiet beside it?
using System.Diagnostics;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;

bool windows = OperatingSystem.IsWindows();
Console.WriteLine($"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {System.Environment.ProcessorCount} processors");

var module = new HostProcessProviderModule();
var registry = new EnvironmentProviderRegistry();
registry.RegisterModule(module);
var runtime = new InMemoryEnvironmentRuntime(registry);
var host = await runtime.EnsureHostAsync(new RuntimeHostSpec
{
    PreferredProvider = HostProcessProviderDescriptor.ProviderId,
    Platform = HostProcessProviderDescriptor.CurrentPlatform(),
});
var unit = await runtime.EnsureExecutionUnitAsync(new ExecutionUnitSpec
{
    PreferredHost = new ResourceRef<RuntimeHost>(host.Metadata.Id, host.Metadata.Scope, host.Metadata.Generation),
});
var target = unit.Status.Handle!.Value;

await Row("ours, one after another", 0, 150, 1, Ours);
await Row("plain, one after another", 0, 150, 1, Plain);
await Row("ours, 20 at once", 0, 100, 20, Ours);
await Row("plain, 20 at once", 0, 100, 20, Plain);
foreach (int quiet in new[] { 2, 4, 8, 16, 32 })
{
    await Row($"ours beside {quiet} quiet programs", quiet, 10, 1, Ours);
    await Row($"plain beside {quiet} quiet programs", quiet, 10, 1, Plain);
}

async Task Row(string name, int quiet, int count, int atOnce, Func<Task<Result>> run)
{
    var held = new List<Process>();
    for (int i = 0; i < quiet; i++)
    {
        var process = Start(windows ? ["cmd.exe", "/c", "ping -n 120 127.0.0.1 >nul"] : ["/bin/sh", "-c", "exec sleep 120"]);
        held.Add(process);
        _ = Drain(process.StandardOutput.BaseStream);
        _ = Drain(process.StandardError.BaseStream);
    }

    var results = new List<Result>();
    int most = 0;
    for (int done = 0; done < count; done += atOnce)
    {
        results.AddRange(await Task.WhenAll(Enumerable.Range(0, atOnce).Select(_ => run())));
        most = Math.Max(most, ThreadPool.ThreadCount);
    }

    var lost = results.Where(result => result.Text != "here").ToList();
    var times = results.Select(result => result.Milliseconds).Order().ToList();
    Console.WriteLine($"{name,-36} lost {lost.Count,3} of {results.Count,3}  middle {times[times.Count / 2],5} ms  worst {times[^1],5} ms  worker threads {most,3}"
        + (lost.Count == 0 ? "" : $"  first lost: {lost[0]}"));
    foreach (var process in held)
    {
        process.Kill(entireProcessTree: true);
        process.Dispose();
    }
    await Task.Delay(500);
}

async Task<Result> Ours()
{
    long start = Stopwatch.GetTimestamp();
    var result = await module.ProcessProvider.RunAsync(new ProcessInvocationSpec
    {
        Target = target,
        Command = new ProcessCommandSpec { FileName = windows ? "cmd.exe" : "/bin/sh", Arguments = [windows ? "/c" : "-c", "echo here"] },
        Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Disabled },
    });
    return new(Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.ToArray()).Trim(), (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
        $"exit {result.ExitCode}, gave up waiting for the output: {result.Output.OutputDrainTimedOut}");
}

// The same with nothing of ours; it says when the output came, however late.
async Task<Result> Plain()
{
    long start = Stopwatch.GetTimestamp();
    using var process = Start(windows ? ["cmd.exe", "/c", "echo here"] : ["/bin/sh", "-c", "echo here"]);
    var output = Drain(process.StandardOutput.BaseStream);
    var error = Drain(process.StandardError.BaseStream);
    await process.WaitForExitAsync();
    long exited = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    bool late = false;
    try { await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(2)); }
    catch (TimeoutException) { late = true; }
    string text = await output.WaitAsync(TimeSpan.FromSeconds(60));
    return new(late ? "late" : text.Trim(), (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, $"ended after {exited} ms, output came later: '{text.Trim()}'");
}

static Process Start(string[] command) => Process.Start(new ProcessStartInfo(command[0], command[1..])
{
    RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
})!;

static async Task<string> Drain(Stream stream)
{
    var all = new MemoryStream();
    try { await stream.CopyToAsync(all); }
    catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
    return Encoding.UTF8.GetString(all.ToArray());
}

internal sealed record Result(string Text, long Milliseconds, string How);
