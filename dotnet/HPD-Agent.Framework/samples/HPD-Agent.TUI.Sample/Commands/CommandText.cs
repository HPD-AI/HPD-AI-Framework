using HPD.TUI.Controllers;
using HPD.TUI.Models;

namespace HPD.Agent.TUI.Sample.Commands;

/// <summary>Small helpers shared by the commands: splitting arguments and completing them.</summary>
internal static class CommandText
{
    /// <summary>The command's arguments split on spaces.</summary>
    public static string[] Args(CommandContext context)
        => context.Arguments.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// A completion callback offering <paramref name="words"/> for the first argument and, once a first argument is
    /// typed, <paramref name="next"/>'s words for the second.
    /// </summary>
    public static Func<CommandCompletionContext, CancellationToken, ValueTask> Complete(
        Func<IEnumerable<string>> words,
        Func<string, IEnumerable<string>>? next = null)
        => (context, _) =>
        {
            var typed = context.ArgumentText;
            var space = typed.IndexOf(' ');
            if (space < 0)
            {
                Offer(context, 0, typed, words());
            }
            else if (next is not null && typed.IndexOf(' ', space + 1) < 0)
            {
                Offer(context, space + 1, typed[(space + 1)..], next(typed[..space]));
            }

            return ValueTask.CompletedTask;
        };

    private static void Offer(CommandCompletionContext context, int offset, string prefix, IEnumerable<string> words)
    {
        foreach (var word in words)
        {
            if (!word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || word.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            context.Suggestions.Add(
                new AutocompleteSuggestion(word, word),
                new AutocompleteReplacement(context.ArgumentStart + offset, prefix.Length));
        }
    }
}
