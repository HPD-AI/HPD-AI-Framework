using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Container;
using HPD.Environment.Sandboxing.Platforms.Linux;

namespace HPD.Environment.Sandboxing.Helper;

/// <summary>
/// Turns the rules of a sandbox into the command that enforces them, inside the container where it runs, and keeps the internet filters.
/// It starts nothing itself: <c>hpd-sandbox-run</c> becomes the command, so that its input and output are the engine's.
/// </summary>
/// <param name="programs">The folder with bubblewrap and <c>hpd-sandbox-init</c>.</param>
/// <param name="project">The folder to whose owner it belongs what commands make as root; null for root.</param>
internal sealed class SandboxHelperServer(string programs, string? project) : IAsyncDisposable
{
    private static readonly TimeSpan EndLimit = TimeSpan.FromSeconds(5);

    private readonly SandboxIsolationManager _manager = new(new LinuxSandboxHost
    {
        Bubblewrap = Path.Combine(programs, "bwrap"),
        UserMapper = Path.Combine(programs, "hpd-sandbox-run"),
        Init = Path.Combine(programs, LinuxSandboxInit.FileName),
        InContainer = true,
        Owner = project is null ? default : LinuxProcess.OwnerOf(project),
    }, new ContainerLog());
    private readonly ConcurrentDictionary<string, OpenSandbox> _sandboxes = new(StringComparer.Ordinal);

