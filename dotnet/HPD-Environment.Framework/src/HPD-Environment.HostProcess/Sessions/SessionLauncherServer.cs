using System.Collections;
using System.Threading.Channels;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The launcher's side of one connection: reads <see cref="SessionFrame.Start"/>, spawns the process in this
/// (the launcher's) GUI session as this account (posix_spawn on macOS and Linux, CreateProcess in a job on Windows), relays its output and exit, passes standard input and signals
/// on, and kills its process group if the connection ends first. The caller has already checked who connected.
/// </summary>
internal static class SessionLauncherServer
{
    private const int SigKill = 9;

    /// <param name="admit">
    /// Checked once the first frame has arrived, before anything runs: false ends the connection. (A Windows pipe
    /// server can learn who its client is only after reading from it: ImpersonateNamedPipeClient.)
    /// </param>
    public static async Task RunAsync(Stream connection, IReadOnlyDictionary<string, string>? baseEnvironment = null,
        CancellationToken ct = default, Func<bool>? admit = null)
    {
        var gate = new SemaphoreSlim(1, 1);
        async Task Send(SessionFrame kind, ReadOnlyMemory<byte> payload)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { await SessionLauncherProtocol.WriteAsync(connection, kind, payload, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        }

        var first = await SessionLauncherProtocol.ReadAsync(connection, ct).ConfigureAwait(false);
        if (first is not { Kind: SessionFrame.Start } start) return;
        if (admit is not null && !admit()) return;
        ISessionChild child;
        try
        {
            var request = SessionStart.Decode(start.Payload);
            var environment = Environment(baseEnvironment, request.Environment);
            child = OperatingSystem.IsWindows()
                ? WindowsSessionChild.Spawn(request, environment)
                : PosixChild.Spawn(request, environment);
        }
        catch (Exception e)
        {
            await Send(SessionFrame.Error, System.Text.Encoding.UTF8.GetBytes($"{e.GetType().Name}: {e.Message}")).ConfigureAwait(false);
            return;
        }

        using (child)
        {
            await Send(SessionFrame.Started, SessionLauncherProtocol.Int(child.Pid)).ConfigureAwait(false);
            var stdout = Pump(child.StandardOutput, SessionFrame.Stdout, Send);
            var stderr = child.StandardError is { } e ? Pump(e, SessionFrame.Stderr, Send) : Task.CompletedTask;
            var exit = Task.Factory.StartNew(child.WaitForExit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var input = Task.Run(() => ReadInputAsync(connection, child, ct), CancellationToken.None);

            var ended = await Task.WhenAny(exit, input).ConfigureAwait(false);
            if (ended == input)
            {
                // The provider went away (or stopped reading): the process does not outlive its connection.
                child.SignalGroup(SigKill);
                await exit.ConfigureAwait(false);
                return;
            }

            // The output pipes close when the last process holding them exits; a child that leaves descendants
            // behind is not waited for beyond a moment.
            await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false);
            var (code, signal) = await exit.ConfigureAwait(false);
            try { await Send(SessionFrame.Exited, SessionLauncherProtocol.Exit(code, signal)).ConfigureAwait(false); }
            catch (IOException) { }
        }
    }

    private static Dictionary<string, string> Environment(IReadOnlyDictionary<string, string>? baseEnvironment,
        IReadOnlyList<KeyValuePair<string, string?>> overrides)
    {
        // Windows variable names are case-insensitive (Path and PATH are one variable).
        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (baseEnvironment is not null)
            foreach (var (k, v) in baseEnvironment) environment[k] = v;
        else
            foreach (DictionaryEntry e in System.Environment.GetEnvironmentVariables())
                environment[(string)e.Key] = (string?)e.Value ?? "";
        foreach (var (name, value) in overrides)
            if (value is null) environment.Remove(name);
            else environment[name] = value;
        return environment;
    }

    private static Task Pump(Stream from, SessionFrame kind, Func<SessionFrame, ReadOnlyMemory<byte>, Task> send) =>
        Task.Run(async () =>
        {
            var buffer = new byte[16384];
            try
            {
                int n;
                while ((n = await from.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    await send(kind, buffer.AsMemory(0, n).ToArray()).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        });

    /// <summary>Standard input and signals from the provider, until the connection ends.</summary>
    private static async Task ReadInputAsync(Stream connection, ISessionChild child, CancellationToken ct)
    {
        // Given to the child beside the reading: one that does not take its input is still sent a signal, and still ends with the connection.
        var input = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new() { SingleReader = true, SingleWriter = true });
        _ = Task.Run(() => GiveInputAsync(input.Reader, child, ct), CancellationToken.None);
        try
        {
            while (await SessionLauncherProtocol.ReadAsync(connection, ct).ConfigureAwait(false) is { } frame)
                switch (frame.Kind)
                {
                    case SessionFrame.Stdin:
                        input.Writer.TryWrite(frame.Payload);
                        break;
                    case SessionFrame.StdinEnd:
                        input.Writer.TryComplete();
                        break;
                    case SessionFrame.Signal:
                        child.SignalGroup(SessionLauncherProtocol.Int(frame.Payload));
                        break;
                }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally { input.Writer.TryComplete(); }
    }

    private static async Task GiveInputAsync(ChannelReader<ReadOnlyMemory<byte>> input, ISessionChild child, CancellationToken ct)
    {
        try
        {
            await foreach (var bytes in input.ReadAllAsync(ct).ConfigureAwait(false))
                if (child.StandardInput is { } stdin)
                {
                    await stdin.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await stdin.FlushAsync(ct).ConfigureAwait(false);
                }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // It closed its end, or has ended.
        }
        child.CloseStandardInput();
    }
}
