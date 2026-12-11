using HPD.TUI.Core;

namespace HPD.TUI.Views;

/// <summary>Styles for an <see cref="AnnotatedSourceView"/>; each unset style falls back to the app theme.</summary>
public sealed record AnnotatedSourceTheme
{
    /// <summary>The default styles, all taken from the app theme.</summary>
    public static AnnotatedSourceTheme Default { get; } = new();

    /// <summary>Separators, truncation notes and the empty-document note.</summary>
    public Style? Muted { get; init; }

    /// <summary>Line numbers and markers.</summary>
    public Style? Gutter { get; init; }

    /// <summary>Unemphasized source text.</summary>
    public Style? Context { get; init; }

    /// <summary>Added lines.</summary>
    public Style? Added { get; init; }

    /// <summary>Removed lines.</summary>
    public Style? Removed { get; init; }

    /// <summary>Lines and notes with the success tone.</summary>
    public Style? Success { get; init; }

    /// <summary>Lines and notes with the warning tone.</summary>
    public Style? Warning { get; init; }

    /// <summary>Lines and notes with the error tone.</summary>
    public Style? Error { get; init; }

    /// <summary>The current line, such as where a debugger stopped.</summary>
    public Style? Current { get; init; }

    /// <summary>Notes at the end of a line with a neutral or information tone.</summary>
    public Style? TrailingNote { get; init; }

    internal Style ResolveMuted(Theme theme) => Muted ?? theme.Border;

    internal Style ResolveGutter(Theme theme, Color background)
        => Gutter ?? (background.IsDefault ? theme.Border : new Style(theme.Border.Foreground, background));

    internal Style ResolveContext(Theme theme) => Context ?? theme.Text;

    internal Style ResolveAdded(Theme theme, Color background) => Added ?? new Style(theme.Success.Foreground, background);

    internal Style ResolveRemoved(Theme theme, Color background) => Removed ?? new Style(theme.Error.Foreground, background);

    internal Style ResolveSuccess(Theme theme) => Success ?? theme.Success;

    internal Style ResolveWarning(Theme theme) => Warning ?? theme.Warning;

    internal Style ResolveError(Theme theme) => Error ?? theme.Error;

    internal Style ResolveCurrent(Theme theme) => Current ?? theme.Accent;

    internal Style ResolveTrailingNote(Theme theme) => TrailingNote ?? ResolveMuted(theme);
}