    public async Task ServeAsync(string socketPath, CancellationToken cancellationToken)
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        // No sandbox can reach it, because each has a /tmp of its own. The container's other users could.
        File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(128);
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            _ = AnswerAsync(client, cancellationToken);
        }
    }

    private async Task AnswerAsync(Socket client, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new NetworkStream(client, ownsSocket: true);
            IReadOnlyList<string> answer;
            try
            {
                byte[] length = new byte[sizeof(int)];
                await stream.ReadExactlyAsync(length, cancellationToken).ConfigureAwait(false);
                byte[] json = new byte[BinaryPrimitives.ReadInt32LittleEndian(length)];
                await stream.ReadExactlyAsync(json, cancellationToken).ConfigureAwait(false);
                answer = await HandleAsync(ContainerSandboxRequest.FromJson(json), ProcessOf(client), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                answer = ["failed", $"The sandbox could not start: {error.Message}"];
            }

            await stream.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(answer.Select(text => text + '\0'))), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
        {
            // Whoever asked is gone, or the container ends.
        }
    }

    private async Task<IReadOnlyList<string>> HandleAsync(ContainerSandboxRequest request, int client, CancellationToken cancellationToken)
    {
        switch (request)
        {
            case RunInSandbox run:
                return await RunAsync(run, client, cancellationToken).ConfigureAwait(false);
            case StopInSandbox stop:
                if (Open(stop.Sandbox).Stop(stop.Process) is { } process)
                    await EndAsync(process, stop.Grace).ConfigureAwait(false);
                return ["done"];
            case ConnectToSandbox connect:
                return _sandboxes.TryGetValue(connect.Sandbox, out var offering)
                    ? ["connect", Path.Combine(SandboxPorts.Folder(offering.TemporaryFiles), SandboxPorts.Name(connect.Port))]
                    : ["failed", "The sandbox has ended."];
            case CloseSandbox close:
                await CloseAsync(close.Sandbox).ConfigureAwait(false);
                return ["done"];
            default:
                throw new NotSupportedException($"The helper does not know the request '{request.GetType().Name}'.");
        }
    }

    private OpenSandbox Open(string name) => _sandboxes.GetOrAdd(name, static _ => new OpenSandbox());

    private async Task<IReadOnlyList<string>> RunAsync(RunInSandbox run, int client, CancellationToken cancellationToken)
    {
        var sandbox = Open(run.Sandbox);
        var rules = run.Rules with
        {
            ProviderExtensions = [.. run.Rules.ProviderExtensions, SandboxPrivateTemp.Extension(sandbox.TemporaryFiles)],
        };
        var command = CommandInvocation.From(
            run.FileName ?? LinuxSandboxInit.InSandbox, run.FileName is null ? [LinuxSandboxInit.Check] : run.Arguments, run.WorkingDirectory)
            with { Ports = run.Ports };
        var prepared = await _manager.WrapCommandAsync(command, rules, run.Sandbox, cancellationToken).ConfigureAwait(false);

        if (LinuxProcess.Find(client) is not { } process || !sandbox.Start(run.Process, process))
            return ["failed", "The process was stopped before it started."];

        var variables = new Dictionary<string, string?>(run.Environment, StringComparer.Ordinal);
        foreach (var (name, value) in prepared.Environment)
            variables[name] = value;
        return
        [
            "run",
            Number(prepared.ArgumentList.Count + 1), prepared.FileName, .. prepared.ArgumentList,
            Number(variables.Count), .. variables.Select(variable => variable.Value is null ? variable.Key : $"{variable.Key}={variable.Value}"),
        ];

        static string Number(int count) => count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Ends a command's bubblewrap, and with it everything the command started.</summary>
    private static async Task EndAsync(LinuxProcess process, TimeSpan? grace)
    {
        // bubblewrap ends at once when it is asked to. The first process inside passes the question on to the command.
        var inside = process.Children;
        if (grace != TimeSpan.Zero)
        {
            foreach (var asked in inside.Count > 0 ? inside : [process])
                asked.Signal(LinuxProcess.Terminate);
            if (grace is null || await process.HasEndedAsync(grace.Value).ConfigureAwait(false))
                return;
        }

        process.Signal(LinuxProcess.Kill);
        foreach (var ended in inside.Prepend(process))
        {
            if (!await ended.HasEndedAsync(EndLimit).ConfigureAwait(false))
                throw new TimeoutException($"Process {ended.Id} did not end.");
        }
    }

    private async Task CloseAsync(string name)
    {
        if (!_sandboxes.TryRemove(name, out var sandbox))
            return;
        try
        {
            await Task.WhenAll(sandbox.StopAll().Select(process => EndAsync(process, TimeSpan.Zero))).ConfigureAwait(false);
        }
        finally
        {
            await _manager.CloseSandboxAsync(name).ConfigureAwait(false);
            sandbox.DeleteTemporaryFiles();
        }
    }

    /// <summary>The process at the other end. The engine starts it, so it cannot be told what its number is.</summary>
    private static int ProcessOf(Socket client)
    {
        const int SocketLevel = 1, PeerCredentials = 17;
        Span<byte> credentials = stackalloc byte[12];
        client.GetRawSocketOption(SocketLevel, PeerCredentials, credentials);
        return BinaryPrimitives.ReadInt32LittleEndian(credentials);
    }

    public ValueTask DisposeAsync() => _manager.DisposeAsync();

    /// <summary>One sandbox: its temporary files and its processes.</summary>
    private sealed class OpenSandbox
    {
        private readonly Lock _lock = new();
        private readonly Lazy<string> _temporaryFiles = new(SandboxPrivateTemp.Create);

        // A process that was stopped before it started has no value.
        private readonly Dictionary<string, LinuxProcess?> _processes = new(StringComparer.Ordinal);
        private bool _closed;

        public string TemporaryFiles => _temporaryFiles.Value;

        public bool Start(string name, LinuxProcess process)
        {
            lock (_lock)
            {
                if (_closed || _processes.ContainsKey(name))
                    return false;
                foreach (var (ended, _) in _processes.Where(known => known.Value is { IsRunning: false }).ToArray())
                    _processes.Remove(ended);
                _processes[name] = process;
                return true;
            }
        }

        public LinuxProcess? Stop(string name)
        {
            lock (_lock)
            {
                if (!_processes.TryGetValue(name, out var process))
                    _processes[name] = null;
                return process;
            }
        }

        public IReadOnlyList<LinuxProcess> StopAll()
        {
            lock (_lock)
            {
                _closed = true;
                return [.. _processes.Values.OfType<LinuxProcess>()];
            }
        }

        public void DeleteTemporaryFiles()
        {
            if (_temporaryFiles.IsValueCreated)
                SandboxPrivateTemp.Delete(_temporaryFiles.Value);
        }
    }
}
