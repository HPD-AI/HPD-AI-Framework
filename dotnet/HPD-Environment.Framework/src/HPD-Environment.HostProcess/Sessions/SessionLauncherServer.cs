using System.Collections;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>
/// The launcher's side of one connection: reads <see cref="SessionFrame.Start"/>, spawns the process in this
/// (the launcher's) GUI session as this account, relays its output and exit, passes standard input and signals
/// on, and kills its process group if the connection ends first. The caller has already checked who connected.
/// </summary>
internal static class SessionLauncherServer
{
    private const int SigKill = 9;

    public static async Task RunAsync(Stream connection, IReadOnlyDictionary<string, string>? baseEnvironment = null,
        CancellationToken ct = default)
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
        PosixChild child;
        try
        {
            var request = SessionStart.Decode(start.Payload);
            child = PosixChild.Spawn(request, Environment(baseEnvironment, request.Environment));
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
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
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
    private static async Task ReadInputAsync(Stream connection, PosixChild child, CancellationToken ct)
    {
        try
        {
            while (await SessionLauncherProtocol.ReadAsync(connection, ct).ConfigureAwait(false) is { } frame)
                switch (frame.Kind)
                {
                    case SessionFrame.Stdin when child.StandardInput is { } stdin:
                        try { await stdin.WriteAsync(frame.Payload, ct).ConfigureAwait(false); await stdin.FlushAsync(ct).ConfigureAwait(false); }
                        catch (IOException) { } // the child closed its end
                        break;
                    case SessionFrame.StdinEnd:
                        child.CloseStandardInput();
                        break;
                    case SessionFrame.Signal:
                        child.SignalGroup(SessionLauncherProtocol.Int(frame.Payload));
                        break;
                }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }
}
