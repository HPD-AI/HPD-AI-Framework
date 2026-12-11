using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.TUI.Core;
using HPD.TUI.Views;

namespace HPD.Agent.Harness.Coding.TUI;

/// <summary>An exploration row's lines, wrapped, under "└".</summary>
internal sealed class CodingExplorationView(CodingExplorationRow row, CodingHarnessTuiTheme theme) : Component
{
    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
        => row.Rows.Count == 0
            ? new Measurement(0, 0, 0)
            : new Measurement(1, Math.Max(1, Math.Min(constraints.MaxWidth, 100)), row.Rows.Count);

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (maxWidth <= 0)
            return;
        var textStyle = theme.ResolveText(context.Theme);
        for (var i = 0; i < row.Rows.Count; i++)
        {
            if (i > 0)
                output.WriteLineBreak();
            var prefix = i == 0 ? "  └ " : "    ";
            output.Write(prefix.AsSpan(), theme.ResolvePrefix(context.Theme));
            var wrapped = CodingText.Wrap(row.Rows[i], Math.Max(1, maxWidth - prefix.Length));
            output.Write(wrapped[0].AsSpan(), textStyle);
            for (var j = 1; j < wrapped.Count; j++)
            {
                output.WriteLineBreak();
                output.Write(new string(' ', prefix.Length).AsSpan(), textStyle);
                output.Write(wrapped[j].AsSpan(), textStyle);
            }
        }
    }
}

/// <summary>
/// A command row's output: its first two and last two display rows (wrapped to the width), "... +N lines" between
/// them, then the summary.
/// </summary>
internal sealed class CodingCommandView(CodingCommandRow row, CodingHarnessTuiTheme theme) : Component
{
    private const int HeadRows = 2;
    private const int TailRows = 2;
    private const int MaxVisibleRows = 5;
    private int? _cachedWidth;
    private (IReadOnlyList<CodingCommandOutputLine> Lines, int Omitted, int Head) _cached;

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        var window = Window(Math.Max(0, maxWidth - 2));
        var rows = Math.Max(1, window.Lines.Count) + (window.Omitted > 0 ? 1 : 0) + (string.IsNullOrWhiteSpace(row.Summary) ? 0 : 1);
        return new Measurement(1, Math.Max(1, Math.Min(maxWidth, 80)), rows);
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var outputWidth = Math.Max(0, output.MaxWidth - 2);
        var window = Window(outputWidth);
        var prefixStyle = theme.ResolvePrefix(context.Theme);
        var wrote = false;
        for (var i = 0; i < window.Lines.Count; i++)
        {
            if (window.Omitted > 0 && i == window.Head)
            {
                if (wrote)
                    output.WriteLineBreak();
                output.Write((wrote ? "  " : "└ ").AsSpan(), prefixStyle);
                output.Write($"... +{window.Omitted} lines".AsSpan(), theme.ResolveMuted(context.Theme));
                wrote = true;
            }
            if (wrote)
                output.WriteLineBreak();
            output.Write((wrote ? "  " : "└ ").AsSpan(), prefixStyle);
            var line = window.Lines[i];
            var style = line.Stream == CodingCommandOutputStream.Stderr
                ? theme.ResolveCommandErrorOutput(context.Theme)
                : theme.ResolveCommandOutput(context.Theme);
            CodingText.WriteClipped(line.Text, outputWidth, style, ref output);
            wrote = true;
        }
        if (!wrote)
        {
            output.Write("└ ".AsSpan(), prefixStyle);
            output.Write("no output observed".AsSpan(), theme.ResolveMuted(context.Theme));
        }
        if (!string.IsNullOrWhiteSpace(row.Summary))
        {
            output.WriteLineBreak();
            output.Write("  ".AsSpan(), prefixStyle);
            output.Write(row.Summary.AsSpan(), theme.ResolveCommandState(row.State, context.Theme));
        }
    }

    private (IReadOnlyList<CodingCommandOutputLine> Lines, int Omitted, int Head) Window(int width)
    {
        if (_cachedWidth == width)
            return _cached;
        var rows = new List<CodingCommandOutputLine>();
        foreach (var line in row.Output)
        {
            foreach (var part in width > 0 ? CodingText.Wrap(line.Text, width) : [line.Text])
                rows.Add(line with { Text = part });
        }
        _cachedWidth = width;
        if (rows.Count <= MaxVisibleRows)
            return _cached = (rows, row.OutputWindow.OmittedLineCount, rows.Count);
        var visible = rows.Take(HeadRows).Concat(rows.TakeLast(TailRows)).ToArray();
        return _cached = (visible, rows.Count - visible.Length + row.OutputWindow.OmittedLineCount, HeadRows);
    }
}

