using HPD.TUI.Controllers;
using HPD.TUI.Core;

namespace HPD.TUI.Models;

public sealed class CommandModel : TuiModel
{
    private readonly List<CommandDescriptor> _commands = [];
    private readonly List<CommandDescriptor> _ordered = [];
    private readonly Dictionary<KeyGesture, string> _keyBindings = [];

    /// <summary>Every command, in registration order.</summary>
    public IReadOnlyList<CommandDescriptor> Commands => _commands;

    /// <summary>Every command by <see cref="CommandDescriptor.Order"/>, then registration order; the order menus present.</summary>
    public IReadOnlyList<CommandDescriptor> OrderedCommands => _ordered;

    public IReadOnlyDictionary<KeyGesture, string> KeyBindings => _keyBindings;

    public CommandModel Register(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _commands.Add(command);
        var index = _ordered.Count;
        while (index > 0 && _ordered[index - 1].Order > command.Order)
            index--;
        _ordered.Insert(index, command);
        OnChanged();
        return this;
    }

    public CommandModel Bind(KeyGesture gesture, string commandName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandName);
        _keyBindings[gesture] = commandName;
        OnChanged();
        return this;
    }
}

public sealed class CommandDescriptor
{
    private readonly Func<CommandContext, CancellationToken, ValueTask> _executeAsync;

    public CommandDescriptor(string name, CommandExecute execute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(execute);

        Name = name;
        Execute = execute;
        Title = name;
        SlashName = name;
        _executeAsync = (context, _) =>
        {
            execute(context);
            return ValueTask.CompletedTask;
        };
    }

    /// <summary>Creates a command whose work is asynchronous.</summary>
    public CommandDescriptor(string name, Func<CommandContext, CancellationToken, ValueTask> executeAsync)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(executeAsync);

        Name = name;
        Title = name;
        SlashName = name;
        IsAsync = true;
        _executeAsync = executeAsync;
        Execute = StartAsync;
    }

    public string Name { get; }

    public string Title { get; init; }

    public string? Description { get; init; }

    public string? Category { get; init; }

    public string SlashName { get; init; }

    public IReadOnlyList<string> Aliases { get; init; } = [];

    public bool Hidden { get; init; }

    public bool Suggested { get; init; }

    /// <summary>Where menus place the command: lower first, ties in registration order. Defaults to 0.</summary>
    public int Order { get; init; }

    /// <summary>Shown after the command name in completions, for example "&lt;name&gt;".</summary>
    public string? ArgumentHint { get; init; }

    /// <summary>Adds suggestions for the text typed after the command name.</summary>
    public Func<CommandCompletionContext, CancellationToken, ValueTask>? CompleteArgumentsAsync { get; init; }

    /// <summary>
    /// Runs the command synchronously. For a command created with an asynchronous delegate this starts the work and
    /// returns without waiting: a failure thrown before the first await is rethrown, a later failure is observed and
    /// dropped. Use <see cref="ExecuteAsync"/> or <see cref="Controllers.CommandRouter"/> to wait or see failures.
    /// </summary>
    public CommandExecute Execute { get; }

    /// <summary>Whether the command was created with an asynchronous delegate.</summary>
    internal bool IsAsync { get; }

    /// <summary>Runs the command and completes when it finishes.</summary>
    public ValueTask ExecuteAsync(CommandContext context, CancellationToken cancellationToken = default)
        => _executeAsync(context, cancellationToken);

    private void StartAsync(CommandContext context)
    {
        var task = _executeAsync(context, CancellationToken.None);
        if (task.IsCompleted)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        _ = task.AsTask().ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

public readonly record struct CommandContext(CommandDescriptor Command, ReadOnlyMemory<char> Arguments);

public delegate void CommandExecute(CommandContext context);

public readonly record struct KeyGesture(KeyCode Key, KeyModifiers Modifiers = KeyModifiers.None);
