using HPD.TUI.Models;

namespace HPD.TUI.Controllers;

public sealed class SlashCommandAutocompleteProvider : IAutocompleteProvider
{
    private readonly IReadOnlyList<TuiSlashCommand> _commands = [];
    private readonly CommandModel? _model;

    public SlashCommandAutocompleteProvider(IEnumerable<TuiSlashCommand> commands)
    {
        _commands = commands?.ToArray() ?? throw new ArgumentNullException(nameof(commands));
    }

    /// <summary>
    /// Completes the commands of <paramref name="model"/>, including ones registered later: names by
    /// <see cref="CommandDescriptor.Order"/> (hidden ones left out), then arguments through
    /// <see cref="CommandDescriptor.CompleteArgumentsAsync"/>.
    /// </summary>
    public SlashCommandAutocompleteProvider(CommandModel model)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public async ValueTask GetSuggestionsAsync(
        AutocompleteRequest request,
        IAutocompleteSuggestionSink suggestions,
        CancellationToken cancellationToken = default)
    {
        if (request.TextLength == 0 || request[0] != '/' || request.Cursor <= 0)
        {
            return;
        }

        if (_model is not null)
        {
            await GetModelSuggestionsAsync(_model, request, suggestions, cancellationToken).ConfigureAwait(false);
            return;
        }

        var spaceIndex = request.IndexOf(' ', 0, request.Cursor);
        if (spaceIndex >= 0)
        {
            var commandNameStart = 1;
            var commandNameLength = spaceIndex - commandNameStart;
            var argumentStart = spaceIndex + 1;
            var argumentLength = request.Cursor - argumentStart;
            var command = _commands.FirstOrDefault(candidate =>
                request.SliceEquals(commandNameStart, commandNameLength, candidate.Name, StringComparison.OrdinalIgnoreCase));

            if (command.CompleteArgumentsAsync is null)
            {
                return;
            }

            await command.CompleteArgumentsAsync(
                new TuiSlashCommandCompletionContext(command, argumentStart, argumentLength, request, suggestions),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var queryStart = 1;
        var queryLength = request.Cursor - queryStart;

        foreach (var command in _commands)
        {
            if (command.Hidden)
            {
                continue;
            }

            if (request.SliceEquals(queryStart, queryLength, command.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!request.SliceIsPrefixOf(queryStart, queryLength, command.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var description = command.ArgumentHint is { Length: > 0 } hint
                ? string.IsNullOrWhiteSpace(command.Description)
                    ? hint
                    : hint + " - " + command.Description
                : command.Description;

            suggestions.Add(
                new AutocompleteSuggestion(
                "/" + command.Name,
                "/" + command.Name,
                description,
                SubmitOnAccept: true),
                new AutocompleteReplacement(0, request.Cursor));
        }
    }

    private static async ValueTask GetModelSuggestionsAsync(
        CommandModel model,
        AutocompleteRequest request,
        IAutocompleteSuggestionSink suggestions,
        CancellationToken cancellationToken)
    {
        var spaceIndex = request.IndexOf(' ', 0, request.Cursor);
        if (spaceIndex >= 0)
        {
            var nameLength = spaceIndex - 1;
            var argumentStart = spaceIndex + 1;
            CommandDescriptor? command = null;
            foreach (var candidate in model.OrderedCommands)
            {
                if (Matches(candidate, request, 1, nameLength, prefix: false))
                {
                    command = candidate;
                    break;
                }
            }

            if (command?.CompleteArgumentsAsync is null)
            {
                return;
            }

            await command.CompleteArgumentsAsync(
                new CommandCompletionContext(command, argumentStart, request.Cursor - argumentStart, request, suggestions),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var queryLength = request.Cursor - 1;
        foreach (var command in model.OrderedCommands)
        {
            if (command.Hidden ||
                request.SliceEquals(1, queryLength, command.SlashName, StringComparison.OrdinalIgnoreCase) ||
                request.SliceEquals(1, queryLength, command.Name, StringComparison.OrdinalIgnoreCase) ||
                !Matches(command, request, 1, queryLength, prefix: true))
            {
                continue;
            }

            var description = command.ArgumentHint is { Length: > 0 } hint
                ? string.IsNullOrWhiteSpace(command.Description)
                    ? hint
                    : hint + " - " + command.Description
                : command.Description;

            suggestions.Add(
                new AutocompleteSuggestion(
                    "/" + command.SlashName,
                    "/" + command.SlashName,
                    description,
                    SubmitOnAccept: true),
                new AutocompleteReplacement(0, request.Cursor));
        }
    }

    private static bool Matches(CommandDescriptor command, AutocompleteRequest request, int start, int length, bool prefix)
    {
        if (Match(command.SlashName) || Match(command.Name))
        {
            return true;
        }

        foreach (var alias in command.Aliases)
        {
            if (Match(alias))
            {
                return true;
            }
        }

        return false;

        bool Match(string value) => prefix
            ? request.SliceIsPrefixOf(start, length, value, StringComparison.OrdinalIgnoreCase)
            : request.SliceEquals(start, length, value, StringComparison.OrdinalIgnoreCase);
    }
}

public readonly record struct TuiSlashCommand(
    string Name,
    string? Description = null,
    string? ArgumentHint = null,
    bool Hidden = false,
    Func<TuiSlashCommandCompletionContext, CancellationToken, ValueTask>? CompleteArgumentsAsync = null);

public sealed class TuiSlashCommandCompletionContext
{
    public TuiSlashCommandCompletionContext(
        TuiSlashCommand command,
        int argumentStart,
        int argumentLength,
        AutocompleteRequest request,
        IAutocompleteSuggestionSink suggestions)
    {
        Command = command;
        ArgumentStart = argumentStart;
        ArgumentLength = argumentLength;
        Request = request ?? throw new ArgumentNullException(nameof(request));
        Suggestions = suggestions ?? throw new ArgumentNullException(nameof(suggestions));
    }

    public TuiSlashCommand Command { get; }

    public int ArgumentStart { get; }

    public int ArgumentLength { get; }

    public string ArgumentText => Request.GetText(ArgumentStart, ArgumentLength);

    public AutocompleteRequest Request { get; }

    public IAutocompleteSuggestionSink Suggestions { get; }
}

/// <summary>What a <see cref="CommandDescriptor.CompleteArgumentsAsync"/> callback completes.</summary>
public sealed class CommandCompletionContext
{
    public CommandCompletionContext(
        CommandDescriptor command,
        int argumentStart,
        int argumentLength,
        AutocompleteRequest request,
        IAutocompleteSuggestionSink suggestions)
    {
        Command = command ?? throw new ArgumentNullException(nameof(command));
        ArgumentStart = argumentStart;
        ArgumentLength = argumentLength;
        Request = request ?? throw new ArgumentNullException(nameof(request));
        Suggestions = suggestions ?? throw new ArgumentNullException(nameof(suggestions));
    }

    /// <summary>The command whose arguments are completed.</summary>
    public CommandDescriptor Command { get; }

    /// <summary>Where the arguments start in the request text.</summary>
    public int ArgumentStart { get; }

    /// <summary>How much argument text is before the cursor.</summary>
    public int ArgumentLength { get; }

    /// <summary>The argument text before the cursor.</summary>
    public string ArgumentText => Request.GetText(ArgumentStart, ArgumentLength);

    public AutocompleteRequest Request { get; }

    /// <summary>Receives the suggestions.</summary>
    public IAutocompleteSuggestionSink Suggestions { get; }
}