/// <summary>A file change's diff, then its errors and warnings.</summary>
internal sealed class CodingFileChangeView : Component
{
    private const int MaxDiagnostics = 4;
    private readonly CodingFileChangeRow _row;
    private readonly CodingHarnessTuiTheme _theme;
    private readonly AnnotatedSourceView _source;

    public CodingFileChangeView(CodingFileChangeRow row, CodingHarnessTuiTheme theme)
    {
        _row = row;
        _theme = theme;
        _source = new AnnotatedSourceView(Document(row), theme.SourceTheme);
    }

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
    {
        var maxWidth = constraints.MaxWidth;
        var source = _source.Measure(in context, HPD.TUI.Layout.LayoutConstraints.Loose(maxWidth, context.Height));
        var rows = source.Height;
        if (CodingDiagnosticsView.ShouldShow(_row.Diagnostics, _row.DiagnosticsTruncated))
            rows += 1 + Math.Min(MaxDiagnostics, CodingDiagnosticsView.Visible(_row.Diagnostics).Count()) + (_row.DiagnosticsTruncated ? 1 : 0);
        return new Measurement(Math.Min(source.MinWidth, maxWidth), Math.Max(Math.Min(source.MinWidth, maxWidth), Math.Min(maxWidth, 100)), rows);
    }

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (maxWidth <= 0)
            return;
        output.Render(_source, in context, maxWidth);
        if (!CodingDiagnosticsView.ShouldShow(_row.Diagnostics, _row.DiagnosticsTruncated))
            return;
        output.WriteLineBreak();
        output.WriteLineBreak();
        CodingDiagnosticsView.RenderBody(_row.Diagnostics, _row.DiagnosticsTruncated, maxWidth, MaxDiagnostics, _theme, in context, ref output);
    }

    private static AnnotatedSourceDocument Document(CodingFileChangeRow row)
    {
        var hunks = new List<AnnotatedSourceHunk>(row.Hunks.Count);
        foreach (var hunk in row.Hunks)
        {
            var oldLine = hunk.OldStart;
            var newLine = hunk.NewStart;
            var lines = new List<AnnotatedSourceLine>(hunk.Lines.Count);
            foreach (var line in hunk.Lines)
            {
                var number = line.Kind == CodingDiffLineKind.Removed ? oldLine++ : newLine++;
                if (line.Kind == CodingDiffLineKind.Context)
                    oldLine++;
                var (marker, tone, emphasis) = line.Kind switch
                {
                    CodingDiffLineKind.Added => ("+", SourceAnnotationTone.Added, SourceLineEmphasis.Added),
                    CodingDiffLineKind.Removed => ("-", SourceAnnotationTone.Removed, SourceLineEmphasis.Removed),
                    _ => (" ", SourceAnnotationTone.Neutral, SourceLineEmphasis.None)
                };
                lines.Add(new AnnotatedSourceLine(number, line.Text, [new SourceAnnotation(marker, tone)], Emphasis: emphasis));
            }
            hunks.Add(new AnnotatedSourceHunk(lines));
        }
        return new AnnotatedSourceDocument(
            row.DisplayPath,
            SourceLanguage.FromPath(row.DisplayPath),
            hunks,
            row.HunksTruncated,
            row.HunksTruncated ? "diff truncated" : null);
    }
}

/// <summary>Errors and warnings, errors first, at most five.</summary>
internal sealed class CodingDiagnosticsView(CodingDiagnosticsRow row, CodingHarnessTuiTheme theme) : Component
{
    private const int MaxDiagnostics = 5;

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
        => new(1, Math.Max(1, Math.Min(constraints.MaxWidth, 100)),
            1 + Math.Max(1, Visible(row.Diagnostics).Take(MaxDiagnostics).Count()) + (row.Truncated ? 1 : 0));

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
        => RenderBody(row.Diagnostics, row.Truncated, output.MaxWidth, MaxDiagnostics, theme, in context, ref output);

