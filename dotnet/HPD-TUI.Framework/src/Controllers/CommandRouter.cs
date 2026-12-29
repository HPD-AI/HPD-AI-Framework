using HPD.TUI.Core;
using HPD.TUI.Models;

namespace HPD.TUI.Controllers;

public sealed class CommandRouter
{
    private readonly CommandModel _model;
    private readonly object _gate = new();
    private readonly List<QueuedCommand> _queued = [];
    private bool _ready;
    private bool _draining;

    public CommandRouter(CommandModel model)
        : this(model, ready: true)
    {
    }

    /// <summary>
    /// Creates a router. When <paramref name="ready"/> is false, <see cref="ExecuteAsync"/> queues commands until
    /// <see cref="MarkReady"/>; <see cref="TryExecute"/> and <see cref="TryHandleKey"/> always run at once.
    /// </summary>
    public CommandRouter(CommandModel model, bool ready)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _ready = ready;
    }

    /// <summary>
    /// Where commands that waited for <see cref="MarkReady"/> start and <see cref="Failed"/> is raised, usually the
    /// application. Set it when commands or listeners change the screen: without one, both can run outside the event
    /// loop. A command holds the event loop only until its first await.
    /// </summary>
    public ITuiDispatcher? Dispatcher { get; set; }

    /// <summary>
    /// Raised when an asynchronous command started by <see cref="TryExecute"/> or <see cref="TryHandleKey"/> fails; on the
    /// <see cref="Dispatcher"/> when there is one.
    /// </summary>
    public event Action<CommandDescriptor, Exception>? Failed;

    /// <summary>Whether <see cref="ExecuteAsync"/> runs commands at once instead of queuing them.</summary>
    public bool IsReady
    {
        get
        {
            lock (_gate)
                return _ready;
        }
    }

    /// <summary>
    /// Runs the queued commands one after another, in the order they were queued. A failed command does not stop the
    /// ones after it. Commands passed to <see cref="ExecuteAsync"/> before the queue is empty wait behind it.
    /// </summary>
    public void MarkReady()
    {
        lock (_gate)
        {
            if (_ready)
                return;

            _ready = true;
            if (_queued.Count == 0)
                return;

            _draining = true;
        }

        _ = DrainAsync();
    }

    /// <summary>
    /// Runs a command line and completes when the command finishes; false when no command matches. Failures
    /// propagate. While the router is not ready, or still running commands queued before <see cref="MarkReady"/>, the
    /// command is queued and runs after them; <paramref name="cancellationToken"/> cancels it while it waits.
    /// </summary>
    public Task<bool> ExecuteAsync(string commandLine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<bool>(cancellationToken);

        lock (_gate)
        {
            if (!_ready || _draining)
            {
                var queued = new QueuedCommand(commandLine, cancellationToken);
                _queued.Add(queued);
                if (cancellationToken.CanBeCanceled)
                {
                    queued.Registration = cancellationToken.Register(() =>
                    {
                        lock (_gate)
                            _queued.Remove(queued);
                        queued.Completion.TrySetCanceled(cancellationToken);
                    });
                }

                return queued.Completion.Task;
            }
        }

        return RunAsync(commandLine, cancellationToken);
    }

    public bool TryExecute(ReadOnlySpan<char> commandLine)
    {
        if (!TryParse(commandLine, out var command, out var args))
        {
            return false;
        }

        Run(command, new CommandContext(command, args));
        return true;
    }

    public bool TryHandleKey(in KeyEvent key)
    {
        var gesture = new KeyGesture(key.Key, key.Modifiers);
        if (!_model.KeyBindings.TryGetValue(gesture, out var commandName))
        {
            return false;
        }

        if (!TryFind(commandName.AsSpan(), includeHidden: true, out var command))
        {
            return false;
        }

        Run(command, new CommandContext(command, ReadOnlyMemory<char>.Empty));
        return true;
    }

    private async Task<bool> RunAsync(string commandLine, CancellationToken cancellationToken)
    {
        if (!TryParse(commandLine.AsSpan(), out var command, out var args))
            return false;

        await command.ExecuteAsync(new CommandContext(command, args), cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            lock (_gate)
            {
                if (_queued.Count == 0)
                {
                    _draining = false;
                    return;
                }
            }

            // Only the start is a turn of the event loop, which must stay free while the command awaits, say, a dialog.
            // The command stays in the queue until then, so it can still be cancelled.
            Task? running = null;
            if (Dispatcher is { } dispatcher)
            {
                try
                {
                    await dispatcher.InvokeAsync(() => { running = StartNext(); }).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    FailQueued(exception);
                    return;
                }
            }
            else
            {
                running = StartNext();
            }

            if (running is not null)
                await running.ConfigureAwait(false);
        }
    }

    // Null when the commands still queued have been cancelled.
    private Task? StartNext()
    {
        QueuedCommand next;
        lock (_gate)
        {
            if (_queued.Count == 0)
                return null;

            next = _queued[0];
            _queued.RemoveAt(0);
        }

        return RunQueuedAsync(next);
    }

    // The application takes no more work, so nothing that waits can start.
    private void FailQueued(Exception exception)
    {
        QueuedCommand[] waiting;
        lock (_gate)
        {
            waiting = [.. _queued];
            _queued.Clear();
            _draining = false;
        }

        foreach (var queued in waiting)
        {
            queued.Registration.Dispose();
            queued.Completion.TrySetException(exception);
        }
    }

    private async Task RunQueuedAsync(QueuedCommand queued)
    {
        queued.Registration.Dispose();
        if (queued.CancellationToken.IsCancellationRequested)
        {
            queued.Completion.TrySetCanceled(queued.CancellationToken);
            return;
        }

        try
        {
            queued.Completion.TrySetResult(await RunAsync(queued.CommandLine, queued.CancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (queued.CancellationToken.IsCancellationRequested)
        {
            queued.Completion.TrySetCanceled(queued.CancellationToken);
        }
        catch (Exception exception)
        {
            queued.Completion.TrySetException(exception);
        }
    }

    // Synchronous commands keep throwing to the caller; asynchronous ones report failures through Failed.
    private void Run(CommandDescriptor command, CommandContext context)
    {
        if (!command.IsAsync)
        {
            command.Execute(context);
            return;
        }

        ValueTask task;
        try
        {
            task = command.ExecuteAsync(context);
        }
        catch (Exception exception)
        {
            RaiseFailed(command, exception);
            return;
        }

        if (task.IsCompletedSuccessfully)
            return;

        _ = ObserveAsync(command, task);
    }

    private async Task ObserveAsync(CommandDescriptor command, ValueTask task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RaiseFailed(command, exception);
        }
    }

    private void RaiseFailed(CommandDescriptor command, Exception exception)
    {
        if (Dispatcher is not { } dispatcher || dispatcher.CheckAccess())
        {
            Failed?.Invoke(command, exception);
            return;
        }

        try
        {
            dispatcher.Post(() => Failed?.Invoke(command, exception));
        }
        catch (InvalidOperationException)
        {
            // The application stopped; nothing is left to show the failure.
        }
    }

    private bool TryParse(ReadOnlySpan<char> commandLine, out CommandDescriptor command, out ReadOnlyMemory<char> arguments)
    {
        arguments = ReadOnlyMemory<char>.Empty;
        command = null!;
        var trimmed = commandLine.Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        if (trimmed[0] == '/')
        {
            trimmed = trimmed[1..];
        }

        var split = trimmed.IndexOf(' ');
        var name = split < 0 ? trimmed : trimmed[..split];
        var args = split < 0 ? ReadOnlySpan<char>.Empty : trimmed[(split + 1)..].Trim();

        if (!TryFind(name, includeHidden: true, out command))
        {
            return false;
        }

        arguments = args.ToString().AsMemory();
        return true;
    }

    public int Complete(ReadOnlySpan<char> prefix, Span<CommandDescriptor> destination)
    {
        var count = 0;
        var normalized = prefix.TrimStart('/');

        foreach (var command in _model.OrderedCommands)
        {
            if (count >= destination.Length)
            {
                break;
            }

            if (command.Hidden)
            {
                continue;
            }

            if (MatchesPrefix(command, normalized))
            {
                destination[count++] = command;
            }
        }

        return count;
    }

    private bool TryFind(ReadOnlySpan<char> name, bool includeHidden, out CommandDescriptor command)
    {
        foreach (var candidate in _model.Commands)
        {
            if (!includeHidden && candidate.Hidden)
            {
                continue;
            }

            if (candidate.Name.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase) ||
                candidate.SlashName.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                command = candidate;
                return true;
            }

            foreach (var alias in candidate.Aliases)
            {
                if (alias.AsSpan().Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    command = candidate;
                    return true;
                }
            }
        }

        command = null!;
        return false;
    }

    private static bool MatchesPrefix(CommandDescriptor command, ReadOnlySpan<char> prefix)
    {
        if (command.Name.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            command.SlashName.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var alias in command.Aliases)
        {
            if (alias.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class QueuedCommand(string commandLine, CancellationToken cancellationToken)
    {
        public string CommandLine { get; } = commandLine;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration { get; set; }
    }
}