    public static bool ShouldShow(IReadOnlyList<CodingDiagnostic> diagnostics, bool truncated)
        => truncated || Visible(diagnostics).Any();

    public static IEnumerable<CodingDiagnostic> Visible(IReadOnlyList<CodingDiagnostic> diagnostics)
        => diagnostics
            .Where(static diagnostic => diagnostic.Severity is CodingDiagnosticSeverity.Error or CodingDiagnosticSeverity.Warning)
            .OrderBy(static diagnostic => diagnostic.Severity)
            .ThenBy(static diagnostic => diagnostic.Line)
            .ThenBy(static diagnostic => diagnostic.Character);

    public static void RenderBody(
        IReadOnlyList<CodingDiagnostic> diagnostics,
        bool truncated,
        int maxWidth,
        int maxDiagnostics,
        CodingHarnessTuiTheme theme,
        in RenderContext context,
        ref DisplayListBuilder output)
    {
        output.Write("Diagnostics".AsSpan(), theme.ResolveMuted(context.Theme));
        var rendered = 0;
        foreach (var diagnostic in Visible(diagnostics).Take(maxDiagnostics))
        {
            output.WriteLineBreak();
            var style = diagnostic.Severity == CodingDiagnosticSeverity.Error
                ? theme.ResolveDiagnosticError(context.Theme)
                : theme.ResolveDiagnosticWarning(context.Theme);
            var marker = diagnostic.Severity == CodingDiagnosticSeverity.Warning ? "⚠" : "■";
            var code = string.IsNullOrWhiteSpace(diagnostic.Code) ? diagnostic.Source : diagnostic.Code;
            var prefix = $"  {marker} {code} {diagnostic.Line}:{diagnostic.Character} ";
            output.Write(prefix.AsSpan(), style);
            output.Write(CodingText.Clip(diagnostic.Message, maxWidth - prefix.Length).AsSpan(), style);
            rendered++;
        }
        if (rendered == 0)
        {
            output.WriteLineBreak();
            output.Write("  no errors or warnings".AsSpan(), theme.ResolveMuted(context.Theme));
        }
        if (truncated)
        {
            output.WriteLineBreak();
            output.Write("  ⋮ diagnostics omitted".AsSpan(), theme.ResolveMuted(context.Theme));
        }
    }
}

/// <summary>A delegation's state, context policy and mode, then its detail wrapped to three rows.</summary>
internal sealed class CodingSubAgentView(CodingSubAgentRow row, CodingHarnessTuiTheme theme) : Component
{
    private const int MaxDetailRows = 3;

    public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
        => new(1, Math.Max(1, Math.Min(constraints.MaxWidth, 100)),
            string.IsNullOrWhiteSpace(row.Detail) ? 1 : 1 + Detail(row.Detail, Math.Max(1, constraints.MaxWidth - 4)).Count);

    public override void Render(in RenderContext context, ref DisplayListBuilder output)
    {
        var maxWidth = output.MaxWidth;
        if (maxWidth <= 0)
            return;
        var metadata = new List<string> { row.State.ToString().ToLowerInvariant() };
        if (row.ContextPolicy is { } policy)
            metadata.Add(policy.ToString().ToLowerInvariant());
        if (row.Mode is { } mode)
            metadata.Add(mode.ToString().ToLowerInvariant());
        output.Write("  ├ ".AsSpan(), theme.ResolvePrefix(context.Theme));
        output.Write(string.Join(" · ", metadata).AsSpan(), theme.ResolveMuted(context.Theme));
        if (string.IsNullOrWhiteSpace(row.Detail))
            return;
        var rows = Detail(row.Detail, Math.Max(1, maxWidth - 4));
        for (var index = 0; index < rows.Count; index++)
        {
            output.WriteLineBreak();
            output.Write((index == 0 ? "  └ " : "    ").AsSpan(), theme.ResolvePrefix(context.Theme));
            output.Write(rows[index].AsSpan(), theme.ResolveText(context.Theme));
        }
    }

    private static List<string> Detail(string text, int width)
    {
        var rows = CodingText.Wrap(text, width);
        if (rows.Count <= MaxDetailRows)
            return rows;
        rows.RemoveRange(MaxDetailRows, rows.Count - MaxDetailRows);
        rows[^1] = rows[^1].Length == 0 ? "…" : $"{rows[^1][..^1]}…";
        return rows;
    }
}
